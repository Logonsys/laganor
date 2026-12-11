using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Azure;
using Azure.Storage;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using Azure.Storage.Blobs.Specialized;
using Laganor.Core.Catalog;
using Laganor.Core.Storage;

namespace Laganor.Storage.AzureBlob;

public sealed partial class AzureBlobBackupStorage : IBackupStorage, IStorageInspector
{
    public const string ProbeDirectory = ".laganor-probe";
    public const string Sha256MetadataName = "laganor_sha256";
    public const int DefaultListPageSize = 5000;
    public const int ProbeSize = 1024 * 1024;

    private static readonly TimeSpan _skewLimit = TimeSpan.FromMinutes(15);

    private readonly BlobServiceClient _service;
    private readonly BlobContainerClient _container;
    private readonly AzureBlobSettings _settings;
    private readonly TimeProvider _time;
    private readonly string _namePrefix;

    public AzureBlobBackupStorage(BlobServiceClient service, AzureBlobSettings settings, TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(service);
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(time);
        _service = service;
        _settings = settings;
        _time = time;
        _container = service.GetBlobContainerClient(settings.Container);
        _namePrefix = settings.Prefix.Length == 0 ? "" : settings.Prefix + StorageKey.Separator;
        Capabilities = CapabilitiesFor(
            settings.Immutability != AzureBlobImmutability.None,
            settings.Immutability != AzureBlobImmutability.None && settings.ImmutabilityDays is > 0
                ? TimeSpan.FromDays(settings.ImmutabilityDays.Value)
                : null);
    }

    public StorageCapabilities Capabilities { get; }

    public AzureBlobSettings Settings => _settings;

    internal int ListPageSize { get; set; } = DefaultListPageSize;

    internal long LastPutPeakBufferedBytes { get; private set; }

    public static StorageCapabilities CapabilitiesFor(bool immutability, TimeSpan? lockPeriod = null) => new()
    {
        AtomicPublish = true,
        SupportsImmutability = immutability,
        ObjectLockPeriod = lockPeriod,
        MaxObjectSizeBytes = BlockPlan.MaxObjectSizeBytes,
        StronglyConsistentListing = true,
        SupportsRangedReads = true,
        ReportsChecksum = false,
        ChecksumAlgorithm = null,
    };

    public async Task<StoredObject> PutAsync(
        string key,
        Stream content,
        StoragePutOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        var name = BlobName(key);
        ArgumentNullException.ThrowIfNull(content);
        var retainUntil = RetainUntil(options);
        var blob = _container.GetBlockBlobClient(name);
        try
        {
            var uploader = new BlockUploader(
                new Stager(blob),
                BlockPlan.InitialBlockSize(_settings.BlockSizeBytes, options?.ExpectedLength),
                _settings.UploadConcurrency,
                _time);
            BlockUploadResult upload;
            try
            {
                upload = await uploader.UploadAsync(content, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                LastPutPeakBufferedBytes = uploader.PeakBufferedBytes;
            }

            var commit = CommitOptions(key, upload.Sha256, retainUntil);
            var response = await blob.CommitBlockListAsync(upload.BlockIds, commit, cancellationToken).ConfigureAwait(false);
            return new StoredObject(key, upload.Length, response.Value.LastModified) { RetainUntilUtc = retainUntil };
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            throw AzureBlobErrors.Map(ex, cancellationToken);
        }
    }

    public async Task<Stream> OpenReadAsync(string key, long offset = 0, CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        var name = BlobName(key);
        var blob = _container.GetBlobClient(name);
        try
        {
            var properties = (await blob.GetPropertiesAsync(cancellationToken: cancellationToken).ConfigureAwait(false)).Value;
            if (string.Equals(properties.AccessTier, AccessTier.Archive.ToString(), StringComparison.OrdinalIgnoreCase)
                || !string.IsNullOrEmpty(properties.ArchiveStatus))
            {
                throw AzureBlobErrors.FromResponse(409, "BlobArchived", null);
            }

            if (offset >= properties.ContentLength)
            {
                return new MemoryStream([], writable: false);
            }

            var stream = await blob.OpenReadAsync(
                    new BlobOpenReadOptions(allowModifications: false)
                    {
                        Position = offset,
                        BufferSize = AzureBlobClients.TransactionalChecksumLimitBytes,
                        Conditions = new BlobRequestConditions { IfMatch = properties.ETag },
                    },
                    cancellationToken)
                .ConfigureAwait(false);
            return new MappedReadStream(stream);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            throw AzureBlobErrors.Map(ex, cancellationToken);
        }
    }

    public async Task<StoredObject?> StatAsync(string key, CancellationToken cancellationToken = default)
    {
        var name = BlobName(key);
        try
        {
            var properties = (await _container.GetBlobClient(name).GetPropertiesAsync(cancellationToken: cancellationToken).ConfigureAwait(false)).Value;
            return new StoredObject(key, properties.ContentLength, properties.LastModified)
            {
                RetainUntilUtc = properties.ImmutabilityPolicy?.ExpiresOn,
            };
        }
        catch (RequestFailedException ex) when (AzureBlobErrors.Classify(ex.Status, ex.ErrorCode).Kind == StorageErrorKind.NotFound)
        {
            return null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            throw AzureBlobErrors.Map(ex, cancellationToken);
        }
    }

    public async IAsyncEnumerable<StoredObject> ListAsync(string prefix, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        StorageKey.ValidatePrefix(prefix);
        var traits = _settings.Immutability == AzureBlobImmutability.None ? BlobTraits.None : BlobTraits.ImmutabilityPolicy;
        var pages = _container
            .GetBlobsAsync(new GetBlobsOptions { Traits = traits, Prefix = _namePrefix + prefix }, cancellationToken)
            .AsPages(pageSizeHint: ListPageSize)
            .GetAsyncEnumerator(cancellationToken);
        await using (pages.ConfigureAwait(false))
        {
            while (true)
            {
                bool more;
                try
                {
                    more = await pages.MoveNextAsync().ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
                {
                    throw AzureBlobErrors.Map(ex, cancellationToken);
                }

                if (!more)
                {
                    yield break;
                }

                foreach (var item in pages.Current.Values)
                {
                    if (item.Deleted || !item.Name.StartsWith(_namePrefix, StringComparison.Ordinal))
                    {
                        continue;
                    }

                    var key = item.Name[_namePrefix.Length..];
                    if (!StorageKey.IsValid(key) || !key.StartsWith(prefix, StringComparison.Ordinal) || IsProbeKey(key))
                    {
                        continue;
                    }

                    yield return new StoredObject(key, item.Properties.ContentLength ?? 0, item.Properties.LastModified)
                    {
                        RetainUntilUtc = item.Properties.ImmutabilityPolicy?.ExpiresOn,
                    };
                }
            }
        }
    }

    public async Task<bool> DeleteAsync(string key, CancellationToken cancellationToken = default)
    {
        var name = BlobName(key);
        var blob = _container.GetBlobClient(name);
        try
        {
            var response = await blob.DeleteIfExistsAsync(DeleteSnapshotsOption.IncludeSnapshots, cancellationToken: cancellationToken)
                .ConfigureAwait(false);
            return response.Value;
        }
        catch (RequestFailedException ex) when (AzureBlobErrors.Classify(ex.Status, ex.ErrorCode).Kind == StorageErrorKind.ImmutableRefused)
        {
            var retainUntil = await TryRetainUntilAsync(blob, cancellationToken).ConfigureAwait(false);
            throw AzureBlobErrors.FromResponse(ex.Status, ex.ErrorCode, null, retainUntil);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            throw AzureBlobErrors.Map(ex, cancellationToken);
        }
    }

    public async Task<StorageProbeResult> ProbeAsync(CancellationToken cancellationToken = default)
    {
        var facts = new List<string>();
        var result = new StorageProbeResult();
        string? errorCode = null;
        try
        {
            var container = await ReadContainerAsync(facts, cancellationToken).ConfigureAwait(false);
            if (container.Failure is { } failure)
            {
                return StorageProbeResult.Failed(failure.Code, Detail(facts, failure.Message), reachable: container.Reachable);
            }

            result = result with { Reachable = true, ProbeBytes = ProbeSize, ClockSkew = container.Skew };
            if (container.Skew is { } skew && skew.Duration() > _skewLimit)
            {
                errorCode = AzureBlobCodes.ClockSkew;
            }

            if (_settings.Immutability != AzureBlobImmutability.None && container.ImmutableStorageWithVersioning == false)
            {
                errorCode ??= AzureBlobCodes.ImmutabilityNotEnabled;
            }

            await ReadSoftDeleteAsync(facts, cancellationToken).ConfigureAwait(false);

            var key = $"{ProbeDirectory}/{Guid.NewGuid():N}";
            var blob = _container.GetBlockBlobClient(BlobName(key));
            var payload = RandomNumberGenerator.GetBytes(ProbeSize);
            var stored = await blob.UploadAsync(
                    new MemoryStream(payload, writable: false),
                    new BlobUploadOptions { Conditions = new BlobRequestConditions { IfNoneMatch = ETag.All } },
                    cancellationToken)
                .ConfigureAwait(false);
            result = result with { CanWrite = true };
            facts.Add(stored.Value.VersionId is null ? "versioning: off" : "versioning: on");

            var read = await blob.DownloadContentAsync(
                    new BlobDownloadOptions { TransferValidation = new DownloadTransferValidationOptions { ChecksumAlgorithm = StorageChecksumAlgorithm.None } },
                    cancellationToken)
                .ConfigureAwait(false);
            result = result with { CanRead = read.Value.Content.ToMemory().Span.SequenceEqual(payload) };

            await blob.DeleteIfExistsAsync(DeleteSnapshotsOption.IncludeSnapshots, cancellationToken: cancellationToken).ConfigureAwait(false);
            if (stored.Value.VersionId is { } versionId)
            {
                await DeleteProbeVersionAsync(blob, versionId, facts, cancellationToken).ConfigureAwait(false);
            }

            result = result with { CanDelete = !(await blob.ExistsAsync(cancellationToken).ConfigureAwait(false)).Value };
            if (!result.CanRead)
            {
                errorCode ??= StorageErrorCodes.IntegrityMismatch;
            }

            return result with { ErrorCode = errorCode, Detail = Detail(facts, null) };
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            var mapped = AzureBlobErrors.Map(ex, cancellationToken);
            return result with { ErrorCode = mapped.Code, Detail = Detail(facts, mapped.Message) };
        }
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    internal static bool IsProbeKey(string key)
        => key.StartsWith(ProbeDirectory + StorageKey.Separator, StringComparison.Ordinal);

    internal string BlobName(string key)
    {
        StorageKey.Validate(key);
        if (!AzureBlobNames.IsSupportedKey(key))
        {
            throw new StorageException(
                StorageErrorKind.Permanent,
                AzureBlobCodes.UnsupportedKey,
                "The storage key has a segment that ends with a dot, which Azure Blob Storage does not keep reliably.");
        }

        var name = _namePrefix + key;
        if (name.Length > AzureBlobNames.MaxBlobNameLength)
        {
            throw new StorageException(
                StorageErrorKind.Permanent,
                AzureBlobCodes.NameTooLong,
                $"The blob name would be longer than {AzureBlobNames.MaxBlobNameLength} characters.");
        }

        return name;
    }

    internal DateTimeOffset? RetainUntil(StoragePutOptions? options)
    {
        DateTimeOffset? configured = _settings is { Immutability: not AzureBlobImmutability.None, ImmutabilityDays: { } days }
            ? _time.GetUtcNow().AddDays(days)
            : null;
        var requested = options?.RetainUntilUtc;
        if (configured is null)
        {
            return requested;
        }

        return requested is { } value && value > configured ? value : configured;
    }

    internal CommitBlockListOptions CommitOptions(string key, byte[] sha256, DateTimeOffset? retainUntil)
    {
        var options = new CommitBlockListOptions
        {
            HttpHeaders = new BlobHttpHeaders { ContentType = "application/octet-stream" },
            Metadata = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                [Sha256MetadataName] = Convert.ToHexString(sha256),
            },
            AccessTier = TierFor(key),
        };

        if (retainUntil is { } until)
        {
            options.ImmutabilityPolicy = new BlobImmutabilityPolicy
            {
                ExpiresOn = until,
                PolicyMode = _settings.Immutability == AzureBlobImmutability.Locked
                    ? BlobImmutabilityPolicyMode.Locked
                    : BlobImmutabilityPolicyMode.Unlocked,
            };
        }

        return options;
    }

    internal AccessTier? TierFor(string key)
    {
        var tier = _settings.AccessTier;
        if (tier is null)
        {
            return null;
        }

        if (tier == AzureBlobAccessTier.Archive && IsManifestKey(key))
        {
            return null;
        }

        return tier.Value switch
        {
            AzureBlobAccessTier.Hot => AccessTier.Hot,
            AzureBlobAccessTier.Cool => AccessTier.Cool,
            AzureBlobAccessTier.Cold => AccessTier.Cold,
            _ => AccessTier.Archive,
        };
    }

    private static bool IsManifestKey(string key)
    {
        var name = StorageKey.NameOf(key);
        return name is ArtifactKeys.EncryptedManifestName or ArtifactKeys.PlainManifestName;
    }

    private static string Detail(List<string> facts, string? failure)
    {
        var builder = new StringBuilder();
        if (failure is not null)
        {
            builder.Append(failure);
        }

        foreach (var fact in facts)
        {
            if (builder.Length > 0)
            {
                builder.Append("; ");
            }

            builder.Append(fact);
        }

        return AzureBlobErrors.Redact(builder.ToString());
    }

    private static async Task<DateTimeOffset?> TryRetainUntilAsync(BlobClient blob, CancellationToken cancellationToken)
    {
        try
        {
            var properties = await blob.GetPropertiesAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
            return properties.Value.ImmutabilityPolicy?.ExpiresOn;
        }
        catch (RequestFailedException)
        {
            return null;
        }
    }

    private static async Task DeleteProbeVersionAsync(BlockBlobClient blob, string versionId, List<string> facts, CancellationToken cancellationToken)
    {
        try
        {
            await blob.WithVersion(versionId).DeleteIfExistsAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
        }
        catch (RequestFailedException ex)
        {
            facts.Add($"the probe's previous version could not be deleted ({AzureBlobErrors.Classify(ex.Status, ex.ErrorCode).Code})");
        }
    }

    private async Task<ContainerFacts> ReadContainerAsync(List<string> facts, CancellationToken cancellationToken)
    {
        try
        {
            var response = await _container.GetPropertiesAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
            var properties = response.Value;
            var skew = SkewOf(response.GetRawResponse());
            facts.Add("container: exists");
            facts.Add($"version-level immutability support: {(properties.HasImmutableStorageWithVersioning ? "on" : "off")}");
            facts.Add($"container immutability policy: {(properties.HasImmutabilityPolicy == true ? "yes" : "no")}");
            facts.Add($"container legal hold: {(properties.HasLegalHold == true ? "yes" : "no")}");
            if (skew is { } value)
            {
                facts.Add(string.Create(CultureInfo.InvariantCulture, $"clock skew: {value.TotalSeconds:+0.0;-0.0;0.0} s"));
            }

            return new ContainerFacts(true, null, properties.HasImmutableStorageWithVersioning, skew);
        }
        catch (RequestFailedException ex) when (ex.Status is 401 or 403)
        {
            var skew = SkewOf(ex.GetRawResponse());
            facts.Add("container properties: not readable with these credentials");
            if (skew is { } value)
            {
                facts.Add(string.Create(CultureInfo.InvariantCulture, $"clock skew: {value.TotalSeconds:+0.0;-0.0;0.0} s"));
                if (value.Duration() > _skewLimit)
                {
                    return new ContainerFacts(true, new StorageException(StorageErrorKind.Authentication, AzureBlobCodes.ClockSkew,
                        "The local clock differs from the storage service's clock by more than 15 minutes; requests are refused."), null, skew);
                }
            }

            return new ContainerFacts(true, null, null, skew);
        }
        catch (RequestFailedException ex) when (AzureBlobErrors.Classify(ex.Status, ex.ErrorCode).Code == AzureBlobCodes.ContainerNotFound)
        {
            return new ContainerFacts(true, AzureBlobErrors.Map(ex, cancellationToken), null, SkewOf(ex.GetRawResponse()));
        }
        catch (RequestFailedException ex) when (ex.Status != 0)
        {
            return new ContainerFacts(true, AzureBlobErrors.Map(ex, cancellationToken), null, null);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            return new ContainerFacts(false, AzureBlobErrors.Map(ex, cancellationToken), null, null);
        }
    }

    private async Task ReadSoftDeleteAsync(List<string> facts, CancellationToken cancellationToken)
    {
        try
        {
            var properties = (await _service.GetPropertiesAsync(cancellationToken).ConfigureAwait(false)).Value;
            var policy = properties.DeleteRetentionPolicy;
            facts.Add(policy?.Enabled == true
                ? string.Create(CultureInfo.InvariantCulture, $"blob soft delete: {policy.Days} days")
                : "blob soft delete: off");
        }
        catch (RequestFailedException)
        {
            facts.Add("blob soft delete: unknown (account properties not readable with these credentials)");
        }
    }

    private TimeSpan? SkewOf(Response? response)
        => response?.Headers.Date is { } serverTime ? _time.GetUtcNow() - serverTime : null;

    private sealed record ContainerFacts(bool Reachable, StorageException? Failure, bool? ImmutableStorageWithVersioning, TimeSpan? Skew);

    private sealed class Stager(BlockBlobClient blob) : IBlockStager
    {
        public async Task StageAsync(string blockId, ReadOnlyMemory<byte> block, CancellationToken cancellationToken)
        {
            if (!MemoryMarshal.TryGetArray(block, out var segment) || segment.Array is null)
            {
                throw new InvalidOperationException("Blocks must be backed by an array.");
            }

            using var stream = new MemoryStream(segment.Array, segment.Offset, segment.Count, writable: false);
            await blob.StageBlockAsync(blockId, stream, new BlockBlobStageBlockOptions(), cancellationToken).ConfigureAwait(false);
        }
    }

    private sealed class MappedReadStream(Stream inner) : Stream
    {
        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            try
            {
                return inner.Read(buffer, offset, count);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                throw AzureBlobErrors.Map(ex, CancellationToken.None);
            }
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            try
            {
                return await inner.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                throw AzureBlobErrors.Map(ex, cancellationToken);
            }
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override async ValueTask DisposeAsync()
        {
            await inner.DisposeAsync().ConfigureAwait(false);
            await base.DisposeAsync().ConfigureAwait(false);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                inner.Dispose();
            }

            base.Dispose(disposing);
        }
    }
}
