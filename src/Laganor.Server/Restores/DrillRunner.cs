using System.Text.Json;
using System.Text.Json.Nodes;
using Laganor.Core.Configuration;
using Laganor.Core.Engines;
using Laganor.Core.Notifications;
using Laganor.Core.Restore;
using Laganor.Persistence.Audit;
using Laganor.Persistence.Profiles;
using Laganor.Persistence.Restores;
using Laganor.Server.Api;
using Laganor.Server.Operations;

namespace Laganor.Server.Restores;

public sealed record DrillRunResultDto(long DrillRunId, string Outcome, int Databases, int Passed, string? ErrorCode);

public sealed partial class DrillRunner
{
    public const string ScheduleActorName = "scheduler";
    public static readonly AuditActor ScheduleActor = new(null, ScheduleActorName);

    private readonly IServerProfileRepository _profiles;
    private readonly IDatabaseEngineRegistry _engines;
    private readonly RestoreCoordinator _coordinator;
    private readonly IChainRestoreRunner _runner;
    private readonly IRestoreRunStore _runs;
    private readonly IDrillRunStore _drills;
    private readonly IAuditLog _audit;
    private readonly INotifier _notifier;
    private readonly OperationManager _operations;
    private readonly Scheduling.SchedulerTuning _tuning;
    private readonly TimeProvider _time;
    private readonly ILogger<DrillRunner> _logger;

    public DrillRunner(
        IServerProfileRepository profiles,
        IDatabaseEngineRegistry engines,
        RestoreCoordinator coordinator,
        IChainRestoreRunner runner,
        IRestoreRunStore runs,
        IDrillRunStore drills,
        IAuditLog audit,
        INotifier notifier,
        OperationManager operations,
        Scheduling.SchedulerTuning tuning,
        TimeProvider time,
        ILogger<DrillRunner> logger)
    {
        _profiles = profiles;
        _engines = engines;
        _coordinator = coordinator;
        _runner = runner;
        _runs = runs;
        _drills = drills;
        _audit = audit;
        _notifier = notifier;
        _operations = operations;
        _tuning = tuning;
        _time = time;
        _logger = logger;
    }

    public static string ExclusiveKey(string sourceId) => "drill:" + sourceId;

    public Operation Start(ServerProfile source, string trigger, AuditActor actor, string? address)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(actor);
        var plan = source.Drill?.Clone() ?? new RestoreDrillPlan();
        return _operations.Start(
            OperationKind.Drill,
            new OperationScope(SourceId: source.Id),
            actor,
            ExclusiveKey(source.Id),
            RestoreDrillCodes.AlreadyRunning,
            context => RunAsync(context, source, plan, trigger, actor, address));
    }

    private async Task<object?> RunAsync(OperationContext context, ServerProfile source, RestoreDrillPlan plan, string trigger, AuditActor actor, string? address)
    {
        var targetId = string.IsNullOrWhiteSpace(plan.TargetSourceId) ? source.Id : plan.TargetSourceId;
        var target = string.Equals(targetId, source.Id, StringComparison.Ordinal)
            ? source
            : (await _profiles.GetAsync(targetId, CancellationToken.None).ConfigureAwait(false))?.Profile;
        var engine = _engines.Resolve(source);
        var restore = engine.Restore;
        var check = plan.Check && engine.Capabilities.Restore?.ConsistencyCheck == true;
        var settings = new DrillRunSettings
        {
            TargetSourceId = targetId,
            TargetSourceName = target?.DisplayName ?? targetId,
            Selection = JsonNamingPolicy.KebabCaseLower.ConvertName(plan.Selection.ToString()),
            Check = check,
            MaxHours = plan.MaxHours,
        };

        var units = await _coordinator.UnitsAsync(source, context.Token).ConfigureAwait(false);
        var restorable = units.Where(u => u.Value.Any(e => e.Stored(null))).Select(u => u.Key).ToHashSet(StringComparer.Ordinal);
        var proven = await _runs.LastProvenAsync(source.Id, context.Token).ConfigureAwait(false);
        var chosen = RestoreDrillPlanner.Choose(plan, restorable, proven);
        var items = chosen.Select(d => new DrillRunItem { Database = d, Outcome = RestoreDrillOutcomes.ItemNotReached }).ToList();
        var record = await _drills.StartAsync(
                new DrillRunRecord
                {
                    OperationId = context.Operation.Id,
                    SourceId = source.Id,
                    SourceName = source.DisplayName,
                    Trigger = trigger,
                    StartedBy = actor.Name,
                    StartedUtc = _time.GetUtcNow(),
                    Settings = settings,
                    Items = items,
                },
                CancellationToken.None)
            .ConfigureAwait(false);
        await AuditAsync("drill.started", actor, address, record, null, null).ConfigureAwait(false);

        string? runError = null;
        if (target is null)
        {
            runError = RestoreDrillCodes.TargetMissing;
        }
        else if (restore is null)
        {
            runError = RestoreCodes.EngineCannotRestore;
        }
        else if (items.Count == 0)
        {
            runError = RestoreDrillCodes.NothingToDrill;
        }

        if (runError is not null)
        {
            items = [.. items.Select(i => i with { Outcome = RestoreDrillOutcomes.ItemSkipped, ErrorCode = runError })];
            return await FinishAsync(context, record, items, runError, actor, address, plan).ConfigureAwait(false);
        }

        using var deadline = new CancellationTokenSource();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(context.Token, deadline.Token);
        using var watching = new CancellationTokenSource();
        var watcher = WatchDeadlineAsync(_time.GetUtcNow() + TimeSpan.FromHours(plan.MaxHours), deadline, watching.Token);
        try
        {
            for (var i = 0; i < items.Count; i++)
            {
                if (context.Token.IsCancellationRequested)
                {
                    items[i] = items[i] with { Outcome = RestoreDrillOutcomes.ItemCancelled };
                    continue;
                }

                if (deadline.IsCancellationRequested)
                {
                    items[i] = items[i] with { Outcome = RestoreDrillOutcomes.ItemTimedOut, ErrorCode = RestoreDrillCodes.TimedOut };
                    continue;
                }

                context.Emit(OperationEventTypes.Progress, new JsonObject
                {
                    ["database"] = items[i].Database,
                    ["index"] = i + 1,
                    ["count"] = items.Count,
                });
                items[i] = await DrillAsync(context, source, target!, restore!, items[i], restorable, check, actor, address, plan, deadline, linked.Token).ConfigureAwait(false);
                await _drills.SaveItemsAsync(record.Id, items, CancellationToken.None).ConfigureAwait(false);
            }
        }
        finally
        {
            await watching.CancelAsync().ConfigureAwait(false);
            await watcher.ConfigureAwait(false);
        }

        return await FinishAsync(context, record, items, null, actor, address, plan).ConfigureAwait(false);
    }

    private async Task WatchDeadlineAsync(DateTimeOffset deadlineUtc, CancellationTokenSource deadline, CancellationToken stop)
    {
        try
        {
            while (_time.GetUtcNow() < deadlineUtc)
            {
                await Task.Delay(_tuning.DeadlineRecheck, _time, stop).ConfigureAwait(false);
            }

            await deadline.CancelAsync().ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
        }
    }

    private async Task<DrillRunItem> DrillAsync(
        OperationContext context,
        ServerProfile source,
        ServerProfile target,
        IEngineRestore restore,
        DrillRunItem item,
        HashSet<string> restorable,
        bool check,
        AuditActor actor,
        string? address,
        RestoreDrillPlan plan,
        CancellationTokenSource deadline,
        CancellationToken token)
    {
        var database = item.Database;
        if (!restorable.Contains(database))
        {
            return item with { Outcome = RestoreDrillOutcomes.ItemSkipped, ErrorCode = RestoreDrillCodes.DatabaseNotRestorable };
        }

        var name = RestoreDrillPlanner.DrillDatabaseName(database, n => restore.ValidateName(n) is null);
        item = item with { DrillDatabase = name };
        try
        {
            if (await restore.ExistsAsync(target, name, token).ConfigureAwait(false))
            {
                var latest = await _runs.LatestOnTargetAsync(target.Id, name, token).ConfigureAwait(false);
                if (latest is not { Drill: true } || latest.Condition is not ("drill-left" or "new-database-left"))
                {
                    return item with { Outcome = RestoreDrillOutcomes.ItemSkipped, ErrorCode = RestoreDrillCodes.NameTaken };
                }

                await restore.DropAsync(target, name, token).ConfigureAwait(false);
                LogLeftoverRemoved(name, target.Id);
            }

            var request = new RestoreRequestDto
            {
                Database = database,
                Point = new RestorePointChoiceDto(RestorePointKind.Latest, null, null),
                TargetSourceId = target.Id,
                Mode = RestoreMode.NewDatabase,
                NewName = name,
                Check = check,
                Drill = true,
                LeaveRestoring = false,
                Notify = false,
            };
            var evaluation = await _coordinator.EvaluateAsync(source, request, administrator: false, _time.GetUtcNow(), token).ConfigureAwait(false);
            if (!evaluation.CanStart)
            {
                var reason = evaluation.Checks.FirstOrDefault(c => c.Blocks)?.ReasonCode
                    ?? evaluation.Planning.Problem
                    ?? evaluation.FieldErrors.Select(e => e.Code).FirstOrDefault()
                    ?? RestoreDrillCodes.Blocked;
                return item with { Outcome = RestoreDrillOutcomes.ItemFailed, ErrorCode = reason };
            }

            item = item with { Acknowledged = evaluation.AcknowledgementsNeeded };
            var notifier = plan.Notify == DrillNotify.Always ? _notifier : new FailureOnlyNotifier(_notifier);
            var progress = new SyncProgress<RestoreRunProgress>(p => context.Emit(
                OperationEventTypes.Progress,
                new RestoreRunProgressDto(p.Phase, p.Step, p.Steps, p.Completed, p.Total, p.Percent, p.TargetId)));
            var execution = await RestoreEndpoints.ExecuteAsync(evaluation, _runner, _runs, _audit, notifier, actor, address, _time, context.Operation.Id, progress, token).ConfigureAwait(false);
            item = item with { RestoreRunId = execution.Record.Id };
            if (execution.Cancelled)
            {
                return deadline.IsCancellationRequested && !context.Token.IsCancellationRequested
                    ? item with { Outcome = RestoreDrillOutcomes.ItemTimedOut, ErrorCode = RestoreDrillCodes.TimedOut }
                    : item with { Outcome = RestoreDrillOutcomes.ItemCancelled };
            }

            return execution.Outcome == RestoreRunOutcomes.Succeeded
                ? item with { Outcome = RestoreDrillOutcomes.ItemPassed, ErrorCode = null }
                : item with { Outcome = RestoreDrillOutcomes.ItemFailed, ErrorCode = execution.ErrorCode ?? RestoreDrillCodes.Blocked };
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            return deadline.IsCancellationRequested && !context.Token.IsCancellationRequested
                ? item with { Outcome = RestoreDrillOutcomes.ItemTimedOut, ErrorCode = RestoreDrillCodes.TimedOut }
                : item with { Outcome = RestoreDrillOutcomes.ItemCancelled };
        }
        catch (Exception ex) when (ex is EngineOperationException or RestoreException or UnknownEngineException)
        {
            LogDatabaseFailed(ex, database, source.Id);
            return item with { Outcome = RestoreDrillOutcomes.ItemFailed, ErrorCode = DomainErrors.CodeOf(ex) };
        }
    }

    private async Task<object?> FinishAsync(OperationContext context, DrillRunRecord record, List<DrillRunItem> items, string? runError, AuditActor actor, string? address, RestoreDrillPlan plan)
    {
        var outcome = RestoreDrillPlanner.Outcome([.. items.Select(i => i.Outcome)]);
        var error = runError ?? items.FirstOrDefault(i => i.Outcome != RestoreDrillOutcomes.ItemPassed && i.ErrorCode is not null)?.ErrorCode;
        if (outcome == RestoreDrillOutcomes.Succeeded)
        {
            error = null;
        }

        var finished = await _drills.FinishAsync(record.Id, outcome, error, items, _time.GetUtcNow(), CancellationToken.None).ConfigureAwait(false) ?? record;
        await AuditAsync("drill.finished", actor, address, finished, outcome, error).ConfigureAwait(false);
        foreach (var item in items.Where(i => i.RestoreRunId is null && i.Outcome is RestoreDrillOutcomes.ItemSkipped or RestoreDrillOutcomes.ItemFailed or RestoreDrillOutcomes.ItemTimedOut))
        {
            _notifier.Publish(new NotificationEvent(NotificationEventKinds.RestoreFailed, NotificationSeverity.Critical, _time.GetUtcNow())
            {
                SourceId = record.SourceId,
                SourceName = record.SourceName,
                Database = item.Database,
                DestinationDatabase = item.DrillDatabase,
                StartedBy = record.StartedBy,
                StartedUtc = record.StartedUtc,
                FailureCode = item.ErrorCode,
            });
        }

        var passed = items.Count(i => i.Outcome == RestoreDrillOutcomes.ItemPassed);
        LogFinished(record.SourceId, record.Id, outcome, passed, items.Count);
        var result = new DrillRunResultDto(record.Id, outcome, items.Count, passed, error);
        switch (outcome)
        {
            case RestoreDrillOutcomes.Succeeded:
                return result;
            case RestoreDrillOutcomes.CompletedWithErrors:
                context.EndAs(OperationState.CompletedWithErrors, error);
                return result;
            case RestoreDrillOutcomes.Cancelled:
                context.EndAs(OperationState.Cancelled, RestoreFailures.Cancelled);
                return result;
            default:
                throw new OperationFailedException(error ?? RestoreDrillCodes.Blocked, result);
        }
    }

    private Task<AuditRecord> AuditAsync(string action, AuditActor actor, string? address, DrillRunRecord record, string? outcome, string? error)
        => _audit.AppendAsync(
            new AuditEntry
            {
                Action = action,
                Actor = actor,
                Outcome = outcome is null or RestoreDrillOutcomes.Succeeded ? AuditOutcome.Success : AuditOutcome.Failure,
                TargetType = "source",
                TargetId = record.SourceId,
                SourceAddress = address,
                Detail = new JsonObject
                {
                    ["drillRunId"] = record.Id,
                    ["operationId"] = record.OperationId,
                    ["trigger"] = record.Trigger,
                    ["targetSourceId"] = record.Settings.TargetSourceId,
                    ["databases"] = new JsonArray([.. record.Items.Select(i => JsonValue.Create(i.Database))]),
                    ["check"] = record.Settings.Check,
                    ["maxHours"] = record.Settings.MaxHours,
                    ["outcome"] = outcome,
                    ["error"] = error,
                    ["passed"] = outcome is null ? null : record.Items.Count(i => i.Outcome == RestoreDrillOutcomes.ItemPassed),
                },
            },
            CancellationToken.None);

    private sealed class FailureOnlyNotifier(INotifier inner) : INotifier
    {
        public void Publish(NotificationEvent notification)
        {
            if (notification.Kind != NotificationEventKinds.RestoreSucceeded)
            {
                inner.Publish(notification);
            }
        }

        public Task<NotificationDelivery> SendTestAsync(NotificationChannel channel, CancellationToken cancellationToken = default)
            => inner.SendTestAsync(channel, cancellationToken);
    }

    [LoggerMessage(EventId = 7601, Level = LogLevel.Information, Message = "Restore drill {DrillRunId} of source {SourceId} finished as {Outcome}: {Passed} of {Count} databases passed")]
    private partial void LogFinished(string sourceId, long drillRunId, string outcome, int passed, int count);

    [LoggerMessage(EventId = 7602, Level = LogLevel.Information, Message = "Removed the drill copy {Database} that an earlier drill left on source {TargetId}")]
    private partial void LogLeftoverRemoved(string database, string targetId);

    [LoggerMessage(EventId = 7603, Level = LogLevel.Warning, Message = "The restore drill of database {Database} of source {SourceId} failed")]
    private partial void LogDatabaseFailed(Exception exception, string database, string sourceId);
}
