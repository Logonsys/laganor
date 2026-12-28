using Laganor.Core;
using Laganor.Core.Catalog;
using Laganor.Core.Chains;
using Laganor.Core.Configuration;
using Laganor.Core.Crypto;
using Laganor.Core.Engines;
using Laganor.Core.Platform;
using Laganor.Core.Restore;
using Laganor.Core.Storage;
using Laganor.Persistence;
using Laganor.Persistence.History;
using Laganor.Persistence.Profiles;
using Laganor.Persistence.Restores;
using Laganor.Persistence.Targets;
using Laganor.Server.Api;
using Laganor.Server.Scheduling;
using Microsoft.Extensions.Options;

namespace Laganor.Server.Restores;

public sealed record RestoreSubject(
    ServerProfile Source,
    IDatabaseEngine Engine,
    string Database,
    IReadOnlyList<ChainEntry> Unit,
    IReadOnlyList<FailedBackupAttempt> Failures);

public sealed record RestoreEvaluation
{
    public required RestoreSubject Subject { get; init; }

    public required RestorePlanning Planning { get; init; }

    public required ServerProfile Target { get; init; }

    public required string TargetDatabase { get; init; }

    public required RestoreMode Mode { get; init; }

    public RestorePointChoice Point { get; init; } = RestorePointChoice.Latest;

    public RestoreFilePlacement Placement { get; init; }

    public bool Check { get; init; }

    public bool LeaveRestoring { get; init; }

    public bool Drill { get; init; }

    public RestoreTargetFacts? Facts { get; init; }

    public IReadOnlyList<(string Field, string Code)> FieldErrors { get; init; } = [];

    public IReadOnlyList<RestoreCheck> Checks { get; init; } = [];

    public RestoreRates Rates { get; init; } = RestoreRates.None;

    public long? DatabaseBytes { get; init; }

    public IReadOnlyDictionary<string, (bool Drill, DateTimeOffset AtUtc)> Proven { get; init; } = new Dictionary<string, (bool, DateTimeOffset)>(StringComparer.Ordinal);

    public IReadOnlyDictionary<string, string> TargetNames { get; init; } = new Dictionary<string, string>(StringComparer.Ordinal);

    public string? DataFolder { get; init; }

    public string? LogFolder { get; init; }

    public bool CanStart => Planning.Plan is not null && FieldErrors.Count == 0 && Checks.All(c => !c.Blocks);

    public IReadOnlyList<string> AcknowledgementsNeeded => [.. Checks.Where(c => c.NeedsAcknowledgement).Select(c => c.Code).Distinct(StringComparer.Ordinal)];
}

public sealed partial class RestoreCoordinator
{
    public static readonly TimeSpan InspectTimeout = TimeSpan.FromSeconds(20);
    public static readonly TimeSpan FailureHistory = TimeSpan.FromDays(40);
    public const int RateRuns = 20;

    private readonly IArtifactFetcher _fetcher;
    private readonly IServerProfileRepository _profiles;
    private readonly IBackupCatalog _catalog;
    private readonly IRunHistoryStore _history;
    private readonly IStorageTargetRepository _targets;
    private readonly IStorageProviderRegistry _providers;
    private readonly IDatabaseEngineRegistry _engines;
    private readonly IKeyring _keyring;
    private readonly IStorageFileSystem _fileSystem;
    private readonly IOptionsMonitor<LaganorOptions> _options;
    private readonly AppPaths _paths;
    private readonly SourceUnitCache _units;
    private readonly IRestoreRunStore _runs;
    private readonly ILogger<RestoreCoordinator> _logger;

    public RestoreCoordinator(
        IServerProfileRepository profiles,
        IBackupCatalog catalog,
        IRunHistoryStore history,
        IStorageTargetRepository targets,
        IStorageProviderRegistry providers,
        IDatabaseEngineRegistry engines,
        IKeyring keyring,
        IStorageFileSystem fileSystem,
        IOptionsMonitor<LaganorOptions> options,
        AppPaths paths,
        SourceUnitCache units,
        IRestoreRunStore runs,
        IArtifactFetcher fetcher,
        ILogger<RestoreCoordinator> logger)
    {
        _fetcher = fetcher;
        _profiles = profiles;
        _catalog = catalog;
        _history = history;
        _targets = targets;
        _providers = providers;
        _engines = engines;
        _keyring = keyring;
        _fileSystem = fileSystem;
        _options = options;
        _paths = paths;
        _units = units;
        _runs = runs;
        _logger = logger;
    }

    public async Task<IReadOnlyDictionary<string, IReadOnlyList<ChainEntry>>> UnitsAsync(ServerProfile source, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(source);
        var entries = await _catalog.ListAsync(new CatalogQuery { SourceId = source.Id }, cancellationToken).ConfigureAwait(false);
        var chain = _engines.TryResolve(source.Engine, out var engine) ? engine.Chain : null;
        return ChainUnits.ForDatabases(entries, chain);
    }

    public async Task<IReadOnlyList<FailedBackupAttempt>> FailuresAsync(string sourceId, string database, IReadOnlyList<ChainEntry> unit, DateTimeOffset now, CancellationToken cancellationToken)
    {
        IReadOnlyList<RunSample> samples;
        try
        {
            samples = await _history.SamplesAsync(sourceId, now - FailureHistory, 0, cancellationToken).ConfigureAwait(false);
        }
        catch (PersistenceException)
        {
            return [];
        }

        var failures = new List<FailedBackupAttempt>();
        foreach (var sample in samples)
        {
            foreach (var entry in sample.Databases.Where(d => string.Equals(d.Database, database, StringComparison.Ordinal) && string.Equals(d.Status, "failed", StringComparison.Ordinal)))
            {
                var kind = ArtifactNames.KindOf(entry.BackupKind);
                var end = sample.FinishedUtc ?? sample.StartedUtc;
                var recorded = unit.Any(e => e.Kind == kind && e.Artifact.StartedUtc >= sample.StartedUtc && e.Artifact.StartedUtc <= end);
                if (!recorded)
                {
                    failures.Add(new FailedBackupAttempt(kind, sample.StartedUtc, sample.FinishedUtc, entry.ChainCode));
                }
            }
        }

        return failures;
    }

    public async Task<IReadOnlyDictionary<string, StorageReadCost>> ReadCostsAsync(CancellationToken cancellationToken)
    {
        var stored = await _targets.ListStoredAsync(cancellationToken).ConfigureAwait(false);
        return stored.ToDictionary(
            t => t.Target.Id,
            t => _providers.TryResolve(t.Target.Kind, out var provider) ? provider.ReadCostOf(t.Target) : StorageReadCost.Network,
            StringComparer.Ordinal);
    }

    public async Task<IReadOnlyDictionary<string, string>> TargetNamesAsync(CancellationToken cancellationToken)
        => (await _targets.ListStoredAsync(cancellationToken).ConfigureAwait(false)).ToDictionary(t => t.Target.Id, t => t.Target.DisplayName, StringComparer.Ordinal);

    public async Task<RestoreEvaluation> EvaluateAsync(ServerProfile source, RestoreRequestDto request, bool administrator, DateTimeOffset now, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(request);
        var errors = new List<(string Field, string Code)>();
        var engine = _engines.Resolve(source);
        var capabilities = engine.Capabilities.Restore;
        var database = request.Database?.Trim() ?? "";
        var units = await UnitsAsync(source, cancellationToken).ConfigureAwait(false);
        var unit = units.GetValueOrDefault(database) ?? [];
        if (database.Length == 0)
        {
            errors.Add(("database", ValidationCodes.Required));
        }
        else if (unit.Count == 0)
        {
            errors.Add(("database", RestoreCodes.NoBackups));
        }

        var failures = unit.Count == 0 ? [] : await FailuresAsync(source.Id, database, unit, now, cancellationToken).ConfigureAwait(false);
        var subject = new RestoreSubject(source, engine, database, unit, failures);
        var point = request.Point is null
            ? RestorePointChoice.Latest
            : new RestorePointChoice(request.Point.Kind, request.Point.Utc?.ToUniversalTime(), request.Point.ArtifactId);
        var planning = RestorePlanner.Plan(new RestorePlanningInput
        {
            Unit = unit,
            Failures = failures,
            Chain = engine.Chain,
            PointInTimeSupported = capabilities?.PointInTime == true,
            Point = point,
            ReadFrom = string.IsNullOrWhiteSpace(request.ReadFrom) ? null : request.ReadFrom,
            ReadCosts = await ReadCostsAsync(cancellationToken).ConfigureAwait(false),
        });
        if (planning.Problem is { } problem && unit.Count > 0)
        {
            var field = problem == RestoreCodes.TargetIncomplete ? "readFrom" : point.Kind == RestorePointKind.Time ? "point.utc" : "point";
            if (point.Kind == RestorePointKind.Time && problem == RestoreCodes.OptionNotDeclared && capabilities?.ReasonFor(RestoreOption.PointInTime) is { } reason)
            {
                problem = reason;
            }

            errors.Add((field, problem));
        }

        var mode = request.Mode ?? RestoreMode.NewDatabase;
        var target = source;
        if (!string.IsNullOrWhiteSpace(request.TargetSourceId) && !string.Equals(request.TargetSourceId, source.Id, StringComparison.Ordinal))
        {
            var stored = await _profiles.GetAsync(request.TargetSourceId, cancellationToken).ConfigureAwait(false);
            if (stored is null)
            {
                errors.Add(("targetSourceId", ValidationCodes.InvalidFormat));
            }
            else if (!string.Equals(stored.Profile.Engine, source.Engine, StringComparison.Ordinal))
            {
                errors.Add(("targetSourceId", RestoreCodes.EngineMismatch));
            }
            else
            {
                target = stored.Profile;
            }
        }

        if (capabilities is null || engine.Restore is null)
        {
            errors.Add(("database", RestoreCodes.EngineCannotRestore));
            return new RestoreEvaluation
            {
                Subject = subject,
                Planning = planning,
                Target = target,
                TargetDatabase = database,
                Mode = mode,
                FieldErrors = errors,
            };
        }

        if (mode == RestoreMode.Replace && !capabilities.Replace)
        {
            errors.Add(("mode", capabilities.ReasonFor(RestoreOption.Replace) ?? RestoreApiCodes.OptionUnsupported));
        }

        if (mode == RestoreMode.Replace && !administrator)
        {
            errors.Add(("mode", RestoreApiCodes.ReplaceNeedsAdministrator));
        }

        var targetDatabase = mode == RestoreMode.Replace ? database : request.NewName?.Trim() ?? "";
        if (mode == RestoreMode.NewDatabase && engine.Restore.ValidateName(targetDatabase) is { } nameProblem)
        {
            errors.Add(("newName", nameProblem));
        }

        var check = request.Check ?? false;
        var leaveRestoring = request.LeaveRestoring ?? false;
        var drill = request.Drill ?? false;
        if (check && !capabilities.ConsistencyCheck)
        {
            errors.Add(("check", capabilities.ReasonFor(RestoreOption.ConsistencyCheck) ?? RestoreApiCodes.OptionUnsupported));
        }

        if (leaveRestoring && !capabilities.LeaveRestoring)
        {
            errors.Add(("leaveRestoring", capabilities.ReasonFor(RestoreOption.LeaveRestoring) ?? RestoreApiCodes.OptionUnsupported));
        }

        if (check && leaveRestoring)
        {
            errors.Add(("check", RestoreApiCodes.CheckWhileRestoring));
        }

        if (drill && (mode != RestoreMode.NewDatabase || leaveRestoring))
        {
            errors.Add(("drill", RestoreApiCodes.DrillNeedsNewDatabase));
        }

        var placement = request.Placement ?? RestoreFilePlacement.ServerDefault;
        if (capabilities.FilePlacements.Count == 0)
        {
            placement = RestoreFilePlacement.ServerDefault;
        }
        else if (!capabilities.FilePlacements.Contains(placement))
        {
            errors.Add(("placement", RestoreApiCodes.OptionUnsupported));
        }

        var dataFolder = placement == RestoreFilePlacement.Chosen ? request.DataFolder?.Trim() : null;
        var logFolder = placement == RestoreFilePlacement.Chosen ? request.LogFolder?.Trim() : null;
        if (placement == RestoreFilePlacement.Chosen && string.IsNullOrWhiteSpace(dataFolder))
        {
            errors.Add(("dataFolder", RestoreApiCodes.FolderRequired));
        }

        var unitInfo = await _units.GetAsync(source, refresh: false, cancellationToken).ConfigureAwait(false);
        var live = unitInfo.Units.FirstOrDefault(u => string.Equals(u.Name, database, StringComparison.Ordinal));
        long? databaseBytes = live is { SizeBytes: > 0 } ? live.SizeBytes : planning.Plan?.Steps[0].Artifact.PlaintextSize;
        var (rates, proven) = await HistoryAsync(source.Id, engine.Id, planning.Plan?.PlaintextBytes ?? 0, cancellationToken).ConfigureAwait(false);
        var names = await TargetNamesAsync(cancellationToken).ConfigureAwait(false);
        var evaluation = new RestoreEvaluation
        {
            Subject = subject,
            Planning = planning,
            Target = target,
            TargetDatabase = targetDatabase,
            Mode = mode,
            Point = point,
            Placement = placement,
            Check = check,
            LeaveRestoring = leaveRestoring,
            Drill = drill,
            Rates = rates,
            DatabaseBytes = databaseBytes,
            Proven = proven,
            TargetNames = names,
            DataFolder = dataFolder,
            LogFolder = logFolder,
        };
        if (planning.Plan is null || targetDatabase.Length == 0 || errors.Any(e => e.Field is "newName" or "targetSourceId"))
        {
            return evaluation with { FieldErrors = errors };
        }

        var facts = await InspectAsync(engine.Restore, new RestoreTargetQuery
        {
            Server = target,
            Database = targetDatabase,
            Mode = mode,
            Placement = placement,
            DataFolder = dataFolder,
            LogFolder = logFolder,
            OriginalDatabase = database,
            OriginalOnTarget = string.Equals(target.Id, source.Id, StringComparison.Ordinal),
        }, cancellationToken).ConfigureAwait(false);
        if (facts.Reachable)
        {
            if (mode == RestoreMode.NewDatabase && facts.DatabaseExists)
            {
                errors.Add(("newName", RestoreCodes.NameExists));
            }

            if (mode == RestoreMode.Replace && !facts.DatabaseExists)
            {
                errors.Add(("mode", RestoreCodes.DatabaseMissing));
            }

            if (facts.MissingFolder is { } missing)
            {
                errors.Add((string.Equals(missing, logFolder, StringComparison.OrdinalIgnoreCase) && !string.Equals(missing, dataFolder, StringComparison.OrdinalIgnoreCase) ? "logFolder" : "dataFolder", RestoreApiCodes.FolderMissing));
            }
        }

        var keys = AvailableKeys();
        var serverRead = await ServerReadAsync(target, engine, planning.Plan!, cancellationToken).ConfigureAwait(false);
        var checks = RestoreChecklist.Evaluate(new RestoreChecklistInput
        {
            Planning = planning,
            Database = database,
            TargetDatabase = targetDatabase,
            TargetServer = target.DisplayName,
            Mode = mode,
            Check = check,
            Drill = drill,
            LeaveRestoring = leaveRestoring,
            Facts = facts,
            StagingFreeBytes = StagingFree(target, engine),
            WorkBytes = engine.Restore?.WorkBytes(target, [.. planning.Plan!.Steps.Select(s => ChainArtifact.From(s.Artifact))]),
            ServerReadBytes = serverRead.Bytes,
            ServerReadsAll = serverRead.All,
            AvailableKeys = keys,
            DatabaseBytes = facts.DatabaseBytes is { } existing && mode == RestoreMode.Replace ? existing : databaseBytes,
            ReportsDiskSpace = capabilities.ReportsTargetDiskSpace,
            DiskSpaceReason = capabilities.ReasonFor(RestoreOption.TargetDiskSpace),
            Rates = rates,
            ReplacesBackedUpDatabase = mode == RestoreMode.Replace && string.Equals(target.Id, source.Id, StringComparison.Ordinal) && engine.Chain is not null,
        });
        return evaluation with
        {
            Facts = facts,
            FieldErrors = errors,
            Checks = checks,
            DataFolder = facts.DataFolder ?? dataFolder,
            LogFolder = facts.LogFolder ?? logFolder,
        };
    }

    public async Task<(RestoreRates Rates, IReadOnlyDictionary<string, (bool Drill, DateTimeOffset AtUtc)> Proven)> HistoryAsync(string sourceId, string engineId, long plannedBytes, CancellationToken cancellationToken)
    {
        IReadOnlyList<RestoreRunRecord> recent;
        try
        {
            recent = await _runs.RecentSucceededAsync(engineId, RateRuns, cancellationToken).ConfigureAwait(false);
        }
        catch (PersistenceException)
        {
            return (RestoreRates.None, new Dictionary<string, (bool, DateTimeOffset)>(StringComparer.Ordinal));
        }

        return (RatesFrom(recent, plannedBytes), ProvenFrom(recent.Where(r => string.Equals(r.SourceId, sourceId, StringComparison.Ordinal))));
    }

    public const double ComparableShare = 0.1;

    public static RestoreRates RatesFrom(IReadOnlyList<RestoreRunRecord> recent, long plannedBytes)
    {
        ArgumentNullException.ThrowIfNull(recent);
        var basis = recent.FirstOrDefault(r => r.RestoreMs is > 0 && r.PlaintextBytes > 0 && r.FinishedUtc is not null && r.PlaintextBytes >= plannedBytes * ComparableShare);
        if (basis is null)
        {
            return RestoreRates.None;
        }

        double? download = basis.DownloadMs is > 0 && basis.DownloadBytes > 0 ? basis.DownloadBytes * 1000.0 / basis.DownloadMs.Value : null;
        var checkedRun = recent.FirstOrDefault(r => r.CheckMs is > 0 && r.DatabaseBytes is > 0 && r.PlaintextBytes >= plannedBytes * ComparableShare);
        double? check = checkedRun is null ? null : checkedRun.DatabaseBytes!.Value * 1000.0 / checkedRun.CheckMs!.Value;
        return new RestoreRates(download, basis.PlaintextBytes * 1000.0 / basis.RestoreMs!.Value, check, new RestoreRateBasis(basis.Drill, basis.Database, basis.FinishedUtc!.Value));
    }

    private static Dictionary<string, (bool Drill, DateTimeOffset AtUtc)> ProvenFrom(IEnumerable<RestoreRunRecord> runs)
    {
        var proven = new Dictionary<string, (bool Drill, DateTimeOffset AtUtc)>(StringComparer.Ordinal);
        foreach (var run in runs.Where(r => string.Equals(r.Outcome, RestoreRunOutcomes.Succeeded, StringComparison.Ordinal) && r.FinishedUtc is not null))
        {
            foreach (var step in run.Steps)
            {
                if (!proven.TryGetValue(step.ArtifactId, out var known) || known.AtUtc < run.FinishedUtc!.Value)
                {
                    proven[step.ArtifactId] = (run.Drill, run.FinishedUtc!.Value);
                }
            }
        }

        return proven;
    }

    public HashSet<string> AvailableKeys()
    {
        try
        {
            return [.. _keyring.List().Select(k => k.Id.ToString())];
        }
        catch (KeyringException ex)
        {
            LogKeyringUnreadable(ex);
            return [];
        }
    }

    public long? StagingFree(ServerProfile target, IDatabaseEngine engine)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(engine);
        var directory = _options.CurrentValue.StagingFor(target, _paths);
        while (!string.IsNullOrEmpty(directory) && !Directory.Exists(directory))
        {
            directory = Path.GetDirectoryName(directory);
        }

        return string.IsNullOrEmpty(directory) ? null : _fileSystem.TryGetAvailableFreeSpace(directory);
    }

    private async Task<RestoreTargetFacts> InspectAsync(IEngineRestore restore, RestoreTargetQuery query, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(InspectTimeout);
        try
        {
            return await restore.InspectAsync(query, timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return RestoreTargetFacts.Unreachable(RestoreCodes.TargetUnreachable, $"The server did not answer within {InspectTimeout.TotalSeconds:0} seconds.");
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
        {
            LogInspectFailed(ex, query.Server.Id);
            return RestoreTargetFacts.Unreachable(ex is EngineOperationException engine ? engine.Code : RestoreCodes.TargetUnreachable, ex.Message);
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "The keyring could not be listed for a restore evaluation.")]
    private partial void LogKeyringUnreadable(Exception exception);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Inspecting the restore target {Target} failed.")]
    private partial void LogInspectFailed(Exception exception, string target);

    private async Task<(long Bytes, bool All)> ServerReadAsync(ServerProfile target, IDatabaseEngine engine, RestorePlan plan, CancellationToken cancellationToken)
    {
        if (!engine.Capabilities.SupportsDirectWrite || target.DirectWrite?.TargetId is not { } targetId)
        {
            return (0, false);
        }

        long bytes = 0;
        var all = plan.Steps.Count > 0;
        foreach (var step in plan.Steps)
        {
            if (await _fetcher.ResolveServerReadAsync(step.Artifact, targetId, cancellationToken).ConfigureAwait(false) is null)
            {
                all = false;
                continue;
            }

            bytes += step.Artifact.Parts.Count == 0 ? step.Artifact.PlaintextSize : step.Artifact.Parts.Sum(p => p.LocalSize);
        }

        return (bytes, all);
    }
}
