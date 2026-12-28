using System.Globalization;
using Laganor.Core.Auditing;
using Laganor.Core.Backup;
using Laganor.Core.Configuration;
using Laganor.Core.Crypto;
using Laganor.Core.Storage;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Laganor.Core.Catalog;

public interface ICatalogMaintenance
{
    Task<CatalogRebuildReport> RebuildAsync(string targetId, string? actorName = null, CancellationToken cancellationToken = default);

    Task<CatalogSweepReport> SweepAsync(string targetId, CatalogSweepOptions? options = null, CancellationToken cancellationToken = default);
}

public sealed record CatalogProblem(string Key, string Code);

public sealed record CatalogRebuildReport(
    string TargetId,
    int ObjectsListed,
    int ManifestsRead,
    int ArtifactsRecorded,
    int CopiesCommitted,
    int CopiesMissingData,
    IReadOnlyList<CatalogProblem> Problems);

public sealed record CatalogSweepOptions
{
    public static readonly TimeSpan DefaultGracePeriod = TimeSpan.FromHours(24);

    public TimeSpan GracePeriod { get; init; } = DefaultGracePeriod;

    public bool DeleteOrphans { get; init; }

    public string? ActorName { get; init; }
}

public sealed record CatalogSweepReport(
    string TargetId,
    IReadOnlyList<CatalogCopy> MissingCopies,
    IReadOnlyList<StoredObject> OrphanObjects,
    int OrphansDeleted);

public sealed partial class CatalogMaintenance : ICatalogMaintenance
{
    private readonly IBackupCatalog _catalog;
    private readonly IStorageTargetStore _targets;
    private readonly IStorageProviderRegistry _providers;
    private readonly IBackupEncryptor _encryptor;
    private readonly IAuditRecorder _audit;
    private readonly IOptionsMonitor<LaganorOptions> _options;
    private readonly AppPaths _paths;
    private readonly TimeProvider _time;
    private readonly ILogger<CatalogMaintenance> _logger;

    public CatalogMaintenance(
        IBackupCatalog catalog,
        IStorageTargetStore targets,
        IStorageProviderRegistry providers,
        IBackupEncryptor encryptor,
        IAuditRecorder audit,
        IOptionsMonitor<LaganorOptions> options,
        AppPaths paths,
        TimeProvider time,
        ILogger<CatalogMaintenance> logger)
    {
        _catalog = catalog;
        _targets = targets;
        _providers = providers;
        _encryptor = encryptor;
        _audit = audit;
        _options = options;
        _paths = paths;
        _time = time;
        _logger = logger;
    }

    public async Task<CatalogRebuildReport> RebuildAsync(
        string targetId,
        string? actorName = null,
        CancellationToken cancellationToken = default)
    {
        var target = await RequireTargetAsync(targetId, cancellationToken).ConfigureAwait(false);
        var allowUnencrypted = !_options.CurrentValue.Encryption.Enabled;
        var storage = _providers.Create(target);
        await using (storage.ConfigureAwait(false))
        {
            var listed = await ListAllAsync(storage, cancellationToken).ConfigureAwait(false);
            var keys = listed.Select(o => o.Key).ToHashSet(StringComparer.Ordinal);
            var problems = new List<CatalogProblem>();
            var manifests = 0;
            var artifacts = new HashSet<string>(StringComparer.Ordinal);
            var committed = 0;
            var missingData = 0;

            foreach (var manifestKey in listed.Select(o => o.Key).Where(k => ArtifactKeys.IsManifestKey(k, out _)).Order(StringComparer.Ordinal))
            {
                cancellationToken.ThrowIfCancellationRequested();
                BackupManifest manifest;
                try
                {
                    var bytes = await ManifestCodec.ReadAsync(storage, manifestKey, cancellationToken).ConfigureAwait(false);
                    manifest = await ManifestCodec.DecodeAsync(bytes, _encryptor, allowUnencrypted, cancellationToken).ConfigureAwait(false);
                    manifests++;
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
                {
                    var code = CodeOf(ex);
                    problems.Add(new CatalogProblem(manifestKey, code));
                    LogManifestRejected(ex, manifestKey, target.Id, code);
                    continue;
                }

                var present = manifest.Parts.All(p => keys.Contains(p.Key));
                var state = present ? CopyState.Committed : CopyState.Missing;
                await _catalog.UpsertArtifactAsync(manifest.ToArtifact(), cancellationToken).ConfigureAwait(false);
                var changed = present ? manifest.CreatedUtc : _time.GetUtcNow();
                await _catalog.UpsertCopyAsync(manifest.ToCopy(target.Id, manifestKey, state, changed), cancellationToken)
                    .ConfigureAwait(false);
                artifacts.Add(manifest.ArtifactId);
                if (present)
                {
                    committed++;
                }
                else
                {
                    missingData++;
                    problems.Add(new CatalogProblem(manifest.DataObjectKey ?? manifestKey, StorageErrorCodes.NotFound));
                }
            }

            var report = new CatalogRebuildReport(target.Id, listed.Count, manifests, artifacts.Count, committed, missingData, problems);
            LogRebuilt(target.Id, manifests, committed, problems.Count);
            await RecordAsync(
                    AuditActions.CatalogRebuilt,
                    target.Id,
                    actorName,
                    new Dictionary<string, string?>(StringComparer.Ordinal)
                    {
                        ["objectsListed"] = Invariant(listed.Count),
                        ["manifestsRead"] = Invariant(manifests),
                        ["artifactsRecorded"] = Invariant(artifacts.Count),
                        ["copiesCommitted"] = Invariant(committed),
                        ["problems"] = Invariant(problems.Count),
                    })
                .ConfigureAwait(false);
            return report;
        }
    }

    public async Task<CatalogSweepReport> SweepAsync(
        string targetId,
        CatalogSweepOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        options ??= new CatalogSweepOptions();
        var target = await RequireTargetAsync(targetId, cancellationToken).ConfigureAwait(false);
        var storage = _providers.Create(target);
        await using (storage.ConfigureAwait(false))
        {
            var now = _time.GetUtcNow();
            var cutoff = now - options.GracePeriod;
            var listed = await ListAllAsync(storage, cancellationToken).ConfigureAwait(false);
            var keys = listed.Select(o => o.Key).ToHashSet(StringComparer.Ordinal);

            var committed = await _catalog.ListAsync(
                    new CatalogQuery { TargetId = target.Id, States = [CopyState.Committed] },
                    cancellationToken)
                .ConfigureAwait(false);
            var missing = new List<CatalogCopy>();
            foreach (var copy in committed.Select(e => e.Copy))
            {
                var expected = copy.Parts.Select(p => p.Key).Append(copy.ManifestKey);
                if (expected.All(keys.Contains))
                {
                    continue;
                }

                if (!storage.Capabilities.StronglyConsistentListing && copy.CommittedUtc is { } committedUtc && committedUtc > cutoff)
                {
                    continue;
                }

                var marked = copy with { State = CopyState.Missing, StateChangedUtc = now, ErrorCode = StorageErrorCodes.NotFound };
                await _catalog.UpsertCopyAsync(marked, cancellationToken).ConfigureAwait(false);
                missing.Add(marked);
            }

            var foldersWithManifest = listed
                .Where(o => ArtifactKeys.IsManifestKey(o.Key, out _))
                .Select(o => StorageKey.ParentOf(o.Key))
                .ToHashSet(StringComparer.Ordinal);
            var awaited = AwaitedKeys(target.Id);
            var orphans = listed
                .Where(o => !awaited.Contains(o.Key))
                .Where(o => !ArtifactKeys.IsManifestKey(o.Key, out _))
                .Where(o => !foldersWithManifest.Contains(StorageKey.ParentOf(o.Key)))
                .Where(o => o.LastModifiedUtc is { } modified && modified < cutoff)
                .OrderBy(o => o.Key, StringComparer.Ordinal)
                .ToList();

            var deleted = 0;
            if (options.DeleteOrphans)
            {
                foreach (var orphan in orphans)
                {
                    try
                    {
                        if (await storage.DeleteAsync(orphan.Key, cancellationToken).ConfigureAwait(false))
                        {
                            deleted++;
                        }
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        LogOrphanDeleteFailed(ex, orphan.Key, target.Id);
                    }
                }
            }

            LogSwept(target.Id, missing.Count, orphans.Count, deleted);
            await RecordAsync(
                    deleted > 0 ? AuditActions.CatalogOrphanDeleted : AuditActions.CatalogSwept,
                    target.Id,
                    options.ActorName,
                    new Dictionary<string, string?>(StringComparer.Ordinal)
                    {
                        ["missingCopies"] = Invariant(missing.Count),
                        ["orphanObjects"] = Invariant(orphans.Count),
                        ["orphansDeleted"] = Invariant(deleted),
                    })
                .ConfigureAwait(false);
            return new CatalogSweepReport(target.Id, missing, orphans, deleted);
        }
    }

    private HashSet<string> AwaitedKeys(string targetId)
    {
        var options = _options.CurrentValue;
        return options.Servers
            .Select(server => options.StagingFor(server, _paths))
            .Distinct(StringComparer.Ordinal)
            .SelectMany(PendingLogs.Read)
            .Where(log => log.StoredKey is not null && string.Equals(log.TargetId, targetId, StringComparison.Ordinal))
            .Select(log => log.StoredKey!)
            .ToHashSet(StringComparer.Ordinal);
    }

    private async Task<StorageTarget> RequireTargetAsync(string targetId, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(targetId);
        return await _targets.GetAsync(targetId, cancellationToken).ConfigureAwait(false)
            ?? throw new StorageException(
                StorageErrorKind.Permanent,
                StorageErrorCodes.TargetNotFound,
                $"Storage target '{targetId}' does not exist.");
    }

    private static async Task<List<StoredObject>> ListAllAsync(IBackupStorage storage, CancellationToken cancellationToken)
    {
        var objects = new List<StoredObject>();
        await foreach (var item in storage.ListAsync("", cancellationToken).ConfigureAwait(false))
        {
            objects.Add(item);
        }

        return objects;
    }

    private static string CodeOf(Exception exception) => exception switch
    {
        ManifestException manifest => manifest.Code,
        BackupEncryptionException encryption => encryption.Code,
        StorageException storage => storage.Code,
        _ => ManifestErrors.Invalid,
    };

    private static string Invariant(int value) => value.ToString(CultureInfo.InvariantCulture);

    private async Task RecordAsync(string action, string targetId, string? actorName, Dictionary<string, string?> detail)
    {
        try
        {
            await _audit.RecordAsync(
                    new AuditEvent(action)
                    {
                        ActorName = actorName,
                        TargetType = AuditTargetTypes.StorageTarget,
                        TargetId = targetId,
                        Detail = detail,
                    },
                    CancellationToken.None)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            LogAuditFailed(ex, targetId);
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Catalog rebuild skipped manifest {Key} on storage target {Target} ({Code}).")]
    private partial void LogManifestRejected(Exception exception, string key, string target, string code);

    [LoggerMessage(Level = LogLevel.Information, Message = "Catalog rebuilt from storage target {Target}: {Manifests} manifests read, {Committed} committed copies, {Problems} problems.")]
    private partial void LogRebuilt(string target, int manifests, int committed, int problems);

    [LoggerMessage(Level = LogLevel.Information, Message = "Consistency sweep of storage target {Target}: {Missing} copies missing, {Orphans} orphan objects, {Deleted} deleted.")]
    private partial void LogSwept(string target, int missing, int orphans, int deleted);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Deleting the orphan object {Key} on storage target {Target} failed.")]
    private partial void LogOrphanDeleteFailed(Exception exception, string key, string target);

    [LoggerMessage(Level = LogLevel.Error, Message = "Recording the audit entry for storage target {Target} failed.")]
    private partial void LogAuditFailed(Exception exception, string target);
}
