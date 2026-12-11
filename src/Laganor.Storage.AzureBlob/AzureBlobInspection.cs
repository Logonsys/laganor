using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Azure;
using Azure.Storage.Blobs.Models;
using Azure.Storage.Blobs.Specialized;
using Laganor.Core.Preflight;
using Laganor.Core.Storage;

namespace Laganor.Storage.AzureBlob;

public static class AzureBlobFindings
{
    public const string ImmutabilityEnabled = "azure-blob.immutability-enabled";
    public const string PermissionsBroad = "azure-blob.permissions-broad";
    public const string ReasonAccountKey = "azure-blob.reason-account-key";
    public const string ReasonAccountSas = "azure-blob.reason-account-sas";
    public const string ReasonSasExtra = "azure-blob.reason-sas-extra";
    public const string ReasonListContainers = "azure-blob.reason-list-containers";

    public const string NeededSasPermissions = "racwdxl";
}

public static class AzureSasToken
{
    public static string? Parameter(string token, string name)
    {
        ArgumentNullException.ThrowIfNull(token);
        foreach (var pair in token.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var cut = pair.IndexOf('=', StringComparison.Ordinal);
            if (cut > 0 && string.Equals(pair[..cut], name, StringComparison.Ordinal))
            {
                return Uri.UnescapeDataString(pair[(cut + 1)..]);
            }
        }

        return null;
    }

    public static IReadOnlyList<string> BroadReasons(string token, bool immutability)
    {
        ArgumentNullException.ThrowIfNull(token);
        var reasons = new List<string>();
        if (Parameter(token, "ss") is not null || Parameter(token, "srt") is not null)
        {
            reasons.Add(AzureBlobFindings.ReasonAccountSas);
        }

        var needed = AzureBlobFindings.NeededSasPermissions + (immutability ? "i" : "");
        var granted = Parameter(token, "sp") ?? "";
        if (granted.Any(p => !needed.Contains(p, StringComparison.Ordinal)))
        {
            reasons.Add(AzureBlobFindings.ReasonSasExtra);
        }

        return reasons;
    }
}

public sealed partial class AzureBlobBackupStorage
{
    public static readonly TimeSpan LockTestPeriod = TimeSpan.FromMinutes(1);

    private const int LargeTestBlock = 1024 * 1024;

    internal AzureBlobAuthentication Authentication => _settings.Authentication;

    internal string? SasToken { get; init; }

    public async Task<StorageProtectionFacts> ReadProtectionAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            var properties = (await _container.GetPropertiesAsync(cancellationToken: cancellationToken).ConfigureAwait(false)).Value;
            return new StorageProtectionFacts
            {
                Supported = true,
                Reachable = true,
                Versioning = properties.HasImmutableStorageWithVersioning ? StorageVersioning.On : StorageVersioning.Unknown,
                LockEnabled = properties.HasImmutableStorageWithVersioning,
                ContainerPolicy = properties.HasImmutabilityPolicy,
                LegalHold = properties.HasLegalHold,
            };
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            var mapped = AzureBlobErrors.Map(ex, cancellationToken);
            return new StorageProtectionFacts { Supported = true, Reachable = mapped.Kind != StorageErrorKind.Transient, ErrorCode = mapped.Code };
        }
    }

    public async Task InspectAsync(StorageInspectionContext context, PreflightReportBuilder report, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(report);
        await RemoveProbeLeftoversAsync(cancellationToken).ConfigureAwait(false);
        var facts = await ReadProtectionAsync(cancellationToken).ConfigureAwait(false);
        var arguments = new Dictionary<string, string>
        {
            ["lock"] = facts.LockEnabled switch { true => "on", false => "off", null => "unknown" },
            ["containerPolicy"] = facts.ContainerPolicy switch { true => "on", false => "off", null => "unknown" },
            ["legalHold"] = facts.LegalHold switch { true => "on", false => "off", null => "unknown" },
        };
        if (_settings.Immutability == AzureBlobImmutability.None)
        {
            report.Add(StorageCheckKinds.Protection, CheckStatus.Ok, StorageFindings.ProtectionOff, arguments);
        }
        else if (facts.LockEnabled != true)
        {
            report.Add(StorageCheckKinds.Protection, CheckStatus.Error, StorageFindings.LockNotEnabled, arguments);
        }
        else
        {
            report.Add(StorageCheckKinds.Protection, CheckStatus.Ok, AzureBlobFindings.ImmutabilityEnabled, arguments);
            await TestLockAsync(report, cancellationToken).ConfigureAwait(false);
        }

        await TestLargeUploadAsync(context, report, cancellationToken).ConfigureAwait(false);
        StoragePreflight.AddClock(report, context.Probe.ClockSkew, _skewLimit);
        StoragePreflight.AddPermissions(report, AzureBlobStorageProvider.ProviderKind, await BroadPermissionsAsync(cancellationToken).ConfigureAwait(false), AzureBlobFindings.PermissionsBroad);
    }

    private async Task TestLockAsync(PreflightReportBuilder report, CancellationToken cancellationToken)
    {
        var arguments = new Dictionary<string, string>
        {
            [StorageCheckArguments.LockSeconds] = ((long)LockTestPeriod.TotalSeconds).ToString(CultureInfo.InvariantCulture),
        };
        var blob = _container.GetBlockBlobClient(BlobName($"{ProbeDirectory}/lock-{Guid.NewGuid():N}"));
        try
        {
            await blob.UploadAsync(
                    new MemoryStream(RandomNumberGenerator.GetBytes(64), writable: false),
                    new BlobUploadOptions
                    {
                        ImmutabilityPolicy = new BlobImmutabilityPolicy
                        {
                            ExpiresOn = _time.GetUtcNow() + LockTestPeriod,
                            PolicyMode = BlobImmutabilityPolicyMode.Unlocked,
                        },
                    },
                    cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            var mapped = AzureBlobErrors.Map(ex, cancellationToken);
            report.Add(StorageCheckKinds.LockTest, CheckStatus.Error, StorageFindings.LockNotHeld, StoragePreflight.Code(mapped.Code), mapped.Message);
            return;
        }

        try
        {
            await blob.DeleteAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
            report.Add(StorageCheckKinds.LockTest, CheckStatus.Error, StorageFindings.LockNotHeld, arguments);
        }
        catch (RequestFailedException ex) when (AzureBlobErrors.Classify(ex.Status, ex.ErrorCode).Kind == StorageErrorKind.ImmutableRefused)
        {
            report.Add(StorageCheckKinds.LockTest, CheckStatus.Ok, StorageFindings.LockHolds, arguments);
            await TryReleaseAsync(blob, cancellationToken).ConfigureAwait(false);
        }
        catch (RequestFailedException ex)
        {
            var mapped = AzureBlobErrors.FromResponse(ex.Status, ex.ErrorCode, null);
            report.Add(StorageCheckKinds.LockTest, CheckStatus.Error, StorageFindings.LockNotHeld, StoragePreflight.Code(mapped.Code), mapped.Message);
        }
    }

    private static async Task TryReleaseAsync(BlockBlobClient blob, CancellationToken cancellationToken)
    {
        try
        {
            await blob.DeleteImmutabilityPolicyAsync(cancellationToken).ConfigureAwait(false);
            await blob.DeleteIfExistsAsync(DeleteSnapshotsOption.IncludeSnapshots, cancellationToken: cancellationToken).ConfigureAwait(false);
        }
        catch (RequestFailedException)
        {
            return;
        }
    }

    private async Task TestLargeUploadAsync(StorageInspectionContext context, PreflightReportBuilder report, CancellationToken cancellationToken)
    {
        var blob = _container.GetBlockBlobClient(BlobName($"{ProbeDirectory}/blocks-{Guid.NewGuid():N}"));
        var ids = new List<string>();
        try
        {
            for (var index = 0; index < 2; index++)
            {
                var id = Convert.ToBase64String(Encoding.ASCII.GetBytes(index.ToString("D6", CultureInfo.InvariantCulture)));
                using var block = new MemoryStream(RandomNumberGenerator.GetBytes(index == 0 ? LargeTestBlock : 1024), writable: false);
                await blob.StageBlockAsync(id, block, cancellationToken: cancellationToken).ConfigureAwait(false);
                ids.Add(id);
            }

            await blob.CommitBlockListAsync(ids, cancellationToken: cancellationToken).ConfigureAwait(false);
            var size = (await blob.GetPropertiesAsync(cancellationToken: cancellationToken).ConfigureAwait(false)).Value.ContentLength;
            await blob.DeleteIfExistsAsync(DeleteSnapshotsOption.IncludeSnapshots, cancellationToken: cancellationToken).ConfigureAwait(false);
            if (size != LargeTestBlock + 1024)
            {
                report.Add(StorageCheckKinds.LargeUploads, CheckStatus.Error, StorageFindings.LargeUploadsFailed, StoragePreflight.Code(StorageErrorCodes.IntegrityMismatch));
                return;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            var mapped = AzureBlobErrors.Map(ex, cancellationToken);
            report.Add(StorageCheckKinds.LargeUploads, CheckStatus.Error, StorageFindings.LargeUploadsFailed, StoragePreflight.Code(mapped.Code), mapped.Message);
            return;
        }

        var arguments = new Dictionary<string, string>
        {
            [StorageCheckArguments.PartBytes] = StoragePreflight.Invariant(_settings.BlockSizeBytes),
            [StorageCheckArguments.MaxParts] = StoragePreflight.Invariant(BlockPlan.MaxBlocks),
        };
        if (context.LargestBackupBytes is not { } largest)
        {
            report.Add(StorageCheckKinds.LargeUploads, CheckStatus.Ok, StorageFindings.LargeUploadsOk, arguments);
            return;
        }

        arguments[StorageCheckArguments.LargestBytes] = StoragePreflight.Invariant(largest);
        var initial = BlockPlan.InitialBlockSize(_settings.BlockSizeBytes, largest);
        if (BlockPlan.Capacity(initial) < largest)
        {
            report.Add(StorageCheckKinds.LargeUploads, CheckStatus.Error, StorageFindings.LargeUploadsTooLarge, arguments);
            return;
        }

        arguments[StorageCheckArguments.Parts] = StoragePreflight.Invariant(BlocksFor(initial, largest));
        report.Add(StorageCheckKinds.LargeUploads, CheckStatus.Ok, StorageFindings.LargeUploadsFits, arguments);
    }

    internal static int BlocksFor(long initialBlockSize, long length)
    {
        long total = 0;
        for (var index = 0; index < BlockPlan.MaxBlocks; index++)
        {
            total += BlockPlan.BlockSize(initialBlockSize, index);
            if (total >= length)
            {
                return index + 1;
            }
        }

        return BlockPlan.MaxBlocks;
    }

    private async Task<List<string>> BroadPermissionsAsync(CancellationToken cancellationToken)
    {
        var reasons = new List<string>();
        switch (_settings.Authentication)
        {
            case AzureBlobAuthentication.SharedKey:
                reasons.Add(AzureBlobFindings.ReasonAccountKey);
                break;
            case AzureBlobAuthentication.Sas when SasToken is not null:
                reasons.AddRange(AzureSasToken.BroadReasons(SasToken, _settings.Immutability != AzureBlobImmutability.None));
                break;
        }

        if (_settings.Authentication != AzureBlobAuthentication.SharedKey)
        {
            try
            {
                await foreach (var page in _service.GetBlobContainersAsync(cancellationToken: cancellationToken).AsPages(pageSizeHint: 1).ConfigureAwait(false))
                {
                    _ = page;
                    reasons.Add(AzureBlobFindings.ReasonListContainers);
                    break;
                }
            }
            catch (RequestFailedException)
            {
                return reasons;
            }
        }

        return reasons;
    }

    private async Task RemoveProbeLeftoversAsync(CancellationToken cancellationToken)
    {
        var cutoff = _time.GetUtcNow() - TimeSpan.FromMinutes(2);
        try
        {
            await foreach (var item in _container.GetBlobsAsync(new GetBlobsOptions { Prefix = _namePrefix + ProbeDirectory + "/" }, cancellationToken).ConfigureAwait(false))
            {
                if (item.Properties.LastModified is { } modified && modified < cutoff)
                {
                    try
                    {
                        await _container.GetBlobClient(item.Name).DeleteIfExistsAsync(DeleteSnapshotsOption.IncludeSnapshots, cancellationToken: cancellationToken).ConfigureAwait(false);
                    }
                    catch (RequestFailedException)
                    {
                        continue;
                    }
                }
            }
        }
        catch (RequestFailedException)
        {
            return;
        }
    }
}
