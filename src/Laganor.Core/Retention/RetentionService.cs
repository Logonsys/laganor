using Laganor.Core.Auditing;
using Laganor.Core.Backup;
using Laganor.Core.Catalog;
using Laganor.Core.Chains;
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
    public static IReadOnlyCollection<CopyState> LinkedStates { get; } = [CopyState.Committed, CopyState.Uploading, CopyState.Failed, CopyState.Missing];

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
        await CleanupLocalAsync(options.StagingFor(server, _paths), options.Retention, cancellationToken).ConfigureAwait(false);
        return await CleanupTargetsAsync(server, options.Retention, null, cancellationToken).ConfigureAwait(false);
    }

    public async Task<RetentionReport> ApplyToTargetAsync(ServerProfile server, string targetId, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(server);
        ArgumentException.ThrowIfNullOrWhiteSpace(targetId);
        return await CleanupTargetsAsync(server, _options.CurrentValue.Retention, targetId, cancellationToken).ConfigureAwait(false);
    }

    private async Task CleanupLocalAsync(string directory, RetentionOptions retention, CancellationToken cancellationToken)
    {
        try
        {
            if (!Directory.Exists(directory))
            {
                return;
            }

            var now = _time.GetUtcNow();
            var expired = Directory.EnumerateFiles(directory)
                .Where(f => HeldLogs.IsStagedBackup(Path.GetFileName(f), _engines.ArtifactExtensions)
                            && RetentionPlanner.IsLocalFileExpired(File.GetLastWriteTimeUtc(f), retention, now))
                .ToList();
            if (expired.Count == 0)
            {
                return;
            }

            var held = (await HeldLogs.FindAsync(_catalog, null, directory, _engines.ArtifactExtensions, cancellationToken).ConfigureAwait(false))
                .Where(h => !h.Superseded)
                .Select(h => Path.GetFileName(h.Path))
                .Concat(PendingLogs.Read(directory).SelectMany(l => new[] { l.FileName, l.FileName + ContentCompression.ZstdSuffix }))
                .ToHashSet(StringComparer.Ordinal);
            foreach (var file in expired.Where(f => !held.Contains(Path.GetFileName(f))))
            {
                File.Delete(file);
                LogLocalFileDeleted(file);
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
        var linked = await _catalog.ListAsync(
                new CatalogQuery { SourceId = server.Id, States = LinkedStates },
                cancellationToken)
            .ConfigureAwait(false);
        var committed = linked.Where(e => e.Copy.State == CopyState.Committed).ToList();
        if (committed.Count == 0)
        {
            return RetentionReport.Empty;
        }

        var targets = await _targets.ListAsync(cancellationToken).ConfigureAwait(false);
        var report = RetentionReport.Empty;
        var enabled = targets.Where(t => t.Enabled).ToDictionary(t => t.Id, StringComparer.Ordinal);
        var plan = new RetentionPlan(
            committed,
            enabled.Values.Select(t => new RetentionTarget(t.Id, RetentionPolicies.For(server, t.Id, t.Retention ?? StorageRetentionPolicy.From(defaults)))),
            BackupChains.Of(linked, _engines),
            _time.GetUtcNow(),
            ScheduleHelper.ResolveTimeZone(_options.CurrentValue.Schedule.TimeZone));
        var progress = plan.Begin();

        foreach (var (targetId, expired) in plan.Targets.Where(p => p.Expired.Count > 0 && (onlyTargetId is null || string.Equals(p.TargetId, onlyTargetId, StringComparison.Ordinal))))
        {
            var target = enabled[targetId];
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
                foreach (var entry in expired)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var verdict = progress.Judge(entry);
                    if (verdict != RetentionVerdict.Delete)
                    {
                        if (verdict == RetentionVerdict.KeptAsNewest)
                        {
                            LogLastCopyProtected(entry.Artifact.ArtifactId, target.Id);
                        }
                        else
                        {
                            LogDependentKept(entry.Artifact.ArtifactId, target.Id);
                        }

                        report = report with { Protected = report.Protected + 1 };
                        continue;
                    }

                    var outcome = await DeleteCopyAsync(storage, entry, cancellationToken).ConfigureAwait(false);
                    switch (outcome)
                    {
                        case DeleteOutcome.Deleted:
                            progress.Deleted(entry);
                            report = report with { Deleted = report.Deleted + 1 };
                            break;
                        case DeleteOutcome.ImmutableRefused:
                            progress.Stays(entry);
                            report = report with { ImmutableRefused = report.ImmutableRefused + 1 };
                            break;
                        default:
                            progress.Stays(entry);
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
