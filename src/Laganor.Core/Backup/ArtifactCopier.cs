using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Laganor.Core.Catalog;
using Laganor.Core.Crypto;
using Laganor.Core.Internal;
using Laganor.Core.Restore;
using Laganor.Core.Storage;
using Microsoft.Extensions.Logging;

namespace Laganor.Core.Backup;

public static class CopyFailures
{
    public const string SameTarget = "core.copy-same-target";
    public const string AlreadyThere = "core.copy-already-there";
    public const string InProgress = "core.copy-in-progress";
    public const string KeyUnusable = "core.copy-key-unusable";
}

public sealed class ArtifactCopyException : Exception
{
    public ArtifactCopyException()
    {
    }

    public ArtifactCopyException(string message)
        : base(message)
    {
    }

    public ArtifactCopyException(string message, Exception innerException)
        : base(message, innerException)
    {
    }

    public ArtifactCopyException(string code, string message, Exception? innerException = null)
        : base(message, innerException)
    {
        Code = code;
    }

    public string Code { get; } = RestoreFailures.DownloadFailed;
}

public enum ArtifactCopyPhase
{
    Fetching,
    Uploading,
}

public sealed record ArtifactCopyProgress(ArtifactCopyPhase Phase, long Bytes, long Total);

public sealed record ArtifactCopyRequest
{
    public required string ArtifactId { get; init; }

    public required string ToTargetId { get; init; }

    public string? FromTargetId { get; init; }
}

public sealed record ArtifactCopyResult(string ArtifactId, string FromTargetId, string ToTargetId, long CiphertextSize)
{
    public string? CiphertextSha256 { get; init; }

    public DateTimeOffset? RetainUntilUtc { get; init; }
}

public interface IArtifactCopier
{
    Task<ArtifactCopyResult> CopyAsync(
        ArtifactCopyRequest request,
        IProgress<ArtifactCopyProgress>? progress = null,
        CancellationToken cancellationToken = default);
}

public sealed class ArtifactCopier : IArtifactCopier
{
    public const string FilePrefix = "copy-";

    private readonly IBackupCatalog _catalog;
    private readonly IStorageTargetStore _targets;
    private readonly IStorageProviderRegistry _providers;
    private readonly IArtifactFetcher _fetcher;
    private readonly IBackupEncryptor _encryptor;
    private readonly UploadThrottles _throttles;
    private readonly AppPaths _paths;
    private readonly TimeProvider _time;
    private readonly ILogger<ArtifactCopier> _logger;

    public ArtifactCopier(
        IBackupCatalog catalog,
        IStorageTargetStore targets,
        IStorageProviderRegistry providers,
        IArtifactFetcher fetcher,
        IBackupEncryptor encryptor,
        UploadThrottles throttles,
        AppPaths paths,
        TimeProvider time,
        ILogger<ArtifactCopier> logger)
    {
        _catalog = catalog;
        _targets = targets;
        _providers = providers;
        _fetcher = fetcher;
        _encryptor = encryptor;
        _throttles = throttles;
        _paths = paths;
        _time = time;
        _logger = logger;
    }

    internal Func<double> Jitter { get; set; } = Random.Shared.NextDouble;

    public async Task<ArtifactCopyResult> CopyAsync(
        ArtifactCopyRequest request,
        IProgress<ArtifactCopyProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var artifact = await _catalog.GetArtifactAsync(request.ArtifactId, cancellationToken).ConfigureAwait(false)
            ?? throw new ArtifactCopyException(RestoreFailures.ArtifactNotFound, $"Backup artifact '{request.ArtifactId}' is not in the catalog.");
        if (artifact.Parts is not [var part])
        {
            throw new ArtifactCopyException(
                RestoreFailures.ArtifactNotSupported,
                $"Backup artifact '{artifact.ArtifactId}' has {artifact.Parts.Count} parts; only single-part artifacts can be copied.");
        }

        var copies = await _catalog.GetCopiesAsync(artifact.ArtifactId, cancellationToken).ConfigureAwait(false);
        var source = SourceOf(copies, request);
        var existing = copies.FirstOrDefault(c => string.Equals(c.TargetId, request.ToTargetId, StringComparison.Ordinal));
        if (existing is { State: CopyState.Committed })
        {
            throw new ArtifactCopyException(
                CopyFailures.AlreadyThere,
                $"Storage target '{request.ToTargetId}' already holds backup artifact '{artifact.ArtifactId}'.");
        }

        if (existing is { State: CopyState.Uploading })
        {
            throw new ArtifactCopyException(
                CopyFailures.InProgress,
                $"Backup artifact '{artifact.ArtifactId}' is already being written to storage target '{request.ToTargetId}'.");
        }

        var target = await _targets.GetAsync(request.ToTargetId, cancellationToken).ConfigureAwait(false)
            ?? throw new ArtifactCopyException(StorageErrorCodes.TargetNotFound, $"Storage target '{request.ToTargetId}' does not exist.");
        if (!target.Enabled)
        {
            throw new ArtifactCopyException(StorageErrorCodes.TargetDisabled, $"Storage target '{target.Id}' is switched off.");
        }

        var keyId = KeyOf(artifact);
        Directory.CreateDirectory(_paths.TemporaryDirectory);
        var path = Path.Combine(_paths.TemporaryDirectory, FilePrefix + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16)));
        try
        {
            var fetched = await FetchAsync(artifact, source.TargetId, path, progress, cancellationToken).ConfigureAwait(false);
            var upload = new ArtifactUpload
            {
                Artifact = artifact,
                StagingPath = path,
                PartName = part.Name,
                Folder = StorageKey.ParentOf(source.ManifestKey),
                Encryptor = keyId is null ? null : _encryptor,
                KeyId = keyId,
                ChunkSize = artifact.ChunkSize ?? BackupCipher.DefaultChunkSize,
                EngineMetadata = MetadataOf(artifact),
            };
            var total = upload.ExpectedCiphertextSize;
            progress?.Report(new ArtifactCopyProgress(ArtifactCopyPhase.Uploading, 0, total));
            var sent = new InlineProgress<long>(bytes => progress?.Report(new ArtifactCopyProgress(ArtifactCopyPhase.Uploading, bytes, total)));
            var storage = _providers.Create(target);
            BackupCopyResult result;
            await using (storage.ConfigureAwait(false))
            {
                result = await new CopyPublisher(_catalog, _time, Jitter, _logger)
                    .PublishAsync(upload, target, storage, _throttles.For(target), sent, cancellationToken)
                    .ConfigureAwait(false);
            }

            if (result.Status != BackupCopyStatus.Committed)
            {
                throw new ArtifactCopyException(
                    result.ErrorCode ?? StorageErrorCodes.Unspecified,
                    $"Copying backup artifact '{artifact.ArtifactId}' to storage target '{target.Id}' failed: {result.ErrorDetail}");
            }

            var stored = (await _catalog.GetCopiesAsync(artifact.ArtifactId, CancellationToken.None).ConfigureAwait(false))
                .FirstOrDefault(c => string.Equals(c.TargetId, target.Id, StringComparison.Ordinal));
            return new ArtifactCopyResult(artifact.ArtifactId, fetched, target.Id, result.CiphertextSize)
            {
                CiphertextSha256 = result.CiphertextSha256,
                RetainUntilUtc = stored?.RetainUntilUtc,
            };
        }
        finally
        {
            FileCleanup.TryDelete(path);
            FileCleanup.TryDelete(path + RestoreService.PartialSuffix);
        }
    }

    private static CatalogCopy SourceOf(IReadOnlyList<CatalogCopy> copies, ArtifactCopyRequest request)
    {
        if (string.Equals(request.FromTargetId, request.ToTargetId, StringComparison.Ordinal))
        {
            throw new ArtifactCopyException(CopyFailures.SameTarget, "A backup cannot be copied to the storage target it is read from.");
        }

        var committed = copies
            .Where(c => c.State == CopyState.Committed && !string.Equals(c.TargetId, request.ToTargetId, StringComparison.Ordinal))
            .OrderByDescending(c => string.Equals(c.TargetId, request.FromTargetId, StringComparison.Ordinal))
            .ThenByDescending(c => c.CommittedUtc)
            .ThenBy(c => c.TargetId, StringComparer.Ordinal)
            .ToList();
        if (committed.Count == 0 && copies.Any(c => c.State == CopyState.Committed))
        {
            throw new ArtifactCopyException(
                CopyFailures.AlreadyThere,
                $"Storage target '{request.ToTargetId}' already holds backup artifact '{request.ArtifactId}'.");
        }

        return committed.Count > 0
            ? committed[0]
            : throw new ArtifactCopyException(
                RestoreFailures.NoCopyAvailable,
                $"Backup artifact '{request.ArtifactId}' has no committed copy on any other storage target.");
    }

    private static KeyId? KeyOf(CatalogArtifact artifact)
    {
        if (!artifact.Encrypted)
        {
            return null;
        }

        return KeyId.TryParse(artifact.KeyId, out var id)
            ? id
            : throw new ArtifactCopyException(
                CopyFailures.KeyUnusable,
                $"Backup artifact '{artifact.ArtifactId}' does not name a usable encryption key.");
    }

    private async Task<string> FetchAsync(
        CatalogArtifact artifact,
        string fromTargetId,
        string path,
        IProgress<ArtifactCopyProgress>? progress,
        CancellationToken cancellationToken)
    {
        var received = new InlineProgress<RestoreProgress>(p =>
        {
            if (p.Phase == RestorePhase.Downloading)
            {
                progress?.Report(new ArtifactCopyProgress(ArtifactCopyPhase.Fetching, p.Completed, p.Total));
            }
        });
        try
        {
            return (await _fetcher.FetchArtifactAsync(artifact, fromTargetId, path, received, cancellationToken).ConfigureAwait(false)).TargetId;
        }
        catch (RestoreException ex)
        {
            throw new ArtifactCopyException(ex.Failure, ex.Message, ex);
        }
    }

    private static JsonObject MetadataOf(CatalogArtifact artifact)
    {
        try
        {
            return JsonNode.Parse(artifact.EngineMetadata) as JsonObject ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }
}
