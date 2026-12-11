using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using Amazon.Runtime;
using Amazon.S3;
using Amazon.S3.Model;
using Laganor.Core.Storage;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Laganor.Storage.S3;

public sealed record S3StorageOptions
{
    public required string Bucket { get; init; }

    public string KeyPrefix { get; init; } = "";

    public long PartSize { get; init; } = S3Settings.DefaultPartSizeMiB * S3PartPlan.MiB;

    public int UploadConcurrency { get; init; } = S3Settings.DefaultUploadConcurrency;

    public S3ChecksumMode ChecksumMode { get; init; } = S3ChecksumMode.Sha256;

    public S3ObjectLockMode ObjectLockMode { get; init; } = S3ObjectLockMode.None;

    public TimeSpan? ObjectLockPeriod { get; init; }

    public S3ServerSideEncryption ServerSideEncryption { get; init; } = S3ServerSideEncryption.None;

    public string? KmsKeyId { get; init; }

    public string? StorageClass { get; init; }

    public S3VersionedDelete VersionedDelete { get; init; } = S3VersionedDelete.AllVersions;

    public TimeSpan LeftoverUploadAge { get; init; } = TimeSpan.FromHours(24);

    public TimeSpan MaxClockSkew { get; init; } = TimeSpan.FromMinutes(15);

    public static S3StorageOptions From(S3Settings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        return new S3StorageOptions
        {
            Bucket = settings.Bucket,
            KeyPrefix = settings.KeyPrefix,
            PartSize = settings.PartSizeBytes,
            UploadConcurrency = settings.UploadConcurrency,
            ChecksumMode = settings.ChecksumMode,
            ObjectLockMode = settings.ObjectLockMode,
            ObjectLockPeriod = settings.ObjectLockPeriod,
            ServerSideEncryption = settings.ServerSideEncryption,
            KmsKeyId = settings.KmsKeyId,
            StorageClass = settings.StorageClass,
            VersionedDelete = settings.VersionedDelete,
        };
    }
}

public sealed record S3ProbeReport
{
    public bool BucketExists { get; init; }

    public string? Versioning { get; init; }

    public bool? ObjectLockEnabled { get; init; }

    public string? DefaultRetention { get; init; }

    public TimeSpan? ClockSkew { get; init; }

    public string Describe()
        => string.Create(
            CultureInfo.InvariantCulture,
            $"bucket {(BucketExists ? "exists" : "missing")}; versioning {Versioning ?? "unknown"}; object lock {(ObjectLockEnabled is { } enabled ? (enabled ? "enabled" : "disabled") : "unknown")}{(DefaultRetention is null ? "" : $" (default retention {DefaultRetention})")}; clock skew {(ClockSkew is { } skew ? FormatSkew(skew) : "unknown")}");

    private static string FormatSkew(TimeSpan skew)
        => (skew <= TimeSpan.FromSeconds(-1) ? "-" : "+") + skew.Duration().ToString(@"hh\:mm\:ss", CultureInfo.InvariantCulture);
}

public sealed partial class S3BackupStorage : IBackupStorage, IStorageInspector
{
    public const string ProbeFolder = ".laganor-probe";

    private const int ListPageSize = 1000;
    public const int ProbeSize = 1024 * 1024;

    private readonly IAmazonS3 _client;
    private readonly S3StorageOptions _options;
    private readonly TimeProvider _time;
    private readonly ILogger _logger;
    private readonly S3Redactor _redactor;
    private readonly S3ClockObserver? _clock;
    private readonly IDisposable? _owned;
    private int _leftoversChecked;
    private long _peakBufferedBytes;

    public S3BackupStorage(
        IAmazonS3 client,
        S3StorageOptions options,
        TimeProvider time,
        ILogger? logger = null,
        S3Redactor? redactor = null,
        S3ClockObserver? clock = null,
        IDisposable? owned = null)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(time);
        _client = client;
        _options = options;
        _time = time;
        _logger = logger ?? NullLogger.Instance;
        _redactor = redactor ?? S3Redactor.None;
        _clock = clock;
        _owned = owned;
        Capabilities = CapabilitiesFor(options.PartSize, options.ObjectLockPeriod);
    }

    public StorageCapabilities Capabilities { get; }

    public S3StorageOptions Options => _options;

    internal long PeakBufferedBytes => Interlocked.Read(ref _peakBufferedBytes);

    public static StorageCapabilities CapabilitiesFor(long partSize, TimeSpan? objectLockPeriod) => new()
    {
        AtomicPublish = true,
        SupportsImmutability = true,
        MaxObjectSizeBytes = S3PartPlan.MaxObjectSizeFor(partSize),
        StronglyConsistentListing = true,
        SupportsRangedReads = true,
        ReportsChecksum = false,
        ChecksumAlgorithm = null,
        ObjectLockPeriod = objectLockPeriod,
    };

    public async Task<StoredObject> PutAsync(
        string key,
        Stream content,
        StoragePutOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(content);
        var objectKey = ObjectKey(key);
        await CleanupLeftoversOnceAsync(cancellationToken).ConfigureAwait(false);
        var retainUntil = RetainUntil(options);
        var plan = S3PartPlan.For(_options.PartSize, options?.ExpectedLength);
        using var buffers = new PartBuffers(_options.UploadConcurrency);
        var reader = new PartReader(content);
        try
        {
            var firstSize = (int)plan.PartSize(1);
            var announced = options?.ExpectedLength is { } expected && expected >= 0 && expected < firstSize ? (int)expected + 1 : firstSize;
            var first = await buffers.RentAsync(announced, cancellationToken).ConfigureAwait(false);
            var firstLength = await reader.FillAsync(first, 0, announced, cancellationToken).ConfigureAwait(false);
            if (firstLength == announced && announced < firstSize)
            {
                first = buffers.Grow(first, firstSize);
                firstLength += await reader.FillAsync(first, firstLength, firstSize - firstLength, cancellationToken).ConfigureAwait(false);
            }

            if (firstLength < firstSize || await reader.AtEndAsync(cancellationToken).ConfigureAwait(false))
            {
                await GuardAsync(
                        "put",
                        () => PutSingleAsync(objectKey, first, firstLength, retainUntil, cancellationToken),
                        cancellationToken)
                    .ConfigureAwait(false);
                buffers.Return(first);
                return await DescribeStoredAsync(key, objectKey, firstLength, retainUntil, cancellationToken).ConfigureAwait(false);
            }

            var length = await PutMultipartAsync(objectKey, plan, buffers, reader, first, retainUntil, cancellationToken).ConfigureAwait(false);
            return await DescribeStoredAsync(key, objectKey, length, retainUntil, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            RecordPeak(buffers.PeakBytes);
        }
    }

    public async Task<Stream> OpenReadAsync(string key, long offset = 0, CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        var objectKey = ObjectKey(key);
        var request = new GetObjectRequest { BucketName = _options.Bucket, Key = objectKey };
        if (offset > 0)
        {
            request.ByteRange = new ByteRange(string.Create(CultureInfo.InvariantCulture, $"bytes={offset}-"));
        }

        try
        {
            var response = await _client.GetObjectAsync(request, cancellationToken).ConfigureAwait(false);
            return new ObjectReadStream(response);
        }
        catch (AmazonServiceException ex) when (offset > 0 && S3Errors.IsInvalidRange(ex))
        {
            return await StatAsync(key, cancellationToken).ConfigureAwait(false) is null
                ? throw NotFound(key)
                : new MemoryStream([], writable: false);
        }
        catch (AmazonServiceException ex) when (S3Errors.IsNotFound(ex) || string.Equals(ex.ErrorCode, "NoSuchKey", StringComparison.OrdinalIgnoreCase))
        {
            throw NotFound(key);
        }
        catch (Exception ex) when (!IsCallerCancellation(ex, cancellationToken))
        {
            throw Map(ex, "read");
        }
    }

    public async Task<StoredObject?> StatAsync(string key, CancellationToken cancellationToken = default)
    {
        var objectKey = ObjectKey(key);
        var head = await HeadAsync(objectKey, cancellationToken).ConfigureAwait(false);
        return head is null
            ? null
            : new StoredObject(key, head.ContentLength, ToUtc(head.LastModified)) { RetainUntilUtc = ToUtc(head.ObjectLockRetainUntilDate) };
    }

    public async IAsyncEnumerable<StoredObject> ListAsync(string prefix, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        StorageKey.ValidatePrefix(prefix);
        string? continuation = null;
        do
        {
            var request = new ListObjectsV2Request
            {
                BucketName = _options.Bucket,
                Prefix = _options.KeyPrefix + prefix,
                MaxKeys = ListPageSize,
                ContinuationToken = continuation,
            };
            var response = await GuardAsync("list", () => _client.ListObjectsV2Async(request, cancellationToken), cancellationToken).ConfigureAwait(false);
            foreach (var item in response.S3Objects ?? [])
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (item.Key is null || !item.Key.StartsWith(_options.KeyPrefix, StringComparison.Ordinal))
                {
                    continue;
                }

                var key = item.Key[_options.KeyPrefix.Length..];
                if (!StorageKey.IsValid(key) || !key.StartsWith(prefix, StringComparison.Ordinal))
                {
                    continue;
                }

                yield return new StoredObject(key, item.Size ?? 0, ToUtc(item.LastModified));
            }

            continuation = response.IsTruncated == true ? response.NextContinuationToken : null;
        }
        while (!string.IsNullOrEmpty(continuation));
    }

    public async Task<bool> DeleteAsync(string key, CancellationToken cancellationToken = default)
    {
        var objectKey = ObjectKey(key);
        var head = await HeadAsync(objectKey, cancellationToken).ConfigureAwait(false);
        if (head is null)
        {
            return false;
        }

        var versioned = !string.IsNullOrEmpty(head.VersionId) && !string.Equals(head.VersionId, "null", StringComparison.Ordinal);
        if (!versioned || _options.VersionedDelete == S3VersionedDelete.DeleteMarker)
        {
            await DeleteVersionAsync(objectKey, null, cancellationToken).ConfigureAwait(false);
            return true;
        }

        var versions = await ListVersionsAsync(objectKey, cancellationToken).ConfigureAwait(false);
        var ordered = versions
            .OrderBy(v => v.IsDeleteMarker == true ? 2 : v.IsLatest == true ? 1 : 0)
            .ToList();
        if (ordered.Count == 0)
        {
            await DeleteVersionAsync(objectKey, head.VersionId, cancellationToken).ConfigureAwait(false);
            return true;
        }

        foreach (var version in ordered)
        {
            await DeleteVersionAsync(objectKey, version.VersionId, cancellationToken).ConfigureAwait(false);
        }

        return true;
    }

    public async Task<StorageProbeResult> ProbeAsync(CancellationToken cancellationToken = default)
    {
        S3ProbeReport report;
        try
        {
            report = await InspectAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (StorageException ex)
        {
            return StorageProbeResult.Failed(ex.Code, ex.Message, reachable: ex.Kind != StorageErrorKind.Transient);
        }

        var result = new StorageProbeResult { Reachable = true, Detail = report.Describe(), ProbeBytes = ProbeSize };
        if (!report.BucketExists)
        {
            return result with { ErrorCode = S3Codes.BucketNotFound };
        }

        if (_options.ObjectLockMode != S3ObjectLockMode.None && report.ObjectLockEnabled != true)
        {
            return result with { ErrorCode = S3Codes.ObjectLockNotEnabled };
        }

        var key = $"{ProbeFolder}/{Guid.NewGuid():N}";
        var objectKey = _options.KeyPrefix + key;
        var payload = RandomNumberGenerator.GetBytes(ProbeSize);
        try
        {
            var shortLock = report.DefaultRetention is not null ? _time.GetUtcNow().AddSeconds(2) : (DateTimeOffset?)null;
            await GuardAsync("probe put", () => PutSingleAsync(objectKey, payload, payload.Length, shortLock, cancellationToken), cancellationToken).ConfigureAwait(false);
            result = result with { CanWrite = true };
            var stream = await OpenReadAsync(key, 0, cancellationToken).ConfigureAwait(false);
            await using (stream.ConfigureAwait(false))
            {
                using var copy = new MemoryStream();
                await stream.CopyToAsync(copy, cancellationToken).ConfigureAwait(false);
                result = result with { CanRead = copy.ToArray().AsSpan().SequenceEqual(payload) };
            }

            if (shortLock is { } until)
            {
                var wait = until - _time.GetUtcNow() + TimeSpan.FromSeconds(1);
                if (wait > TimeSpan.Zero)
                {
                    await Task.Delay(wait, _time, cancellationToken).ConfigureAwait(false);
                }
            }

            await DeleteAsync(key, cancellationToken).ConfigureAwait(false);
            result = result with { CanDelete = await StatAsync(key, cancellationToken).ConfigureAwait(false) is null };
            var skew = _clock?.LastSkew ?? report.ClockSkew;
            result = result with { Detail = (report with { ClockSkew = skew }).Describe(), ClockSkew = skew };
            if (skew is { } observed && observed.Duration() > _options.MaxClockSkew)
            {
                return result with { ErrorCode = S3Codes.ClockSkew };
            }

            return result.CanRead ? result : result with { ErrorCode = StorageErrorCodes.IntegrityMismatch };
        }
        catch (StorageException ex)
        {
            return result with { ErrorCode = ex.Code, Detail = ex.Message };
        }
    }

    public async Task<S3ProbeReport> InspectAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            await _client.ListObjectsV2Async(
                    new ListObjectsV2Request { BucketName = _options.Bucket, Prefix = _options.KeyPrefix, MaxKeys = 1 },
                    cancellationToken)
                .ConfigureAwait(false);
        }
        catch (AmazonServiceException ex) when (S3Errors.IsMissingBucket(ex))
        {
            return new S3ProbeReport { BucketExists = false, ClockSkew = _clock?.LastSkew };
        }
        catch (Exception ex) when (!IsCallerCancellation(ex, cancellationToken))
        {
            throw Map(ex, "probe");
        }

        string? versioning = null;
        try
        {
            var response = await _client.GetBucketVersioningAsync(
                    new GetBucketVersioningRequest { BucketName = _options.Bucket },
                    cancellationToken)
                .ConfigureAwait(false);
            versioning = response.VersioningConfig?.Status?.Value ?? "Off";
        }
        catch (AmazonServiceException)
        {
            versioning = null;
        }

        bool? lockEnabled = null;
        string? defaultRetention = null;
        try
        {
            var response = await _client.GetObjectLockConfigurationAsync(
                    new GetObjectLockConfigurationRequest { BucketName = _options.Bucket },
                    cancellationToken)
                .ConfigureAwait(false);
            var configuration = response.ObjectLockConfiguration;
            lockEnabled = configuration?.ObjectLockEnabled == ObjectLockEnabled.Enabled;
            if (configuration?.Rule?.DefaultRetention is { } retention)
            {
                defaultRetention = string.Create(
                    CultureInfo.InvariantCulture,
                    $"{retention.Mode?.Value ?? "?"} {(retention.Days is > 0 ? $"{retention.Days} days" : $"{retention.Years ?? 0} years")}");
            }
        }
        catch (AmazonServiceException ex) when (ex.ErrorCode is "ObjectLockConfigurationNotFoundError" or "ObjectLockConfigurationNotFound"
                                                    || (int)ex.StatusCode == 404)
        {
            lockEnabled = false;
        }
        catch (AmazonServiceException)
        {
            lockEnabled = null;
        }

        return new S3ProbeReport
        {
            BucketExists = true,
            Versioning = versioning,
            ObjectLockEnabled = lockEnabled,
            DefaultRetention = defaultRetention,
            ClockSkew = _clock?.LastSkew,
        };
    }

    public async Task<int> AbortLeftoverUploadsAsync(TimeSpan olderThan, CancellationToken cancellationToken = default)
    {
        var cutoff = _time.GetUtcNow() - olderThan;
        var aborted = 0;
        string? keyMarker = null;
        string? uploadMarker = null;
        do
        {
            var request = new ListMultipartUploadsRequest
            {
                BucketName = _options.Bucket,
                KeyMarker = keyMarker,
                UploadIdMarker = uploadMarker,
            };
            var response = await GuardAsync("list uploads", () => _client.ListMultipartUploadsAsync(request, cancellationToken), cancellationToken).ConfigureAwait(false);
            foreach (var upload in response.MultipartUploads ?? [])
            {
                if (upload.Key is { } key
                    && key.StartsWith(_options.KeyPrefix, StringComparison.Ordinal)
                    && ToUtc(upload.Initiated) is { } initiated
                    && initiated < cutoff)
                {
                    await AbortAsync(upload.Key, upload.UploadId).ConfigureAwait(false);
                    aborted++;
                }
            }

            var truncated = response.IsTruncated == true;
            keyMarker = truncated ? response.NextKeyMarker : null;
            uploadMarker = truncated ? response.NextUploadIdMarker : null;
        }
        while (!string.IsNullOrEmpty(keyMarker));

        return aborted;
    }

    public ValueTask DisposeAsync()
    {
        _client.Dispose();
        _owned?.Dispose();
        return ValueTask.CompletedTask;
    }

    internal static bool IsCallerCancellation(Exception exception, CancellationToken cancellationToken)
        => exception is OperationCanceledException && cancellationToken.IsCancellationRequested;

    internal static DateTimeOffset? ToUtc(DateTime? value) => value switch
    {
        null => null,
        { Kind: DateTimeKind.Unspecified } unspecified => new DateTimeOffset(unspecified, TimeSpan.Zero),
        { } known => new DateTimeOffset(known.ToUniversalTime(), TimeSpan.Zero),
    };

    private static string Base64Sha256(byte[] buffer, int length) => Convert.ToBase64String(SHA256.HashData(buffer.AsSpan(0, length)));

    [SuppressMessage("Security", "CA5351:Do Not Use Broken Cryptographic Algorithms", Justification = "Content-MD5 is the S3 integrity header for services without additional checksums; it is not used for security.")]
    private static string Base64Md5(byte[] buffer, int length) => Convert.ToBase64String(MD5.HashData(buffer.AsSpan(0, length)));

    private static StorageException NotFound(string key)
        => new(StorageErrorKind.NotFound, StorageErrorCodes.NotFound, $"Object '{key}' does not exist.");

    private string ObjectKey(string key) => _options.KeyPrefix + StorageKey.Validate(key);

    private StorageException Map(Exception exception, string operation) => S3Errors.Map(exception, operation, _redactor);

    private async Task<T> GuardAsync<T>(string operation, Func<Task<T>> call, CancellationToken cancellationToken)
    {
        try
        {
            return await call().ConfigureAwait(false);
        }
        catch (Exception ex) when (!IsCallerCancellation(ex, cancellationToken))
        {
            throw Map(ex, operation);
        }
    }

    private async Task<GetObjectMetadataResponse?> HeadAsync(string objectKey, CancellationToken cancellationToken)
    {
        var request = new GetObjectMetadataRequest { BucketName = _options.Bucket, Key = objectKey };
        if (_options.ChecksumMode == S3ChecksumMode.Sha256)
        {
            request.ChecksumMode = ChecksumMode.ENABLED;
        }

        try
        {
            return await _client.GetObjectMetadataAsync(request, cancellationToken).ConfigureAwait(false);
        }
        catch (AmazonServiceException ex) when (S3Errors.IsNotFound(ex))
        {
            return null;
        }
        catch (Exception ex) when (!IsCallerCancellation(ex, cancellationToken))
        {
            throw Map(ex, "stat");
        }
    }

    private async Task<StoredObject> DescribeStoredAsync(
        string key,
        string objectKey,
        long length,
        DateTimeOffset? retainUntil,
        CancellationToken cancellationToken)
    {
        var head = await HeadAsync(objectKey, cancellationToken).ConfigureAwait(false);
        if (head is null)
        {
            return new StoredObject(key, length, _time.GetUtcNow()) { RetainUntilUtc = retainUntil };
        }

        if (retainUntil is not null && head.ObjectLockRetainUntilDate is null)
        {
            throw new StorageException(
                StorageErrorKind.Permanent,
                S3Codes.ObjectLockNotEnabled,
                "The service stored the object without the requested Object Lock retention; enable Object Lock on the bucket and allow s3:GetObjectRetention.");
        }

        ContentHash? checksum = null;
        if (head.ChecksumSHA256 is { Length: > 0 } sha256
            && !sha256.Contains('-', StringComparison.Ordinal)
            && string.Equals(head.ChecksumType?.Value, "FULL_OBJECT", StringComparison.OrdinalIgnoreCase))
        {
            checksum = new ContentHash(ContentHash.Sha256, Convert.ToHexString(Convert.FromBase64String(sha256)));
        }

        return new StoredObject(key, head.ContentLength, ToUtc(head.LastModified))
        {
            Checksum = checksum,
            RetainUntilUtc = ToUtc(head.ObjectLockRetainUntilDate) ?? retainUntil,
        };
    }

    private DateTimeOffset? RetainUntil(StoragePutOptions? options)
    {
        var requested = options?.RetainUntilUtc
                        ?? (_options.ObjectLockPeriod is { } period ? _time.GetUtcNow() + period : null);
        if (requested is not { } value)
        {
            return null;
        }

        var milliseconds = value.ToUnixTimeMilliseconds();
        return DateTimeOffset.FromUnixTimeMilliseconds((milliseconds + 999) / 1000 * 1000);
    }

    private ObjectLockMode LockModeFor(DateTimeOffset? retainUntil)
        => _options.ObjectLockMode == S3ObjectLockMode.Compliance && retainUntil is not null
            ? ObjectLockMode.Compliance
            : ObjectLockMode.Governance;

    private void ApplyCommon(PutObjectRequest request, DateTimeOffset? retainUntil)
    {
        if (_options.StorageClass is { } storageClass)
        {
            request.StorageClass = new S3StorageClass(storageClass);
        }

        if (_options.ServerSideEncryption == S3ServerSideEncryption.S3Managed)
        {
            request.ServerSideEncryptionMethod = ServerSideEncryptionMethod.AES256;
        }
        else if (_options.ServerSideEncryption == S3ServerSideEncryption.Kms)
        {
            request.ServerSideEncryptionMethod = ServerSideEncryptionMethod.AWSKMS;
            request.ServerSideEncryptionKeyManagementServiceKeyId = _options.KmsKeyId;
        }

        if (retainUntil is { } until)
        {
            request.ObjectLockMode = LockModeFor(retainUntil);
            request.ObjectLockRetainUntilDate = until.UtcDateTime;
        }
    }

    private void ApplyCommon(InitiateMultipartUploadRequest request, DateTimeOffset? retainUntil)
    {
        if (_options.StorageClass is { } storageClass)
        {
            request.StorageClass = new S3StorageClass(storageClass);
        }

        if (_options.ServerSideEncryption == S3ServerSideEncryption.S3Managed)
        {
            request.ServerSideEncryptionMethod = ServerSideEncryptionMethod.AES256;
        }
        else if (_options.ServerSideEncryption == S3ServerSideEncryption.Kms)
        {
            request.ServerSideEncryptionMethod = ServerSideEncryptionMethod.AWSKMS;
            request.ServerSideEncryptionKeyManagementServiceKeyId = _options.KmsKeyId;
        }

        if (retainUntil is { } until)
        {
            request.ObjectLockMode = LockModeFor(retainUntil);
            request.ObjectLockRetainUntilDate = until.UtcDateTime;
        }

        if (_options.ChecksumMode == S3ChecksumMode.Sha256)
        {
            request.ChecksumAlgorithm = ChecksumAlgorithm.SHA256;
        }
    }

    private async Task<PutObjectResponse> PutSingleAsync(
        string objectKey,
        byte[] buffer,
        int length,
        DateTimeOffset? retainUntil,
        CancellationToken cancellationToken)
    {
        var request = new PutObjectRequest
        {
            BucketName = _options.Bucket,
            Key = objectKey,
            InputStream = new MemoryStream(buffer, 0, length, writable: false),
            AutoCloseStream = true,
            AutoResetStreamPosition = true,
            UseChunkEncoding = false,
        };
        request.Headers.ContentLength = length;
        if (_options.ChecksumMode == S3ChecksumMode.Sha256)
        {
            request.ChecksumAlgorithm = ChecksumAlgorithm.SHA256;
            request.ChecksumSHA256 = Base64Sha256(buffer, length);
        }
        else
        {
            request.MD5Digest = Base64Md5(buffer, length);
        }

        ApplyCommon(request, retainUntil);
        return await _client.PutObjectAsync(request, cancellationToken).ConfigureAwait(false);
    }

    private async Task<long> PutMultipartAsync(
        string objectKey,
        S3PartPlan plan,
        PartBuffers buffers,
        PartReader reader,
        byte[] first,
        DateTimeOffset? retainUntil,
        CancellationToken cancellationToken)
    {
        var initiate = new InitiateMultipartUploadRequest { BucketName = _options.Bucket, Key = objectKey };
        ApplyCommon(initiate, retainUntil);
        InitiateMultipartUploadResponse started;
        try
        {
            started = await GuardAsync("start upload", () => _client.InitiateMultipartUploadAsync(initiate, cancellationToken), cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            buffers.Return(first);
            throw;
        }

        var uploadId = started.UploadId;
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var parts = new List<Task<PartETag>>();
        long total = 0;
        try
        {
            parts.Add(UploadPartAsync(objectKey, uploadId, 1, first, first.Length, buffers, stop));
            total += first.Length;
            for (var partNumber = 2; ; partNumber++)
            {
                if (partNumber > S3PartPlan.MaxParts)
                {
                    if (await reader.AtEndAsync(stop.Token).ConfigureAwait(false))
                    {
                        break;
                    }

                    throw new StorageException(
                        StorageErrorKind.Permanent,
                        StorageErrorCodes.ObjectTooLarge,
                        string.Create(CultureInfo.InvariantCulture, $"The object needs more than {S3PartPlan.MaxParts} parts; it is larger than this target accepts ({plan.Capacity} bytes)."));
                }

                var size = (int)plan.PartSize(partNumber);
                var buffer = await buffers.RentAsync(size, stop.Token).ConfigureAwait(false);
                int length;
                try
                {
                    length = await reader.FillAsync(buffer, 0, size, stop.Token).ConfigureAwait(false);
                }
                catch
                {
                    buffers.Return(buffer);
                    throw;
                }

                if (length == 0)
                {
                    buffers.Return(buffer);
                    break;
                }

                parts.Add(UploadPartAsync(objectKey, uploadId, partNumber, buffer, length, buffers, stop));
                total += length;
                if (length < size)
                {
                    break;
                }
            }

            var etags = await Task.WhenAll(parts).ConfigureAwait(false);
            var complete = new CompleteMultipartUploadRequest
            {
                BucketName = _options.Bucket,
                Key = objectKey,
                UploadId = uploadId,
                PartETags = [.. etags.OrderBy(p => p.PartNumber)],
            };
            await GuardAsync("complete upload", () => _client.CompleteMultipartUploadAsync(complete, cancellationToken), cancellationToken).ConfigureAwait(false);
            return total;
        }
        catch (Exception ex)
        {
            await stop.CancelAsync().ConfigureAwait(false);
            try
            {
                await Task.WhenAll(parts).ConfigureAwait(false);
            }
            catch (Exception partFailure) when (partFailure is not null)
            {
                _ = partFailure;
            }

            await AbortAsync(objectKey, uploadId).ConfigureAwait(false);
            if (IsCallerCancellation(ex, cancellationToken))
            {
                throw;
            }

            var failedPart = parts.FirstOrDefault(p => p.IsFaulted)?.Exception?.InnerException;
            if (ex is OperationCanceledException && failedPart is not null)
            {
                throw Map(failedPart, "upload part");
            }

            throw ex is StorageException storage ? storage : Map(ex, "upload");
        }
    }

    private async Task<PartETag> UploadPartAsync(
        string objectKey,
        string uploadId,
        int partNumber,
        byte[] buffer,
        int length,
        PartBuffers buffers,
        CancellationTokenSource stop)
    {
        try
        {
            await Task.Yield();
            var request = new UploadPartRequest
            {
                BucketName = _options.Bucket,
                Key = objectKey,
                UploadId = uploadId,
                PartNumber = partNumber,
                InputStream = new MemoryStream(buffer, 0, length, writable: false),
                PartSize = length,
                UseChunkEncoding = false,
            };
            string? sha256 = null;
            if (_options.ChecksumMode == S3ChecksumMode.Sha256)
            {
                sha256 = Base64Sha256(buffer, length);
                request.ChecksumAlgorithm = ChecksumAlgorithm.SHA256;
                request.ChecksumSHA256 = sha256;
            }
            else
            {
                request.MD5Digest = Base64Md5(buffer, length);
            }

            try
            {
                var response = await _client.UploadPartAsync(request, stop.Token).ConfigureAwait(false);
                return new PartETag(partNumber, response.ETag) { ChecksumSHA256 = sha256 };
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !stop.IsCancellationRequested)
            {
                await stop.CancelAsync().ConfigureAwait(false);
                throw;
            }
        }
        finally
        {
            buffers.Return(buffer);
        }
    }

    private async Task AbortAsync(string objectKey, string uploadId)
    {
        try
        {
            await _client.AbortMultipartUploadAsync(
                    new AbortMultipartUploadRequest { BucketName = _options.Bucket, Key = objectKey, UploadId = uploadId },
                    CancellationToken.None)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            LogAbortFailed(objectKey, Map(ex, "abort upload").Code);
        }
    }

    private async Task CleanupLeftoversOnceAsync(CancellationToken cancellationToken)
    {
        if (Interlocked.Exchange(ref _leftoversChecked, 1) != 0)
        {
            return;
        }

        try
        {
            var aborted = await AbortLeftoverUploadsAsync(_options.LeftoverUploadAge, cancellationToken).ConfigureAwait(false);
            if (aborted > 0)
            {
                LogLeftoversAborted(aborted, _options.Bucket);
            }
        }
        catch (StorageException ex)
        {
            LogLeftoversFailed(_options.Bucket, ex.Code);
        }
    }

    private async Task<List<S3ObjectVersion>> ListVersionsAsync(string objectKey, CancellationToken cancellationToken)
    {
        var versions = new List<S3ObjectVersion>();
        string? keyMarker = null;
        string? versionMarker = null;
        do
        {
            var request = new ListVersionsRequest
            {
                BucketName = _options.Bucket,
                Prefix = objectKey,
                KeyMarker = keyMarker,
                VersionIdMarker = versionMarker,
            };
            var response = await GuardAsync("list versions", () => _client.ListVersionsAsync(request, cancellationToken), cancellationToken).ConfigureAwait(false);
            versions.AddRange((response.Versions ?? []).Where(v => string.Equals(v.Key, objectKey, StringComparison.Ordinal)));
            var truncated = response.IsTruncated == true;
            keyMarker = truncated ? response.NextKeyMarker : null;
            versionMarker = truncated ? response.NextVersionIdMarker : null;
        }
        while (!string.IsNullOrEmpty(keyMarker));

        return versions;
    }

    private async Task DeleteVersionAsync(string objectKey, string? versionId, CancellationToken cancellationToken)
    {
        var request = new DeleteObjectRequest { BucketName = _options.Bucket, Key = objectKey, VersionId = versionId };
        try
        {
            await _client.DeleteObjectAsync(request, cancellationToken).ConfigureAwait(false);
        }
        catch (AmazonServiceException ex) when (versionId is not null && (S3Errors.IsLockRefusal(ex) || (int)ex.StatusCode is 400 or 403))
        {
            var retention = await FindRetentionAsync(objectKey, versionId, cancellationToken).ConfigureAwait(false);
            if (retention.Locked)
            {
                throw new StorageException(
                    StorageErrorKind.ImmutableRefused,
                    StorageErrorCodes.ObjectImmutable,
                    retention.RetainUntilUtc is { } until
                        ? string.Create(CultureInfo.InvariantCulture, $"The object is locked by S3 Object Lock until {until:O}.")
                        : "The object is locked by an S3 legal hold.",
                    retainUntilUtc: retention.RetainUntilUtc);
            }

            throw Map(ex, "delete");
        }
        catch (Exception ex) when (!IsCallerCancellation(ex, cancellationToken))
        {
            throw Map(ex, "delete");
        }
    }

    private async Task<(bool Locked, DateTimeOffset? RetainUntilUtc)> FindRetentionAsync(string objectKey, string versionId, CancellationToken cancellationToken)
    {
        DateTimeOffset? until = null;
        try
        {
            var retention = await _client.GetObjectRetentionAsync(
                    new GetObjectRetentionRequest { BucketName = _options.Bucket, Key = objectKey, VersionId = versionId },
                    cancellationToken)
                .ConfigureAwait(false);
            until = ToUtc(retention.Retention?.RetainUntilDate);
        }
        catch (AmazonServiceException)
        {
            until = null;
        }

        if (until is { } date && date > _time.GetUtcNow())
        {
            return (true, date);
        }

        try
        {
            var hold = await _client.GetObjectLegalHoldAsync(
                    new GetObjectLegalHoldRequest { BucketName = _options.Bucket, Key = objectKey, VersionId = versionId },
                    cancellationToken)
                .ConfigureAwait(false);
            if (hold.LegalHold?.Status == ObjectLockLegalHoldStatus.On)
            {
                return (true, null);
            }
        }
        catch (AmazonServiceException)
        {
            return (false, null);
        }

        return (false, null);
    }

    private void RecordPeak(long peak)
    {
        var current = Interlocked.Read(ref _peakBufferedBytes);
        while (peak > current)
        {
            var previous = Interlocked.CompareExchange(ref _peakBufferedBytes, peak, current);
            if (previous == current)
            {
                return;
            }

            current = previous;
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Aborted {Count} incomplete multipart uploads left behind in bucket {Bucket}.")]
    private partial void LogLeftoversAborted(int count, string bucket);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Looking for incomplete multipart uploads in bucket {Bucket} failed ({Code}); a bucket lifecycle rule should remove them.")]
    private partial void LogLeftoversFailed(string bucket, string code);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Aborting the multipart upload of {Key} failed ({Code}); the leftover clean-up or a lifecycle rule will remove it.")]
    private partial void LogAbortFailed(string key, string code);

    internal sealed class PartBuffers : IDisposable
    {
        private readonly SemaphoreSlim _slots;
        private readonly ConcurrentBag<byte[]> _free = [];
        private long _allocated;
        private long _peak;

        public PartBuffers(int concurrency)
        {
            _slots = new SemaphoreSlim(concurrency, concurrency);
        }

        public long PeakBytes => Interlocked.Read(ref _peak);

        public async Task<byte[]> RentAsync(int size, CancellationToken cancellationToken)
        {
            await _slots.WaitAsync(cancellationToken).ConfigureAwait(false);
            while (_free.TryTake(out var candidate))
            {
                if (candidate.Length == size)
                {
                    return candidate;
                }

                Interlocked.Add(ref _allocated, -candidate.Length);
            }

            var buffer = new byte[size];
            Track(size);
            return buffer;
        }

        private void Track(int size)
        {
            var allocated = Interlocked.Add(ref _allocated, size);
            var peak = Interlocked.Read(ref _peak);
            while (allocated > peak)
            {
                var previous = Interlocked.CompareExchange(ref _peak, allocated, peak);
                if (previous == peak)
                {
                    break;
                }

                peak = previous;
            }
        }

        public byte[] Grow(byte[] buffer, int size)
        {
            var grown = new byte[size];
            Track(size);
            buffer.AsSpan().CopyTo(grown);
            Interlocked.Add(ref _allocated, -buffer.Length);
            return grown;
        }

        public void Return(byte[] buffer)
        {
            _free.Add(buffer);
            _slots.Release();
        }

        public void Dispose() => _slots.Dispose();
    }

    internal sealed class PartReader(Stream source)
    {
        private int _pending = -1;
        private bool _ended;

        public async Task<int> FillAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            var total = 0;
            if (_pending >= 0 && count > 0)
            {
                buffer[offset] = (byte)_pending;
                _pending = -1;
                total = 1;
            }

            while (total < count && !_ended)
            {
                var read = await source.ReadAsync(buffer.AsMemory(offset + total, count - total), cancellationToken).ConfigureAwait(false);
                if (read == 0)
                {
                    _ended = true;
                    break;
                }

                total += read;
            }

            return total;
        }

        public async Task<bool> AtEndAsync(CancellationToken cancellationToken)
        {
            if (_pending >= 0)
            {
                return false;
            }

            if (_ended)
            {
                return true;
            }

            var one = new byte[1];
            var read = await source.ReadAsync(one, cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                _ended = true;
                return true;
            }

            _pending = one[0];
            return false;
        }
    }

    private sealed class ObjectReadStream(GetObjectResponse response) : Stream
    {
        private readonly Stream _inner = response.ResponseStream;

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count) => _inner.Read(buffer, offset, count);

        public override int Read(Span<byte> buffer) => _inner.Read(buffer);

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            => _inner.ReadAsync(buffer, cancellationToken);

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => _inner.ReadAsync(buffer, offset, count, cancellationToken);

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _inner.Dispose();
                response.Dispose();
            }

            base.Dispose(disposing);
        }
    }
}
