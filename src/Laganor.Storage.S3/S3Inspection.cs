using System.Globalization;
using System.Security.Cryptography;
using Amazon.Runtime;
using Amazon.S3;
using Amazon.S3.Model;
using Laganor.Core.Preflight;
using Laganor.Core.Storage;

namespace Laganor.Storage.S3;

public static class S3Findings
{
    public const string LockEnabled = "s3.lock-enabled";
    public const string ReasonListBuckets = "s3.reason-list-buckets";
    public const string ReasonBucketPolicy = "s3.reason-bucket-policy";
    public const string ReasonBucketAcl = "s3.reason-bucket-acl";
    public const string PermissionsBroad = "s3.permissions-broad";
}

public sealed partial class S3BackupStorage
{
    public static readonly TimeSpan LockTestPeriod = TimeSpan.FromMinutes(1);
    public static readonly TimeSpan ProbeLeftoverAge = TimeSpan.FromMinutes(2);

    private const int LargeTestTail = 1024;

    public async Task<StorageProtectionFacts> ReadProtectionAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            var report = await InspectAsync(cancellationToken).ConfigureAwait(false);
            return Facts(report);
        }
        catch (StorageException ex)
        {
            return new StorageProtectionFacts { Supported = true, Reachable = ex.Kind != StorageErrorKind.Transient, ErrorCode = ex.Code };
        }
    }

    public async Task InspectAsync(StorageInspectionContext context, PreflightReportBuilder report, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(report);
        await RemoveProbeLeftoversAsync(cancellationToken).ConfigureAwait(false);
        var inspected = await InspectAsync(cancellationToken).ConfigureAwait(false);
        var facts = Facts(inspected);
        var factArguments = FactArguments(facts);
        if (_options.ObjectLockMode == S3ObjectLockMode.None)
        {
            report.Add(StorageCheckKinds.Protection, CheckStatus.Ok, StorageFindings.ProtectionOff, factArguments);
        }
        else if (facts.LockEnabled != true)
        {
            report.Add(StorageCheckKinds.Protection, CheckStatus.Error, StorageFindings.LockNotEnabled, factArguments);
        }
        else
        {
            report.Add(StorageCheckKinds.Protection, CheckStatus.Ok, S3Findings.LockEnabled, factArguments);
            await TestLockAsync(report, cancellationToken).ConfigureAwait(false);
        }

        await TestLargeUploadAsync(context, report, cancellationToken).ConfigureAwait(false);
        StoragePreflight.AddClock(report, _clock?.LastSkew ?? context.Probe.ClockSkew, _options.MaxClockSkew);
        StoragePreflight.AddPermissions(report, S3StorageProvider.ProviderKind, await BroadPermissionsAsync(cancellationToken).ConfigureAwait(false), S3Findings.PermissionsBroad);
    }

    internal static StorageProtectionFacts Facts(S3ProbeReport report)
    {
        ArgumentNullException.ThrowIfNull(report);
        string? mode = null;
        int? days = null;
        if (report.DefaultRetention is { } retention)
        {
            var parts = retention.Split(' ', 3);
            mode = parts[0].ToLowerInvariant();
            if (parts.Length >= 3 && int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var count))
            {
                days = parts[2].StartsWith("year", StringComparison.Ordinal) ? count * 365 : count;
            }
        }

        return new StorageProtectionFacts
        {
            Supported = true,
            Reachable = true,
            Versioning = report.Versioning switch
            {
                null => StorageVersioning.Unknown,
                "Enabled" => StorageVersioning.On,
                "Suspended" => StorageVersioning.Suspended,
                _ => StorageVersioning.Off,
            },
            LockEnabled = report.ObjectLockEnabled,
            DefaultRetentionMode = mode,
            DefaultRetentionDays = days,
            ErrorCode = report.BucketExists ? null : S3Codes.BucketNotFound,
        };
    }

    private static Dictionary<string, string> FactArguments(StorageProtectionFacts facts) => new()
    {
        ["versioning"] = facts.Versioning.ToString().ToLowerInvariant(),
        ["lock"] = facts.LockEnabled switch { true => "on", false => "off", null => "unknown" },
        ["defaultRetention"] = facts.DefaultRetentionDays is { } days
            ? string.Create(CultureInfo.InvariantCulture, $"{facts.DefaultRetentionMode} {days}")
            : "none",
    };

    private async Task TestLockAsync(PreflightReportBuilder report, CancellationToken cancellationToken)
    {
        var key = $"{ProbeFolder}/lock-{Guid.NewGuid():N}";
        var objectKey = _options.KeyPrefix + key;
        var payload = RandomNumberGenerator.GetBytes(64);
        var arguments = new Dictionary<string, string>
        {
            [StorageCheckArguments.LockSeconds] = ((long)LockTestPeriod.TotalSeconds).ToString(CultureInfo.InvariantCulture),
        };
        PutObjectResponse put;
        try
        {
            var until = _time.GetUtcNow() + LockTestPeriod;
            var request = new PutObjectRequest
            {
                BucketName = _options.Bucket,
                Key = objectKey,
                InputStream = new MemoryStream(payload, writable: false),
                AutoCloseStream = true,
                UseChunkEncoding = false,
                ObjectLockMode = ObjectLockMode.Governance,
                ObjectLockRetainUntilDate = DateTimeOffset.FromUnixTimeSeconds(until.ToUnixTimeSeconds() + 1).UtcDateTime,
                MD5Digest = Convert.ToBase64String(MD5Of(payload)),
            };
            put = await GuardAsync("lock test", () => _client.PutObjectAsync(request, cancellationToken), cancellationToken).ConfigureAwait(false);
        }
        catch (StorageException ex)
        {
            report.Add(StorageCheckKinds.LockTest, CheckStatus.Error, StorageFindings.LockNotHeld, StoragePreflight.Code(ex.Code), ex.Message);
            return;
        }

        try
        {
            await _client.DeleteObjectAsync(
                    new DeleteObjectRequest { BucketName = _options.Bucket, Key = objectKey, VersionId = put.VersionId },
                    cancellationToken)
                .ConfigureAwait(false);
            report.Add(StorageCheckKinds.LockTest, CheckStatus.Error, StorageFindings.LockNotHeld, arguments);
        }
        catch (AmazonServiceException ex) when (S3Errors.IsLockRefusal(ex) || (int)ex.StatusCode is 400 or 403)
        {
            report.Add(StorageCheckKinds.LockTest, CheckStatus.Ok, StorageFindings.LockHolds, arguments);
        }
        catch (Exception ex) when (!IsCallerCancellation(ex, cancellationToken))
        {
            var mapped = Map(ex, "lock test");
            report.Add(StorageCheckKinds.LockTest, CheckStatus.Error, StorageFindings.LockNotHeld, StoragePreflight.Code(mapped.Code), mapped.Message);
        }
    }

    private async Task TestLargeUploadAsync(StorageInspectionContext context, PreflightReportBuilder report, CancellationToken cancellationToken)
    {
        var key = $"{ProbeFolder}/multipart-{Guid.NewGuid():N}";
        var objectKey = _options.KeyPrefix + key;
        var first = RandomNumberGenerator.GetBytes((int)S3PartPlan.MinPartSize);
        var second = RandomNumberGenerator.GetBytes(LargeTestTail);
        string? uploadId = null;
        try
        {
            var initiate = new InitiateMultipartUploadRequest { BucketName = _options.Bucket, Key = objectKey };
            uploadId = (await GuardAsync("start upload", () => _client.InitiateMultipartUploadAsync(initiate, cancellationToken), cancellationToken).ConfigureAwait(false)).UploadId;
            var tags = new List<PartETag>();
            foreach (var (number, part) in new[] { (1, first), (2, second) })
            {
                var request = new UploadPartRequest
                {
                    BucketName = _options.Bucket,
                    Key = objectKey,
                    UploadId = uploadId,
                    PartNumber = number,
                    InputStream = new MemoryStream(part, writable: false),
                    PartSize = part.Length,
                    UseChunkEncoding = false,
                    MD5Digest = Convert.ToBase64String(MD5Of(part)),
                };
                var response = await GuardAsync("upload part", () => _client.UploadPartAsync(request, cancellationToken), cancellationToken).ConfigureAwait(false);
                tags.Add(new PartETag(number, response.ETag));
            }

            var complete = new CompleteMultipartUploadRequest { BucketName = _options.Bucket, Key = objectKey, UploadId = uploadId, PartETags = tags };
            await GuardAsync("complete upload", () => _client.CompleteMultipartUploadAsync(complete, cancellationToken), cancellationToken).ConfigureAwait(false);
            uploadId = null;
            var stored = await StatAsync(key, cancellationToken).ConfigureAwait(false);
            await DeleteAsync(key, cancellationToken).ConfigureAwait(false);
            if (stored?.SizeBytes != first.Length + second.Length)
            {
                report.Add(StorageCheckKinds.LargeUploads, CheckStatus.Error, StorageFindings.LargeUploadsFailed, StoragePreflight.Code(StorageErrorCodes.IntegrityMismatch));
                return;
            }
        }
        catch (StorageException ex)
        {
            if (uploadId is not null)
            {
                await AbortAsync(objectKey, uploadId).ConfigureAwait(false);
            }

            report.Add(StorageCheckKinds.LargeUploads, CheckStatus.Error, StorageFindings.LargeUploadsFailed, StoragePreflight.Code(ex.Code), ex.Message);
            return;
        }

        var arguments = new Dictionary<string, string>
        {
            [StorageCheckArguments.PartBytes] = StoragePreflight.Invariant(_options.PartSize),
            [StorageCheckArguments.MaxParts] = StoragePreflight.Invariant(S3PartPlan.MaxParts),
        };
        if (context.LargestBackupBytes is not { } largest)
        {
            report.Add(StorageCheckKinds.LargeUploads, CheckStatus.Ok, StorageFindings.LargeUploadsOk, arguments);
            return;
        }

        arguments[StorageCheckArguments.LargestBytes] = StoragePreflight.Invariant(largest);
        var plan = S3PartPlan.For(_options.PartSize, largest);
        if (plan.Capacity < largest)
        {
            report.Add(StorageCheckKinds.LargeUploads, CheckStatus.Error, StorageFindings.LargeUploadsTooLarge, arguments);
            return;
        }

        arguments[StorageCheckArguments.Parts] = StoragePreflight.Invariant(PartsFor(plan, largest));
        report.Add(StorageCheckKinds.LargeUploads, CheckStatus.Ok, StorageFindings.LargeUploadsFits, arguments);
    }

    internal static int PartsFor(S3PartPlan plan, long length)
    {
        ArgumentNullException.ThrowIfNull(plan);
        long total = 0;
        for (var part = 1; part <= S3PartPlan.MaxParts; part++)
        {
            total += plan.PartSize(part);
            if (total >= length)
            {
                return part;
            }
        }

        return S3PartPlan.MaxParts;
    }

    private async Task<List<string>> BroadPermissionsAsync(CancellationToken cancellationToken)
    {
        var reasons = new List<string>();
        if (await AllowedAsync(() => _client.ListBucketsAsync(new ListBucketsRequest(), cancellationToken), cancellationToken).ConfigureAwait(false))
        {
            reasons.Add(S3Findings.ReasonListBuckets);
        }

        if (await AllowedAsync(() => _client.GetBucketPolicyAsync(new GetBucketPolicyRequest { BucketName = _options.Bucket }, cancellationToken), cancellationToken, "NoSuchBucketPolicy").ConfigureAwait(false))
        {
            reasons.Add(S3Findings.ReasonBucketPolicy);
        }

        if (await AllowedAsync(() => _client.GetBucketAclAsync(new GetBucketAclRequest { BucketName = _options.Bucket }, cancellationToken), cancellationToken).ConfigureAwait(false))
        {
            reasons.Add(S3Findings.ReasonBucketAcl);
        }

        return reasons;
    }

    private static async Task<bool> AllowedAsync<T>(Func<Task<T>> call, CancellationToken cancellationToken, string? allowedErrorCode = null)
    {
        try
        {
            await call().ConfigureAwait(false);
            return true;
        }
        catch (AmazonServiceException ex) when (allowedErrorCode is not null && string.Equals(ex.ErrorCode, allowedErrorCode, StringComparison.Ordinal))
        {
            return true;
        }
        catch (Exception ex) when (!IsCallerCancellation(ex, cancellationToken) && ex is AmazonServiceException or AmazonClientException or HttpRequestException)
        {
            return false;
        }
    }

    private async Task RemoveProbeLeftoversAsync(CancellationToken cancellationToken)
    {
        var cutoff = _time.GetUtcNow() - ProbeLeftoverAge;
        try
        {
            var response = await _client.ListObjectsV2Async(
                    new ListObjectsV2Request { BucketName = _options.Bucket, Prefix = _options.KeyPrefix + ProbeFolder + "/", MaxKeys = 100 },
                    cancellationToken)
                .ConfigureAwait(false);
            foreach (var item in response.S3Objects ?? [])
            {
                if (item.Key is null || ToUtc(item.LastModified) is not { } modified || modified > cutoff)
                {
                    continue;
                }

                try
                {
                    await DeleteAsync(item.Key[_options.KeyPrefix.Length..], cancellationToken).ConfigureAwait(false);
                }
                catch (StorageException)
                {
                    continue;
                }
            }
        }
        catch (Exception ex) when (!IsCallerCancellation(ex, cancellationToken) && ex is AmazonServiceException or AmazonClientException or HttpRequestException)
        {
            return;
        }
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Security", "CA5351:Do Not Use Broken Cryptographic Algorithms", Justification = "Content-MD5 is the S3 integrity header that object lock requests require; it is not used for security.")]
    private static byte[] MD5Of(byte[] data) => MD5.HashData(data);
}
