using System.Collections.Concurrent;
using Laganor.Core;
using Laganor.Core.Catalog;
using Laganor.Core.Configuration;
using Laganor.Core.Engines;
using Laganor.Core.Jobs;
using Laganor.Core.Storage;
using Laganor.Persistence;
using Laganor.Persistence.History;
using Laganor.Persistence.Targets;
using Microsoft.Extensions.Options;

namespace Laganor.Server.Scheduling;

public sealed record SourceUnits(IReadOnlyList<DatabaseInfo> Units, bool Live, DateTimeOffset ReadUtc);

public sealed partial class SourceUnitCache
{
    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(5);
    public static readonly TimeSpan LiveTimeout = TimeSpan.FromSeconds(20);

    private readonly IDatabaseEngineRegistry _engines;
    private readonly IBackupCatalog _catalog;
    private readonly TimeProvider _time;
    private readonly ILogger<SourceUnitCache> _logger;
    private readonly ConcurrentDictionary<string, (string Signature, SourceUnits Units)> _cache = new(StringComparer.Ordinal);

    public SourceUnitCache(IDatabaseEngineRegistry engines, IBackupCatalog catalog, TimeProvider time, ILogger<SourceUnitCache> logger)
    {
        _engines = engines;
        _catalog = catalog;
        _time = time;
        _logger = logger;
    }

    public async Task<SourceUnits> GetAsync(ServerProfile profile, bool refresh, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(profile);
        var now = _time.GetUtcNow();
        var signature = Signature(profile);
        if (!refresh && _cache.TryGetValue(profile.Id, out var cached) && cached.Signature == signature && now - cached.Units.ReadUtc < Lifetime)
        {
            return cached.Units;
        }

        SourceUnits result;
        try
        {
            var engine = _engines.Resolve(profile);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(LiveTimeout);
            var selected = await engine.Catalog.ListSelectedDatabasesAsync(profile, timeout.Token).ConfigureAwait(false);
            result = new SourceUnits([.. selected.Where(u => u.Unit == BackupUnit.Database)], true, now);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            LogUnitsUnavailable(ex, profile.Id);
            result = await FromCatalogAsync(profile, now, cancellationToken).ConfigureAwait(false);
        }

        _cache[profile.Id] = (signature, result);
        return result;
    }

    public void Forget(string sourceId) => _cache.TryRemove(sourceId, out _);

    public SourceUnits? Peek(ServerProfile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);
        return _cache.TryGetValue(profile.Id, out var cached) && cached.Signature == Signature(profile) ? cached.Units : null;
    }

    private async Task<SourceUnits> FromCatalogAsync(ServerProfile profile, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var entries = await _catalog.ListAsync(new CatalogQuery { SourceId = profile.Id, UnitKind = ArtifactNames.DatabaseUnit }, cancellationToken).ConfigureAwait(false);
        var units = entries
            .GroupBy(e => e.Artifact.Unit, StringComparer.OrdinalIgnoreCase)
            .Select(g =>
            {
                var latestFull = g.Where(e => e.Artifact.BackupKind == ArtifactNames.FullBackup).OrderByDescending(e => e.Artifact.StartedUtc).FirstOrDefault()
                                 ?? g.OrderByDescending(e => e.Artifact.StartedUtc).First();
                return new DatabaseInfo(latestFull.Artifact.Unit, latestFull.Artifact.PlaintextSize, IsOnline: true, IsSystem: false);
            })
            .OrderBy(u => u.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
        return new SourceUnits(units, false, now);
    }

    private static string Signature(ServerProfile profile)
        => string.Join(
            "|",
            profile.Engine,
            profile.Connection.Host,
            profile.Connection.Port?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "",
            profile.Databases.Mode,
            string.Join(",", profile.Databases.Include),
            string.Join(",", profile.Databases.Exclude),
            profile.Databases.IncludeSystemDatabases);

    [LoggerMessage(Level = LogLevel.Information, Message = "The databases of {ServerId} could not be listed; using the units known from the catalog.")]
    private partial void LogUnitsUnavailable(Exception exception, string serverId);
}

public static class StorageLocks
{
    public static StorageLockFacts? Of(StorageTarget target, IStorageProviderRegistry providers)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(providers);
        if (!providers.TryResolve(target.Kind, out var provider))
        {
            return null;
        }

        var protection = provider.Description.Protection;
        if (protection.Kind == StorageLockKind.None)
        {
            return null;
        }

        var mode = protection.ModeSetting is { } setting ? target.GetString(setting) ?? protection.OffMode : protection.OffMode;
        var days = protection.DaysSetting is { } daysSetting && target.GetInt64(daysSetting) is { } value ? (int)value : 0;
        return new StorageLockFacts(protection.Kind, mode, string.Equals(mode, protection.OffMode, StringComparison.Ordinal) ? 0 : days);
    }

    public static bool Supported(StorageTarget target, IStorageProviderRegistry providers)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(providers);
        return providers.TryResolve(target.Kind, out var provider) && provider.Description.Protection.Kind != StorageLockKind.None;
    }
}

public static class StagingVolumes
{
    public static string Of(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        string full;
        try
        {
            full = Path.GetFullPath(path);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return path;
        }

        string? best = null;
        try
        {
            foreach (var drive in DriveInfo.GetDrives())
            {
                var root = drive.Name;
                if (full.StartsWith(root, StringComparison.OrdinalIgnoreCase) && (best is null || root.Length > best.Length))
                {
                    best = root;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            best = null;
        }

        return best ?? Path.GetPathRoot(full) ?? full;
    }
}

public sealed class JobPlanService
{
    private readonly SourceUnitCache _units;
    private readonly IRunHistoryStore _history;
    private readonly IBackupCatalog _catalog;
    private readonly IStorageTargetRepository _targets;
    private readonly IStorageProviderRegistry _providers;
    private readonly IOptionsMonitor<LaganorOptions> _options;
    private readonly AppPaths _paths;
    private readonly TimeProvider _time;

    public JobPlanService(
        SourceUnitCache units,
        IRunHistoryStore history,
        IBackupCatalog catalog,
        IStorageTargetRepository targets,
        IStorageProviderRegistry providers,
        IOptionsMonitor<LaganorOptions> options,
        AppPaths paths,
        TimeProvider time)
    {
        _units = units;
        _history = history;
        _catalog = catalog;
        _targets = targets;
        _providers = providers;
        _options = options;
        _paths = paths;
        _time = time;
    }

    public SourceUnitCache Units => _units;

    public async Task<PlanInput> InputAsync(ServerProfile profile, IReadOnlyList<BackupJob> jobs, bool refreshUnits, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentNullException.ThrowIfNull(jobs);
        var options = _options.CurrentValue;
        var now = _time.GetUtcNow();
        var units = await _units.GetAsync(profile, refreshUnits, cancellationToken).ConfigureAwait(false);
        var samples = await SamplesAsync(profile.Id, now, cancellationToken).ConfigureAwait(false);
        var committed = await _catalog.ListAsync(new CatalogQuery { SourceId = profile.Id, States = [CopyState.Committed] }, cancellationToken).ConfigureAwait(false);
        var defaults = StorageRetentionPolicy.From(options.Retention);
        var targets = (await _targets.ListStoredAsync(cancellationToken).ConfigureAwait(false))
            .Select(t => t.Target)
            .OrderBy(t => t.Id, StringComparer.Ordinal)
            .Select(t => new PlanTarget(t.Id, t.DisplayName, t.Kind, t.Enabled, t.Retention ?? defaults, t.Retention is null, StorageLocks.Of(t, _providers)))
            .ToList();
        var volume = StagingVolumes.Of(options.StagingFor(profile, _paths));
        var sharing = new List<OtherSourcePlan>();
        foreach (var other in options.Servers.Where(s => s.Enabled && !string.Equals(s.Id, profile.Id, StringComparison.Ordinal)))
        {
            if (!string.Equals(StagingVolumes.Of(options.StagingFor(other, _paths)), volume, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var otherSamples = await SamplesAsync(other.Id, now, cancellationToken).ConfigureAwait(false);
            sharing.Add(new OtherSourcePlan(other.Id, other.DisplayName, [.. other.Jobs.Where(j => j.Kind == BackupKind.Full)], otherSamples));
        }

        return new PlanInput
        {
            Source = profile,
            Jobs = jobs,
            Units = [.. units.Units.Select(u => new PlanUnit(u.Name, u.SizeBytes, u.Ineligible))],
            UnitsLive = units.Live,
            Runs = samples,
            Committed = committed,
            Targets = targets,
            SourceTargetIds = profile.StorageTargets,
            SharingStaging = sharing,
            Zone = JobScheduler.ZoneOf(options),
            NowUtc = now,
            ScheduleEnabled = options.Schedule.Enabled,
        };
    }

    private async Task<IReadOnlyList<JobRunSample>> SamplesAsync(string sourceId, DateTimeOffset now, CancellationToken cancellationToken)
    {
        try
        {
            var samples = await _history.SamplesAsync(sourceId, now - JobPlanner.Week - TimeSpan.FromDays(1), JobPlanner.DurationSampleSize, cancellationToken).ConfigureAwait(false);
            return
            [
                .. samples
                    .Where(s => s.JobId is not null)
                    .Select(s => new JobRunSample(
                        s.JobId!,
                        s.StartedUtc,
                        s.FinishedUtc,
                        s.Outcome is RunOutcome.Succeeded or RunOutcome.CompletedWithErrors,
                        s.UploadedBytes)),
            ];
        }
        catch (PersistenceException)
        {
            return [];
        }
    }
}
