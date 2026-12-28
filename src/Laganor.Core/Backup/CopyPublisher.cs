using System.Text.Json.Nodes;
using Laganor.Core.Catalog;
using Laganor.Core.Crypto;
using Laganor.Core.Storage;
using Microsoft.Extensions.Logging;

namespace Laganor.Core.Backup;

internal sealed record ArtifactUpload
{
    public required CatalogArtifact Artifact { get; init; }

    public required string StagingPath { get; init; }

    public required string PartName { get; init; }

    public required string Folder { get; init; }

    public IBackupEncryptor? Encryptor { get; init; }

    public KeyId? KeyId { get; init; }

    public int ChunkSize { get; init; } = BackupCipher.DefaultChunkSize;

    public JsonObject EngineMetadata { get; init; } = [];

    public string? PendingFile { get; init; }

    public bool Encrypted => Encryptor is not null && KeyId is not null;

    public long ExpectedCiphertextSize
        => Encrypted ? BackupCipher.EncryptedLength(Artifact.PlaintextSize, ChunkSize) : Artifact.PlaintextSize;
}

internal sealed partial class CopyPublisher
{
    private readonly IBackupCatalog _catalog;
    private readonly TimeProvider _time;
    private readonly Func<double> _jitter;
    private readonly ILogger _logger;

    public CopyPublisher(IBackupCatalog catalog, TimeProvider time, Func<double> jitter, ILogger logger)
    {
        _catalog = catalog;
        _time = time;
        _jitter = jitter;
        _logger = logger;
    }

    public async Task<BackupCopyResult> PublishAsync(
        ArtifactUpload upload,
        StorageTarget target,
        IBackupStorage storage,
        IUploadThrottle? throttle,
        IProgress<long>? progress,
        CancellationToken cancellationToken,
        StoredData? alreadyStored = null)
    {
        var dataKey = ArtifactKeys.DataKey(upload.Folder, upload.PartName, upload.Encrypted);
        var manifestKey = ArtifactKeys.ManifestKey(upload.Folder, upload.Encrypted);
        var created = _time.GetUtcNow();
        var copy = new CatalogCopy
        {
            ArtifactId = upload.Artifact.ArtifactId,
            TargetId = target.Id,
            State = CopyState.Uploading,
            ManifestKey = manifestKey,
            DataObjectKey = dataKey,
            CreatedUtc = created,
            StateChangedUtc = created,
        };
        await _catalog.UpsertCopyAsync(copy, cancellationToken).ConfigureAwait(false);

        var attempts = 0;
        StoredData? data = null;
        var retainUntil = storage.Capabilities.ObjectLockPeriod is { } lockPeriod ? created + lockPeriod : (DateTimeOffset?)null;
        try
        {
            if (alreadyStored is null && storage.Capabilities.MaxObjectSizeBytes is { } limit && upload.ExpectedCiphertextSize > limit)
            {
                throw new StorageException(
                    StorageErrorKind.Permanent,
                    StorageErrorCodes.ObjectTooLarge,
                    $"The backup needs {upload.ExpectedCiphertextSize} bytes, more than target '{target.Id}' accepts in one object ({limit}).");
            }

            data = alreadyStored ?? await StorageRetry.ExecuteAsync(
                    (attempt, token) =>
                    {
                        attempts = attempt;
                        return PutDataAsync(upload, storage, dataKey, retainUntil, throttle, progress, token);
                    },
                    target.Retry,
                    _time,
                    _jitter,
                    retry => LogRetry(retry.Error, target.Id, dataKey, retry.Attempt, retry.Delay),
                    cancellationToken)
                .ConfigureAwait(false);

            var committed = _time.GetUtcNow();
            var manifest = BuildManifest(upload, target.Id, dataKey, data, committed);
            var manifestBytes = await ManifestCodec.EncodeAsync(manifest, upload.Encryptor, upload.KeyId, upload.ChunkSize, cancellationToken).ConfigureAwait(false);
            await StorageRetry.ExecuteAsync(
                    async (_, token) =>
                    {
                        using var content = new MemoryStream(manifestBytes, writable: false);
                        var stored = await storage.PutAsync(
                                manifestKey,
                                content,
                                new StoragePutOptions { ExpectedLength = manifestBytes.Length, RetainUntilUtc = retainUntil },
                                token)
                            .ConfigureAwait(false);
                        VerifyStored(stored, manifestBytes.Length, null);
                        return stored;
                    },
                    target.Retry,
                    _time,
                    _jitter,
                    retry => LogRetry(retry.Error, target.Id, manifestKey, retry.Attempt, retry.Delay),
                    cancellationToken)
                .ConfigureAwait(false);

            copy = manifest.ToCopy(target.Id, manifestKey, CopyState.Committed, committed) with { RetainUntilUtc = data.RetainUntilUtc ?? retainUntil };
        }
        catch (Exception ex)
        {
            var cancelled = ex is OperationCanceledException && cancellationToken.IsCancellationRequested;
            var failure = cancelled ? null : StorageException.Classify(ex);
            var code = cancelled ? BackupErrorCodes.Cancelled : ErrorCodeOf(ex, failure!);
            if (data is not null && (alreadyStored is null || upload.Artifact.BackupKind != ArtifactNames.LogBackup))
            {
                await TryDeleteAsync(storage, dataKey).ConfigureAwait(false);
            }

            try
            {
                await _catalog.UpsertCopyAsync(
                        copy with { State = CopyState.Failed, ErrorCode = code, StateChangedUtc = _time.GetUtcNow() },
                        CancellationToken.None)
                    .ConfigureAwait(false);
            }
            catch (Exception catalogFailure) when (catalogFailure is not OperationCanceledException)
            {
                LogCatalogFailed(catalogFailure, target.Id, upload.Artifact.ArtifactId);
            }

            if (cancelled)
            {
                throw;
            }

            LogCopyFailed(ex, target.Id, upload.Artifact.Unit, code);
            return new BackupCopyResult(target.Id, BackupCopyStatus.Failed)
            {
                DataObjectKey = dataKey,
                ManifestKey = manifestKey,
                Attempts = attempts,
                ErrorCode = code,
                ErrorDetail = ex.Message,
            };
        }

        try
        {
            await _catalog.UpsertCopyAsync(copy, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception catalogFailure) when (catalogFailure is not OperationCanceledException)
        {
            LogCatalogFailed(catalogFailure, target.Id, upload.Artifact.ArtifactId);
        }

        return new BackupCopyResult(target.Id, BackupCopyStatus.Committed)
        {
            DataObjectKey = dataKey,
            ManifestKey = manifestKey,
            CiphertextSize = data!.Size,
            CiphertextSha256 = data.Sha256,
            Attempts = attempts,
        };
    }

    private static string ErrorCodeOf(Exception exception, StorageException failure) => exception switch
    {
        BackupEncryptionException encryption => encryption.Code,
        _ => failure.Code,
    };

    private static async Task<StoredData> PutDataAsync(
        ArtifactUpload upload,
        IBackupStorage storage,
        string dataKey,
        DateTimeOffset? retainUntil,
        IUploadThrottle? throttle,
        IProgress<long>? progress,
        CancellationToken cancellationToken)
    {
        progress?.Report(0);
        var file = new FileStream(upload.StagingPath, new FileStreamOptions
        {
            Mode = FileMode.Open,
            Access = FileAccess.Read,
            Share = FileShare.Read,
            Options = FileOptions.Asynchronous | FileOptions.SequentialScan,
            BufferSize = 0,
        });
        await using (file.ConfigureAwait(false))
        {
            var plain = new TransferReadStream(file, computeSha256: false, leaveOpen: true);
            await using (plain.ConfigureAwait(false))
            {
                var payload = upload.Encrypted
                    ? upload.Encryptor!.OpenEncryptingStream(plain, upload.KeyId!.Value, upload.ChunkSize, leaveOpen: true)
                    : plain;
                await using (payload.ConfigureAwait(false))
                {
                    var transfer = new TransferReadStream(payload, computeSha256: true, throttle, progress, leaveOpen: true);
                    await using (transfer.ConfigureAwait(false))
                    {
                        var stored = await storage.PutAsync(
                                dataKey,
                                transfer,
                                new StoragePutOptions { ExpectedLength = upload.ExpectedCiphertextSize, RetainUntilUtc = retainUntil },
                                cancellationToken)
                            .ConfigureAwait(false);
                        if (plain.BytesRead != upload.Artifact.PlaintextSize)
                        {
                            throw new StorageException(
                                StorageErrorKind.Permanent,
                                StorageErrorCodes.IntegrityMismatch,
                                "The staging file changed while it was being uploaded.");
                        }

                        var sha256 = transfer.Sha256Hex();
                        VerifyStored(stored, transfer.BytesRead, sha256);
                        return new StoredData(transfer.BytesRead, sha256) { RetainUntilUtc = stored.RetainUntilUtc };
                    }
                }
            }
        }
    }

    private static void VerifyStored(StoredObject stored, long expectedSize, string? expectedSha256)
    {
        if (stored.SizeBytes != expectedSize)
        {
            throw new StorageException(
                StorageErrorKind.Transient,
                StorageErrorCodes.IntegrityMismatch,
                $"The stored object has {stored.SizeBytes} bytes; {expectedSize} were sent.");
        }

        if (expectedSha256 is not null
            && stored.Checksum is { } checksum
            && string.Equals(checksum.Algorithm, ContentHash.Sha256, StringComparison.OrdinalIgnoreCase)
            && !string.Equals(checksum.Value, expectedSha256, StringComparison.OrdinalIgnoreCase))
        {
            throw new StorageException(
                StorageErrorKind.Transient,
                StorageErrorCodes.IntegrityMismatch,
                "The checksum the storage reported does not match the data that was sent.");
        }
    }

    private static BackupManifest BuildManifest(
        ArtifactUpload upload,
        string targetId,
        string dataKey,
        StoredData data,
        DateTimeOffset createdUtc)
    {
        var artifact = upload.Artifact;
        return new BackupManifest
        {
            ArtifactId = artifact.ArtifactId,
            ProductVersion = artifact.ProductVersion,
            EngineId = artifact.EngineId,
            SourceId = artifact.SourceId,
            Unit = artifact.Unit,
            UnitKind = artifact.UnitKind,
            BackupKind = artifact.BackupKind,
            MethodId = artifact.MethodId,
            StartedUtc = artifact.StartedUtc,
            FinishedUtc = artifact.FinishedUtc,
            TargetId = targetId,
            CreatedUtc = createdUtc,
            PlaintextSize = artifact.PlaintextSize,
            PlaintextSha256 = artifact.PlaintextSha256,
            CiphertextSize = data.Size,
            CiphertextSha256 = data.Sha256,
            DataObjectKey = dataKey,
            Encryption = upload.Encrypted
                ? new ManifestEncryption { KeyId = upload.KeyId!.Value.ToString(), ChunkSize = upload.ChunkSize }
                : null,
            Parts =
            [
                new ManifestPart
                {
                    Name = upload.PartName,
                    Key = dataKey,
                    PlaintextSize = artifact.PlaintextSize,
                    PlaintextSha256 = artifact.PlaintextSha256!,
                    CiphertextSize = data.Size,
                    CiphertextSha256 = data.Sha256,
                    DecodedSize = artifact.Parts.FirstOrDefault(p => p.Name == upload.PartName)?.DecodedSize,
                },
            ],
            EngineMetadata = (JsonObject)upload.EngineMetadata.DeepClone(),
            ParentArtifactId = artifact.ParentArtifactId,
            CopyOnly = artifact.CopyOnly,
            JobId = artifact.JobId,
        };
    }

    private async Task TryDeleteAsync(IBackupStorage storage, string key)
    {
        try
        {
            await storage.DeleteAsync(key, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            LogCleanupFailed(ex, key);
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Storage target {Target} failed on {Key} (attempt {Attempt}); retrying in {Delay}.")]
    private partial void LogRetry(Exception exception, string target, string key, int attempt, TimeSpan delay);

    [LoggerMessage(Level = LogLevel.Error, Message = "Copy of {Unit} to storage target {Target} failed ({Code}).")]
    private partial void LogCopyFailed(Exception exception, string target, string unit, string code);

    [LoggerMessage(Level = LogLevel.Error, Message = "Recording the copy of artifact {Artifact} on storage target {Target} in the catalog failed.")]
    private partial void LogCatalogFailed(Exception exception, string target, string artifact);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Removing the uncommitted object {Key} failed; the consistency sweep will find it.")]
    private partial void LogCleanupFailed(Exception exception, string key);

    internal sealed record StoredData(long Size, string Sha256)
    {
        public DateTimeOffset? RetainUntilUtc { get; init; }
    }
}
