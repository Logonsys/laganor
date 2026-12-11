using System.Text.Json.Nodes;
using Laganor.Core.Backup;
using Laganor.Core.Configuration;
using Laganor.Core.Jobs;
using Laganor.Core.Scheduling;
using Laganor.Persistence;
using Laganor.Persistence.Audit;
using Laganor.Persistence.History;
using Laganor.Persistence.Jobs;
using Laganor.Server.Api;
using Laganor.Server.Operations;
using Microsoft.Extensions.Options;

namespace Laganor.Server.Scheduling;

public sealed record JobRunStart
{
    public required ServerProfile Server { get; init; }

    public BackupJob? Job { get; init; }

    public IReadOnlyCollection<string>? Units { get; init; }

    public RunTrigger Trigger { get; init; } = RunTrigger.Manual;

    public required AuditActor Actor { get; init; }

    public string? StartedBy { get; init; }

    public DateTimeOffset? ScheduledUtc { get; init; }
}

public sealed partial class RunCoordinator
{
    private readonly IBackupOrchestrator _orchestrator;
    private readonly OperationManager _operations;
    private readonly BackupRunTracker _tracker;
    private readonly RunSlots _slots;
    private readonly IJobStateStore _states;
    private readonly IRunHistoryStore _history;
    private readonly IOptionsMonitor<LaganorOptions> _options;
    private readonly TimeProvider _time;
    private readonly ILogger<RunCoordinator> _logger;

    public RunCoordinator(
        IBackupOrchestrator orchestrator,
        OperationManager operations,
        BackupRunTracker tracker,
        RunSlots slots,
        IJobStateStore states,
        IRunHistoryStore history,
        IOptionsMonitor<LaganorOptions> options,
        TimeProvider time,
        ILogger<RunCoordinator> logger)
    {
        _orchestrator = orchestrator;
        _operations = operations;
        _tracker = tracker;
        _slots = slots;
        _states = states;
        _history = history;
        _options = options;
        _time = time;
        _logger = logger;
    }

    public RunSlots Slots => _slots;

    public static string RunKey(string sourceId, string? jobId)
        => jobId is null ? SourceEndpoints.RunKey(sourceId) : $"job:{sourceId}:{jobId}";

    public bool IsRunning(string sourceId, string? jobId) => _operations.IsActive(RunKey(sourceId, jobId));

    public bool IsAnyRunning(string sourceId)
        => _operations.List().Any(o => o.Kind == OperationKind.Backup && !o.IsFinished && string.Equals(o.Scope.SourceId, sourceId, StringComparison.Ordinal));

    public Operation Start(JobRunStart start)
    {
        ArgumentNullException.ThrowIfNull(start);
        var server = start.Server;
        var job = start.Job;
        return _operations.Start(
            OperationKind.Backup,
            new OperationScope(SourceId: server.Id, JobId: job?.Id, JobName: job?.DisplayName),
            start.Actor,
            RunKey(server.Id, job?.Id),
            ApiCodes.RunAlreadyRunning,
            ctx => RunAsync(ctx, start));
    }

    public Operation? TryStart(JobRunStart start)
    {
        ArgumentNullException.ThrowIfNull(start);
        try
        {
            return Start(start);
        }
        catch (ApiException ex) when (ex.Code == ApiCodes.RunAlreadyRunning)
        {
            LogAlreadyRunning(start.Server.Id, start.Job?.Id ?? "");
            return null;
        }
    }

    private async Task<object?> RunAsync(OperationContext ctx, JobRunStart start)
    {
        var server = start.Server;
        var job = start.Job;
        using var slot = await _slots.EnterAsync(
                server.Id,
                () => ctx.Emit(OperationEventTypes.State, new JsonObject { ["state"] = "queued" }),
                ctx.Token)
            .ConfigureAwait(false);
        if (start.Trigger != RunTrigger.Manual && job is { Rules.OnlyInWindow: true } && !InsideWindow(server))
        {
            LogOutsideWindow(server.Id, job.Id);
            ctx.EndAs(OperationState.Cancelled, JobCodes.OutsideWindow);
            return null;
        }

        using var handle = _tracker.TryBegin(server.Id, ctx.Token)
            ?? throw new OperationFailedException(ApiCodes.ServerStopping, result: null);
        if (job is not null)
        {
            try
            {
                await _states.RecordAsync(server.Id, job.Id, start.ScheduledUtc, _time.GetUtcNow(), CancellationToken.None).ConfigureAwait(false);
            }
            catch (PersistenceException ex)
            {
                LogStateNotRecorded(ex, server.Id, job.Id);
            }
        }

        var estimate = new BackupProgressTracker(_time);
        var gate = new Lock();
        var progress = new SyncProgress<BackupProgress>(p =>
        {
            lock (gate)
            {
                if (estimate.Next(p) is { } dto)
                {
                    ctx.Emit(p.TargetId is null ? OperationEventTypes.Progress : OperationEventTypes.Copy, dto);
                }
            }
        });
        var report = await _orchestrator.RunAsync(
                new BackupRunRequest
                {
                    Server = server,
                    Job = job,
                    OnlyDatabases = start.Units,
                    Trigger = start.Trigger,
                    StartedBy = start.StartedBy,
                },
                progress,
                handle.Token)
            .ConfigureAwait(false);
        var runId = await FindRunIdAsync(report).ConfigureAwait(false);
        ctx.Operation.RunId = runId;
        var outcome = DatabaseRunHistory.OutcomeOf(report);
        var errorCode = report.StopReason ?? RunDto.FirstErrorCode(report);
        var result = new RunResultDto(
            runId,
            outcome,
            report.Failure,
            errorCode,
            report.SuccessCount,
            report.FailedCount,
            report.PartialCount,
            report.RetentionErrorCode,
            [.. report.Results.Select(r => RunDto.UnitResult(r, report.EngineId))])
        {
            JobId = report.JobId,
            JobName = report.JobName,
            JobKind = report.JobKind,
            StopReason = ReasonDto.Of(report.StopReason),
        };
        ctx.EndAs(SourceEndpoints.EndStateOf(outcome), outcome == RunOutcome.Cancelled && report.StopReason is null ? null : errorCode);
        return result;
    }

    private bool InsideWindow(ServerProfile server)
    {
        if (server.Window is not { IsValid: true } window)
        {
            return true;
        }

        var zone = ScheduleHelper.TryResolveTimeZone(_options.CurrentValue.Schedule.TimeZone, out var resolved) ? resolved : TimeZoneInfo.Utc;
        return window.Contains(_time.GetUtcNow(), zone);
    }

    private async Task<long?> FindRunIdAsync(BackupRunReport report)
    {
        try
        {
            var page = await _history.QueryAsync(
                    new RunHistoryQuery
                    {
                        ServerId = report.ServerId,
                        JobId = report.JobId,
                        FromUtc = report.StartedUtc,
                        ToUtc = report.StartedUtc.AddMilliseconds(1),
                        Limit = 1,
                    },
                    CancellationToken.None)
                .ConfigureAwait(false);
            return page.Items.Count > 0 ? page.Items[0].Id : null;
        }
        catch (PersistenceException)
        {
            return null;
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Skipped a start of job {JobId} of {ServerId}: the job is already running.")]
    private partial void LogAlreadyRunning(string serverId, string jobId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Skipped a start of job {JobId} of {ServerId}: it may only start inside the backup window.")]
    private partial void LogOutsideWindow(string serverId, string jobId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The start of job {JobId} of {ServerId} could not be recorded.")]
    private partial void LogStateNotRecorded(Exception exception, string serverId, string jobId);
}
