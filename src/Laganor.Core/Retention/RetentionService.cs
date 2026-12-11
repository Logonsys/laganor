using Laganor.Core.Auditing;
using Laganor.Core.Backup;
using Laganor.Core.Catalog;
using Laganor.Core.Configuration;
using Laganor.Core.Engines;
using Laganor.Core.Scheduling;
using Laganor.Core.Storage;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Laganor.Core.Retention;

public sealed record RetentionReport(int Deleted, int ImmutableRefused, int Protected, int Failed)
{
    public static RetentionReport Empty { get; } = new(0, 0, 0, 0);
}

public sealed partial class RetentionService : IRetentionService
{
    private readonly IOptionsMonitor<LaganorOptions> _options;
    private readonly IBackupCatalog _catalog;
    private readonly IStorageTargetStore _targets;
    private readonly IStorageProviderRegistry _providers;
    private readonly IAuditRecorder _audit;
    private readonly IDatabaseEngineRegistry _engines;
    private readonly AppPaths _paths;
    private readonly TimeProvider _time;
    private readonly ILogger<RetentionService> _logger;

    public RetentionService(
        IOptionsMonitor<LaganorOptions> options,
        IBackupCatalog catalog,
        IStorageTargetStore targets,
        IStorageProviderRegistry providers,
        IAuditRecorder audit,
        IDatabaseEngineRegistry engines,
        AppPaths paths,
        TimeProvider time,
        ILogger<RetentionService> logger)
    {
        _options = options;
        _catalog = catalog;
        _targets = targets;
        _providers = providers;
        _audit = audit;
        _engines = engines;
        _paths = paths;
        _time = time;
        _logger = logger;
    }

    public async Task<RetentionReport> ApplyAsync(ServerProfile server, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(server);

        var options = _options.CurrentValue;
        CleanupLocal(options.StagingFor(server, _paths), options.Retention);
        return await CleanupTargetsAsync(server, options.Retention, null, cancellationToken).ConfigureAwait(false);
    }

    public async Task<RetentionReport> ApplyToTargetAsync(ServerProfile server, string targetId, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(server);
        ArgumentException.ThrowIfNullOrWhiteSpace(targetId);
        return await CleanupTargetsAsync(server, _options.CurrentValue.Retention, targetId, cancellationToken).ConfigureAwait(false);
    }

    private void CleanupLocal(string directory, RetentionOptions retention)
    {
        try
        {
            if (!Directory.Exists(directory))
            {
                return;
            }

            var now = _time.GetUtcNow();
            foreach (var file in Directory.EnumerateFiles(directory))
            {
                if (!BackupFileName.IsBackupFile(Path.GetFileName(file), _engines.ArtifactExtensions))
                {
                    continue;
                }

                if (RetentionPlanner.IsLocalFileExpired(File.GetLastWriteTimeUtc(file), retention, now))
                {
                    File.Delete(file);
                    LogLocalFileDeleted(file);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            LogLocalCleanupFailed(ex, directory);
        }
    }

    private async Task<RetentionReport> CleanupTargetsAsync(
        ServerProfile server,
        RetentionOptions defaults,
        string? onlyTargetId,
        CancellationToken cancellationToken)
    {
        var committed = await _catalog.ListAsync(
                new CatalogQuery { SourceId = server.Id, States = [CopyState.Committed] },
                cancellationToken)
            .ConfigureAwait(false);
        if (committed.Count == 0)
        {
            return RetentionReport.Empty;
        }

        var newest = RetentionPlanner.NewestArtifactPerUnit(committed);
        var remaining = committed
            .GroupBy(e => e.Artifact.ArtifactId, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);
        var targets = await _targets.ListAsync(cancellationToken).ConfigureAwait(false);
        var report = RetentionReport.Empty;
        var now = _time.GetUtcNow();
        var zone = ScheduleHelper.ResolveTimeZone(_options.CurrentValue.Schedule.TimeZone);

        foreach (var target in targets
                     .Where(t => t.Enabled && (onlyTargetId is null || string.Equals(t.Id, onlyTargetId, StringComparison.Ordinal)))
                     .OrderBy(t => t.Id, StringComparer.Ordinal))
        {
            var policy = target.Retention ?? StorageRetentionPolicy.From(defaults);
            var policyOf = RetentionPolicies.For(server, target.Id, policy);
            var expired = RetentionPlanner.SelectExpiredCopies(
                committed.Where(e => string.Equals(e.Copy.TargetId, target.Id, StringComparison.Ordinal)),
                policyOf,
                now,
                zone);
            if (expired.Count == 0)
            {
                continue;
            }

            IBackupStorage storage;
            try
            {
                storage = _providers.Create(target);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                LogTargetUnavailable(ex, target.Id, server.DisplayName);
                report = report with { Failed = report.Failed + expired.Count };
                continue;
            }

            await using (storage.ConfigureAwait(false))
            {
                var blocked = new HashSet<string>(StringComparer.Ordinal);
                foreach (var entry in expired)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var artifactId = entry.Artifact.ArtifactId;
                    if (blocked.Contains(artifactId))
                    {
                        LogDependentKept(artifactId, target.Id);
                        Block(blocked, entry);
                        report = report with { Protected = report.Protected + 1 };
                        continue;
                    }

                    if (newest.TryGetValue(ArtifactNames.UnitKey(entry.Artifact), out var newestId)
                        && string.Equals(newestId, artifactId, StringComparison.Ordinal)
                        && remaining.GetValueOrDefault(artifactId) <= 1)
                    {
                        LogLastCopyProtected(artifactId, target.Id);
                        Block(blocked, entry);
                        report = report with { Protected = report.Protected + 1 };
                        continue;
                    }

                    var outcome = await DeleteCopyAsync(storage, entry, cancellationToken).ConfigureAwait(false);
                    switch (outcome)
                    {
                        case DeleteOutcome.Deleted:
                            remaining[artifactId] = remaining.GetValueOrDefault(artifactId) - 1;
                            report = report with { Deleted = report.Deleted + 1 };
                            break;
                        case DeleteOutcome.ImmutableRefused:
                            Block(blocked, entry);
                            report = report with { ImmutableRefused = report.ImmutableRefused + 1 };
                            break;
                        default:
                            Block(blocked, entry);
                            report = report with { Failed = report.Failed + 1 };
                            break;
                    }
                }
            }
        }

        if (report.Deleted > 0)
        {
            LogStoredBackupsDeleted(server.DisplayName, report.Deleted);
        }

        return report;
    }

    private async Task<DeleteOutcome> DeleteCopyAsync(IBackupStorage storage, CatalogEntry entry, CancellationToken cancellationToken)
    {
        var copy = entry.Copy;
        var copyId = $"{copy.ArtifactId}@{copy.TargetId}";
        try
        {
            await storage.DeleteAsync(copy.ManifestKey, cancellationToken).ConfigureAwait(false);
            foreach (var key in DataKeysOf(copy))
            {
                await storage.DeleteAsync(key, cancellationToken).ConfigureAwait(false);
            }

            await _catalog.UpsertCopyAsync(
                    copy with { State = CopyState.Deleted, StateChangedUtc = _time.GetUtcNow(), ErrorCode = null },
                    cancellationToken)
                .ConfigureAwait(false);
            await RecordAsync(AuditActions.RetentionCopyDeleted, copyId, entry, null, cancellationToken).ConfigureAwait(false);
            return DeleteOutcome.Deleted;
        }
        catch (StorageException ex) when (ex.Kind == StorageErrorKind.ImmutableRefused)
        {
            LogImmutable(copyId, ex.RetainUntilUtc);
            await _catalog.UpsertCopyAsync(
                    copy with { ErrorCode = ex.Code, RetainUntilUtc = ex.RetainUntilUtc ?? copy.RetainUntilUtc },
                    cancellationToken)
                .ConfigureAwait(false);
            await RecordAsync(AuditActions.RetentionImmutableRefused, copyId, entry, ex.RetainUntilUtc, cancellationToken)
                .ConfigureAwait(false);
            return DeleteOutcome.ImmutableRefused;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            LogDeleteFailed(ex, copyId);
            return DeleteOutcome.Failed;
        }
    }

    private static void Block(HashSet<string> blocked, CatalogEntry entry)
    {
        if (entry.Artifact.ParentArtifactId is { } parent)
        {
            blocked.Add(parent);
        }
    }

    private static List<string> DataKeysOf(CatalogCopy copy)
    {
        var keys = copy.Parts.Select(p => p.Key).ToList();
        if (copy.DataObjectKey is { } key && !keys.Contains(key, StringComparer.Ordinal))
        {
            keys.Add(key);
        }

        return keys;
    }

    private async Task RecordAsync(
        string action,
        string copyId,
        CatalogEntry entry,
        DateTimeOffset? retainUntil,
        CancellationToken cancellationToken)
    {
        try
        {
            var detail = new Dictionary<string, string?>(StringComparer.Ordinal)
            {
                ["targetId"] = entry.Copy.TargetId,
                ["artifactId"] = entry.Artifact.ArtifactId,
                ["sourceId"] = entry.Artifact.SourceId,
                ["unit"] = entry.Artifact.Unit,
            };
            if (retainUntil is { } until)
            {
                detail["retainUntilUtc"] = until.ToString("O", System.Globalization.CultureInfo.InvariantCulture);
            }

            await _audit.RecordAsync(
                    new AuditEvent(action) { TargetType = AuditTargetTypes.BackupCopy, TargetId = copyId, Detail = detail },
                    cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            LogAuditFailed(ex, copyId);
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Retention deleted local file {File}.")]
    private partial void LogLocalFileDeleted(string file);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Local retention failed in {Directory}.")]
    private partial void LogLocalCleanupFailed(Exception exception, string directory);

    [LoggerMessage(Level = LogLevel.Information, Message = "Retention deleted {Count} stored copies of {Server}.")]
    private partial void LogStoredBackupsDeleted(string server, int count);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Retention skipped storage target {Target} of {Server}: it is not usable.")]
    private partial void LogTargetUnavailable(Exception exception, string target, string server);

    [LoggerMessage(Level = LogLevel.Information, Message = "Retention kept copy of {Artifact} on {Target}: it is the last committed copy of the newest backup.")]
    private partial void LogLastCopyProtected(string artifact, string target);

    [LoggerMessage(Level = LogLevel.Information, Message = "Retention kept {Artifact} on {Target}: a backup that depends on it is still kept.")]
    private partial void LogDependentKept(string artifact, string target);

    [LoggerMessage(Level = LogLevel.Information, Message = "Retention could not delete {Copy}: the storage keeps it immutable until {RetainUntil}.")]
    private partial void LogImmutable(string copy, DateTimeOffset? retainUntil);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Retention could not delete {Copy}; it is retried on the next run.")]
    private partial void LogDeleteFailed(Exception exception, string copy);

    [LoggerMessage(Level = LogLevel.Error, Message = "Recording the audit entry for {Copy} failed.")]
    private partial void LogAuditFailed(Exception exception, string copy);

    private enum DeleteOutcome
    {
        Deleted,
        ImmutableRefused,
        Failed,
    }
}
