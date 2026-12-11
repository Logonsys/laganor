using System.Text.Json;
using System.Text.Json.Nodes;
using Laganor.Core.Catalog;
using Laganor.Core.Configuration;
using Laganor.Core.Crypto;
using Laganor.Core.Engines;
using Laganor.Core.Internal;
using Laganor.Core.Storage;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Laganor.Core.Restore;

public sealed partial class RestoreService : IRestoreService, IArtifactFetcher
{
    public const string RestoreSubdirectory = "restore";
    public const string PartialSuffix = ".laganor-partial";
    private const int PercentTotal = 100;

    private readonly IOptionsMonitor<LaganorOptions> _options;
    private readonly IBackupCatalog _catalog;
    private readonly IStorageTargetStore _targets;
    private readonly IStorageProviderRegistry _providers;
    private readonly IBackupEncryptor _encryptor;
    private readonly IDatabaseEngineRegistry _engines;
    private readonly AppPaths _paths;
    private readonly TimeProvider _time;
    private readonly ILogger<RestoreService> _logger;

    public RestoreService(
        IOptionsMonitor<LaganorOptions> options,
        IBackupCatalog catalog,
        IStorageTargetStore targets,
        IStorageProviderRegistry providers,
        IBackupEncryptor encryptor,
        IDatabaseEngineRegistry engines,
        AppPaths paths,
        TimeProvider time,
        ILogger<RestoreService> logger)
    {
        _options = options;
        _catalog = catalog;
        _targets = targets;
        _providers = providers;
        _encryptor = encryptor;
        _engines = engines;
        _paths = paths;
        _time = time;
        _logger = logger;
    }

    internal Func<double> Jitter { get; set; } = Random.Shared.NextDouble;

    public async Task<RestoreResult> RestoreAsync(
        RestoreRequest request,
        IProgress<RestoreProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var newDatabaseName = Validate(request);
        var artifact = await _catalog.GetArtifactAsync(request.ArtifactId, cancellationToken).ConfigureAwait(false)
            ?? throw new RestoreException(RestoreFailures.ArtifactNotFound, $"Backup artifact '{request.ArtifactId}' is not in the catalog.");
        if (artifact.Parts is not [var part])
        {
            throw new RestoreException(
                RestoreFailures.ArtifactNotSupported,
                $"Backup artifact '{artifact.ArtifactId}' has {artifact.Parts.Count} parts; only single-part artifacts can be restored.");
        }

        var fileName = SafeLocalFileName(request.KeepCompressed ? part.Name : Backup.ContentCompression.DecodedName(part.Name));
        var server = request.RestoreTarget ?? request.SourceServer;
        var engine = request.Verify || request.RestoreTarget is not null ? ResolveEngine(server) : null;
        var artifactSupported = engine is null || string.Equals(engine.Id, artifact.EngineId, StringComparison.Ordinal);
        if (!artifactSupported && request.RestoreTarget is not null)
        {
            throw new RestoreException(
                RestoreFailures.ArtifactNotSupported,
                $"'{part.Name}' was produced by database engine '{artifact.EngineId}', so it cannot be restored on '{engine!.Id}'.");
        }

        var options = _options.CurrentValue;
        var workDirectory = Path.Combine(options.StagingFor(server, _paths), RestoreSubdirectory);
        Directory.CreateDirectory(workDirectory);
        var backupPath = string.IsNullOrWhiteSpace(request.OutputPath) ? Path.Combine(workDirectory, fileName) : request.OutputPath;
        CreateParentDirectory(backupPath);

        var (usedTarget, attempts) = await FetchAsync(artifact, part, request.PreferredTargetId, backupPath, progress, cancellationToken)
            .ConfigureAwait(false);
        if (!request.KeepCompressed)
        {
            await DecodeAsync(backupPath, part.Name, cancellationToken).ConfigureAwait(false);
        }

        var verification = VerificationOutcome.NotRequested;
        string? verifyError = null;
        string? restored = null;
        if (engine is not null)
        {
            var staged = new StagedArtifact(
                server,
                options.StagingMapFor(server, _paths, engine.Capabilities.RequiresSharedStaging),
                backupPath)
            {
                Metadata = EngineMetadataOf(artifact),
                UnitKind = artifact.UnitKind,
            };

            if (!engine.Capabilities.SupportsNativeVerify || !artifactSupported)
            {
                verification = VerificationOutcome.Unsupported;
            }
            else
            {
                progress?.Report(new RestoreProgress(RestorePhase.Verifying));
                try
                {
                    await engine.Backup.VerifyAsync(staged, cancellationToken).ConfigureAwait(false);
                    verification = VerificationOutcome.Passed;
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    verification = VerificationOutcome.Failed;
                    verifyError = ex.Message;
                    LogVerifyFailed(ex, backupPath);
                }
            }

            if (request.RestoreTarget is not null && newDatabaseName is not null)
            {
                if (verification == VerificationOutcome.Failed)
                {
                    throw new RestoreException(
                        RestoreFailures.VerificationFailed,
                        $"Backup verification failed; the backup was not restored. {verifyError}");
                }

                await RestoreDatabaseAsync(engine, staged, newDatabaseName, progress, cancellationToken).ConfigureAwait(false);
                restored = newDatabaseName;
            }
        }

        progress?.Report(new RestoreProgress(RestorePhase.Done));
        return new RestoreResult(backupPath, verification, verifyError, restored)
        {
            UsedTargetId = usedTarget,
            Attempts = attempts,
        };
    }

    public async Task<ArtifactFetchResult> FetchArtifactAsync(
        CatalogArtifact artifact,
        string? preferredTargetId,
        string path,
        IProgress<RestoreProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(artifact);
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        if (artifact.Parts is not [var part])
        {
            throw new RestoreException(
                RestoreFailures.ArtifactNotSupported,
                $"Backup artifact '{artifact.ArtifactId}' has {artifact.Parts.Count} parts; only single-part artifacts can be restored.");
        }

        _ = SafeLocalFileName(part.Name);
        CreateParentDirectory(path);
        var (target, attempts) = await FetchAsync(artifact, part, preferredTargetId, path, progress, cancellationToken).ConfigureAwait(false);
        return new ArtifactFetchResult(path, target, attempts);
    }

    public async Task<Chains.ServerReadSource?> ResolveServerReadAsync(CatalogArtifact artifact, string targetId, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(artifact);
        ArgumentException.ThrowIfNullOrWhiteSpace(targetId);
        if (artifact.Encrypted || artifact.Parts is not [var part] || Backup.ContentCompression.IsCompressed(part.Name))
        {
            return null;
        }

        var copy = (await _catalog.GetCopiesAsync(artifact.ArtifactId, cancellationToken).ConfigureAwait(false))
            .FirstOrDefault(c => c.State == CopyState.Committed && string.Equals(c.TargetId, targetId, StringComparison.Ordinal) && c.DataObjectKey is not null);
        if (copy is null || await _targets.GetAsync(targetId, cancellationToken).ConfigureAwait(false) is not { Enabled: true } target)
        {
            return null;
        }

        return _providers.DescribeForServerWrite(target) is { } location ? new Chains.ServerReadSource(location, copy.DataObjectKey!, targetId) : null;
    }

    private static async Task DecodeAsync(string path, string partName, CancellationToken cancellationToken)
    {
        try
        {
            await Backup.ContentCompression.DecodeInPlaceAsync(path, partName, cancellationToken).ConfigureAwait(false);
        }
        catch (InvalidDataException ex)
        {
            FileCleanup.TryDelete(path);
            throw new RestoreException(RestoreFailures.HashMismatch, ex.Message, ex);
        }
    }

    private async Task<(string TargetId, IReadOnlyList<RestoreCopyAttempt> Attempts)> FetchAsync(
        CatalogArtifact artifact,
        ArtifactPart part,
        string? preferredTargetId,
        string backupPath,
        IProgress<RestoreProgress>? progress,
        CancellationToken cancellationToken)
    {
        var copies = (await _catalog.GetCopiesAsync(artifact.ArtifactId, cancellationToken).ConfigureAwait(false))
            .Where(c => c.State == CopyState.Committed)
            .OrderByDescending(c => string.Equals(c.TargetId, preferredTargetId, StringComparison.Ordinal))
            .ThenByDescending(c => c.CommittedUtc)
            .ThenBy(c => c.TargetId, StringComparer.Ordinal)
            .ToList();
        if (copies.Count == 0)
        {
            throw new RestoreException(
                RestoreFailures.NoCopyAvailable,
                $"Backup artifact '{artifact.ArtifactId}' has no committed copy on any storage target.");
        }

        var attempts = new List<RestoreCopyAttempt>();
        foreach (var copy in copies)
        {
            try
            {
                await FetchCopyAsync(artifact, part, copy, backupPath, progress, cancellationToken).ConfigureAwait(false);
                attempts.Add(new RestoreCopyAttempt(copy.TargetId, Succeeded: true));
                LogCopyUsed(artifact.ArtifactId, copy.TargetId, attempts.Count);
                return (copy.TargetId, attempts);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                FileCleanup.TryDelete(backupPath + PartialSuffix);
                throw;
            }
            catch (Exception ex)
            {
                FileCleanup.TryDelete(backupPath + PartialSuffix);
                var code = FailureCodeOf(ex);
                attempts.Add(new RestoreCopyAttempt(copy.TargetId, Succeeded: false, code, ex.Message));
                LogCopyRejected(ex, artifact.ArtifactId, copy.TargetId, code);
                if (ex is StorageException { Kind: StorageErrorKind.NotFound })
                {
                    await MarkMissingAsync(copy).ConfigureAwait(false);
                }
            }
        }

        throw new RestoreException(
            attempts[^1].FailureCode ?? RestoreFailures.DownloadFailed,
            $"No copy of backup artifact '{artifact.ArtifactId}' could be restored: {string.Join("; ", attempts.Select(a => $"{a.TargetId} ({a.FailureCode})"))}.")
        {
            Attempts = attempts,
        };
    }

    private async Task FetchCopyAsync(
        CatalogArtifact artifact,
        ArtifactPart part,
        CatalogCopy copy,
        string backupPath,
        IProgress<RestoreProgress>? progress,
        CancellationToken cancellationToken)
    {
        var target = await _targets.GetAsync(copy.TargetId, cancellationToken).ConfigureAwait(false)
            ?? throw new StorageException(
                StorageErrorKind.Permanent,
                StorageErrorCodes.TargetNotFound,
                $"Storage target '{copy.TargetId}' does not exist any more.");
        var storage = _providers.Create(target);
        await using (storage.ConfigureAwait(false))
        {
            var manifestBytes = await StorageRetry.ExecuteAsync(
                    (_, token) => ManifestCodec.ReadAsync(storage, copy.ManifestKey, token),
                    target.Retry,
                    _time,
                    Jitter,
                    null,
                    cancellationToken)
                .ConfigureAwait(false);
            var manifest = await ManifestCodec.DecodeAsync(manifestBytes, _encryptor, allowUnencrypted: !artifact.Encrypted, cancellationToken)
                .ConfigureAwait(false);
            var manifestPart = manifest.Parts.FirstOrDefault(p => string.Equals(p.Name, part.Name, StringComparison.Ordinal));
            if (!string.Equals(manifest.ArtifactId, artifact.ArtifactId, StringComparison.Ordinal)
                || manifestPart is null
                || !string.Equals(manifestPart.PlaintextSha256, part.PlaintextSha256, StringComparison.OrdinalIgnoreCase)
                || manifestPart.PlaintextSize != part.PlaintextSize)
            {
                throw new ManifestException(
                    ManifestErrors.Mismatch,
                    $"The manifest on storage target '{copy.TargetId}' does not describe backup artifact '{artifact.ArtifactId}'.");
            }

            var encrypted = manifest.Encryption is not null;
            progress?.Report(new RestoreProgress(RestorePhase.Downloading, 0, manifestPart.CiphertextSize) { TargetId = copy.TargetId });
            if (encrypted)
            {
                progress?.Report(new RestoreProgress(RestorePhase.Decrypting) { TargetId = copy.TargetId });
            }

            var received = new InlineProgress<long>(bytes =>
                progress?.Report(new RestoreProgress(RestorePhase.Downloading, bytes, manifestPart.CiphertextSize) { TargetId = copy.TargetId }));
            var partialPath = backupPath + PartialSuffix;
            await StorageRetry.ExecuteAsync(
                    async (_, token) =>
                    {
                        await DownloadAsync(storage, manifestPart, encrypted, partialPath, received, token).ConfigureAwait(false);
                        return true;
                    },
                    target.Retry,
                    _time,
                    Jitter,
                    null,
                    cancellationToken)
                .ConfigureAwait(false);
            File.Move(partialPath, backupPath, overwrite: true);
        }
    }

    private async Task DownloadAsync(
        IBackupStorage storage,
        ManifestPart part,
        bool encrypted,
        string partialPath,
        IProgress<long> received,
        CancellationToken cancellationToken)
    {
        var source = await storage.OpenReadAsync(part.Key, 0, cancellationToken).ConfigureAwait(false);
        var ciphertext = new TransferReadStream(source, computeSha256: true, progress: received);
        await using (ciphertext.ConfigureAwait(false))
        {
            var file = new FileStream(partialPath, new FileStreamOptions
            {
                Mode = FileMode.Create,
                Access = FileAccess.Write,
                Share = FileShare.None,
                Options = FileOptions.Asynchronous,
                BufferSize = 0,
            });
            var plaintext = new HashingWriteStream(file);
            await using (plaintext.ConfigureAwait(false))
            {
                if (encrypted)
                {
                    await _encryptor.DecryptAsync(ciphertext, plaintext, cancellationToken).ConfigureAwait(false);
                }
                else
                {
                    await ciphertext.CopyToAsync(plaintext, cancellationToken).ConfigureAwait(false);
                }

                await plaintext.FlushAsync(cancellationToken).ConfigureAwait(false);
                var extra = new byte[1];
                if (await ciphertext.ReadAsync(extra, cancellationToken).ConfigureAwait(false) != 0
                    || ciphertext.BytesRead != part.CiphertextSize
                    || !string.Equals(ciphertext.Sha256Hex(), part.CiphertextSha256, StringComparison.OrdinalIgnoreCase))
                {
                    throw new RestoreException(
                        RestoreFailures.HashMismatch,
                        $"The stored object '{part.Key}' does not match the size and SHA-256 its manifest records.");
                }

                if (plaintext.BytesWritten != part.PlaintextSize
                    || !string.Equals(plaintext.Sha256Hex(), part.PlaintextSha256, StringComparison.OrdinalIgnoreCase))
                {
                    throw new RestoreException(
                        RestoreFailures.HashMismatch,
                        $"The restored backup '{part.Name}' does not match the size and SHA-256 its manifest records.");
                }
            }
        }
    }

    private async Task MarkMissingAsync(CatalogCopy copy)
    {
        try
        {
            await _catalog.UpsertCopyAsync(
                    copy with { State = CopyState.Missing, StateChangedUtc = _time.GetUtcNow(), ErrorCode = StorageErrorCodes.NotFound },
                    CancellationToken.None)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            LogCatalogFailed(ex, copy.ArtifactId, copy.TargetId);
        }
    }

    private static string FailureCodeOf(Exception exception) => exception switch
    {
        RestoreException restore => restore.Failure,
        ManifestException manifest => manifest.Code,
        BackupEncryptionException encryption => DecryptionFailureOf(encryption),
        StorageException { Kind: StorageErrorKind.NotFound } storage => storage.Code,
        StorageException { Code: StorageErrorCodes.TargetNotFound } storage => storage.Code,
        _ => RestoreFailures.DownloadFailed,
    };

    private IDatabaseEngine ResolveEngine(ServerProfile server)
    {
        try
        {
            return _engines.Resolve(server);
        }
        catch (UnknownEngineException ex)
        {
            throw new RestoreException(RestoreFailures.UnknownEngine, ex.Message, ex);
        }
    }

    private static string? Validate(RestoreRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.SourceServer);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.ArtifactId);

        var name = string.IsNullOrWhiteSpace(request.NewDatabaseName) ? null : request.NewDatabaseName.Trim();
        if (request.RestoreTarget is not null && name is null)
        {
            throw new ArgumentException("A new database name is required when a restore target is set.", nameof(request));
        }

        if (request.RestoreTarget is null && name is not null)
        {
            throw new ArgumentException("A restore target is required when a new database name is set.", nameof(request));
        }

        return name;
    }

    private static string SafeLocalFileName(string storedName)
    {
        var fileName = Path.GetFileName(storedName.Replace('\\', '/'));
        if (string.IsNullOrWhiteSpace(fileName) || fileName is "." or ".." || fileName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
        {
            throw new RestoreException(RestoreFailures.ArtifactNotSupported, $"Stored backup name '{storedName}' is not a usable file name.");
        }

        return fileName;
    }

    private static string DecryptionFailureOf(BackupEncryptionException encryption) => encryption.Code switch
    {
        BackupEncryptionErrors.WrongKey => RestoreFailures.DecryptionWrongKey,
        BackupEncryptionErrors.UnknownKey => RestoreFailures.DecryptionUnknownKey,
        BackupEncryptionErrors.Corrupted => RestoreFailures.BackupCorrupted,
        BackupEncryptionErrors.Truncated => RestoreFailures.BackupTruncated,
        BackupEncryptionErrors.UnsupportedFormat => RestoreFailures.BackupFormatUnsupported,
        _ => RestoreFailures.DecryptionFailed,
    };

    private static async Task RestoreDatabaseAsync(
        IDatabaseEngine engine,
        StagedArtifact artifact,
        string newDatabaseName,
        IProgress<RestoreProgress>? progress,
        CancellationToken cancellationToken)
    {
        progress?.Report(new RestoreProgress(RestorePhase.Restoring, 0, PercentTotal));
        var percent = new InlineProgress<int>(p =>
            progress?.Report(new RestoreProgress(RestorePhase.Restoring, p, PercentTotal)));
        try
        {
            await engine.Backup.RestoreAsNewDatabaseAsync(artifact, newDatabaseName, percent, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not RestoreException)
        {
            throw new RestoreException(
                RestoreFailures.RestoreFailed,
                $"Restoring as database '{newDatabaseName}' failed.",
                ex);
        }
    }

    internal static IReadOnlyDictionary<string, string> EngineMetadataOf(CatalogArtifact artifact)
    {
        var metadata = new Dictionary<string, string>(StringComparer.Ordinal);
        try
        {
            if (JsonNode.Parse(artifact.EngineMetadata) is JsonObject values)
            {
                foreach (var (name, value) in values)
                {
                    if (value is JsonValue scalar && scalar.TryGetValue<string>(out var text))
                    {
                        metadata[name] = text;
                    }
                }
            }
        }
        catch (JsonException)
        {
            metadata.Clear();
        }

        return metadata;
    }

    private static void CreateParentDirectory(string path)
    {
        var parent = Path.GetDirectoryName(Path.GetFullPath(path));
        if (!string.IsNullOrEmpty(parent))
        {
            Directory.CreateDirectory(parent);
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Verification of {Path} failed.")]
    private partial void LogVerifyFailed(Exception exception, string path);

    [LoggerMessage(Level = LogLevel.Information, Message = "Restoring artifact {Artifact} from storage target {Target} (attempt {Attempt}).")]
    private partial void LogCopyUsed(string artifact, string target, int attempt);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The copy of artifact {Artifact} on storage target {Target} could not be used ({Code}); trying the next copy.")]
    private partial void LogCopyRejected(Exception exception, string artifact, string target, string code);

    [LoggerMessage(Level = LogLevel.Error, Message = "Recording the state of the copy of {Artifact} on {Target} failed.")]
    private partial void LogCatalogFailed(Exception exception, string artifact, string target);
}
