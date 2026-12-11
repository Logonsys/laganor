using Laganor.Core.Backup;
using Laganor.Core.Configuration;
using Laganor.Core.Jobs;
using Laganor.Core.Scheduling;
using Laganor.Persistence;
using Laganor.Persistence.Audit;
using Laganor.Persistence.Jobs;
using Microsoft.Extensions.Options;

namespace Laganor.Server.Scheduling;

public sealed class SchedulerTuning
{
    public TimeSpan MisfireThreshold { get; set; } = JobScheduler.DefaultMisfireThreshold;

    public TimeSpan IdleRecheck { get; set; } = TimeSpan.FromMinutes(15);

    public TimeSpan AlarmRecheck { get; set; } = TimeSpan.FromMinutes(1);

    public TimeSpan DeadlineRecheck { get; set; } = TimeSpan.FromSeconds(30);
}

public sealed record ScheduledJobInfo(string ServerId, string Cron, string TimeZone, DateTimeOffset? NextFireUtc, DateTimeOffset? PreviousFireUtc)
{
    public string? JobId { get; init; }

    public string? JobName { get; init; }

    public string? Kind { get; init; }

    public bool Paused { get; init; }
}

public sealed record SchedulerFire(string SourceId, string JobId, DateTimeOffset ScheduledUtc, DateTimeOffset FiredUtc, SchedulerDecision Decision, string? OperationId);

public enum SchedulerDecision
{
    Started,
    Missed,
    SkippedMisfire,
    SkippedPaused,
    SkippedRunning,
}

public sealed partial class JobScheduler : BackgroundService
{
    public static readonly TimeSpan DefaultMisfireThreshold = TimeSpan.FromMinutes(5);
    public static readonly AuditActor SchedulerActor = new(null, "scheduler");
    private const int MaxRecentFires = 200;

    private readonly IOptionsMonitor<LaganorOptions> _options;
    private readonly RunCoordinator _runs;
    private readonly IJobStateStore _states;
    private readonly Laganor.Core.Notifications.INotifier _notifier;
    private readonly TimeProvider _time;
    private readonly SchedulerTuning _tuning;
    private readonly ILogger<JobScheduler> _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Dictionary<(string Source, string Job), Cursor> _cursors = [];
    private readonly LinkedList<SchedulerFire> _recent = new();
    private readonly Lock _recentGate = new();
    private IDisposable? _subscription;
    private CancellationTokenSource _wake = new();
    private bool _loaded;
    private int _passes;

    public JobScheduler(
        IOptionsMonitor<LaganorOptions> options,
        RunCoordinator runs,
        IJobStateStore states,
        Laganor.Core.Notifications.INotifier notifier,
        TimeProvider time,
        SchedulerTuning tuning,
        ILogger<JobScheduler> logger)
    {
        _notifier = notifier;
        _options = options;
        _runs = runs;
        _states = states;
        _time = time;
        _tuning = tuning;
        _logger = logger;
    }

    public int CompletedPasses => Volatile.Read(ref _passes);

    public bool IsRunning { get; private set; }

    public IReadOnlyList<SchedulerFire> RecentFires
    {
        get
        {
            lock (_recentGate)
            {
                return [.. _recent];
            }
        }
    }

    public static TimeZoneInfo ZoneOf(LaganorOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        return ScheduleHelper.TryResolveTimeZone(options.Schedule.TimeZone, out var zone) ? zone : TimeZoneInfo.Utc;
    }

    public override Task StartAsync(CancellationToken cancellationToken)
    {
        _subscription = _options.OnChange((_, _) => Wake());
        return base.StartAsync(cancellationToken);
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        _subscription?.Dispose();
        IsRunning = false;
        await base.StopAsync(cancellationToken).ConfigureAwait(false);
    }

    public override void Dispose()
    {
        _subscription?.Dispose();
        _gate.Dispose();
        _wake.Dispose();
        base.Dispose();
    }

    public void Wake()
    {
        try
        {
            _wake.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    public async Task<IReadOnlyList<SchedulerFire>> TickAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!_loaded)
            {
                await LoadAsync(cancellationToken).ConfigureAwait(false);
            }

            var fires = new List<SchedulerFire>();
            var now = _time.GetUtcNow();
            var options = _options.CurrentValue;
            var zone = ZoneOf(options);
            var seen = new HashSet<(string, string)>();
            foreach (var server in options.Servers.Where(s => ServerProfile.IsValidId(s.Id)))
            {
                foreach (var job in server.Jobs)
                {
                    var key = (server.Id, job.Id);
                    seen.Add(key);
                    var signature = JobScheduleText.Canonical(job.Schedule);
                    if (!_cursors.TryGetValue(key, out var cursor))
                    {
                        cursor = new Cursor(now, signature);
                        _cursors[key] = cursor;
                    }
                    else if (cursor.Signature != signature)
                    {
                        cursor = new Cursor(cursor.HandledUtc > now ? cursor.HandledUtc : now, signature);
                        _cursors[key] = cursor;
                    }

                    var due = LatestDue(job.Schedule, zone, cursor.HandledUtc, now);
                    if (due is null)
                    {
                        continue;
                    }

                    _cursors[key] = cursor with { HandledUtc = due.Value };
                    if (!options.Schedule.Enabled || !server.Enabled || !job.Enabled)
                    {
                        continue;
                    }

                    fires.Add(await FireAsync(server, job, due.Value, now, cancellationToken).ConfigureAwait(false));
                }
            }

            foreach (var stale in _cursors.Keys.Where(k => !seen.Contains(k)).ToList())
            {
                _cursors.Remove(stale);
            }

            Interlocked.Increment(ref _passes);
            return fires;
        }
        finally
        {
            _gate.Release();
        }
    }

    public DateTimeOffset? NextRun(ServerProfile server, BackupJob job)
    {
        ArgumentNullException.ThrowIfNull(server);
        ArgumentNullException.ThrowIfNull(job);
        var options = _options.CurrentValue;
        if (!options.Schedule.Enabled || !server.Enabled || !job.Enabled)
        {
            return null;
        }

        var now = _time.GetUtcNow();
        var after = server.PausedUntilUtc is { } paused && paused > now ? paused : now;
        return JobScheduleEvaluator.NextAfter(job.Schedule, ZoneOf(options), after);
    }

    public DateTimeOffset? PreviousRun(string sourceId, string jobId)
    {
        lock (_recentGate)
        {
            return _recent.Where(f => f.SourceId == sourceId && f.JobId == jobId).Select(f => (DateTimeOffset?)f.ScheduledUtc).FirstOrDefault();
        }
    }

    public Task<IReadOnlyList<ScheduledJobInfo>> DescribeAsync(CancellationToken cancellationToken)
    {
        _ = cancellationToken;
        var options = _options.CurrentValue;
        var zone = ZoneOf(options);
        var now = _time.GetUtcNow();
        var result = new List<ScheduledJobInfo>();
        foreach (var server in options.Servers.OrderBy(s => s.Id, StringComparer.Ordinal))
        {
            foreach (var job in server.Jobs)
            {
                result.Add(new ScheduledJobInfo(server.Id, JobScheduleText.Canonical(job.Schedule), ScheduleHelper.IanaIdOf(zone), NextRun(server, job), PreviousRun(server.Id, job.Id))
                {
                    JobId = job.Id,
                    JobName = job.DisplayName,
                    Kind = Core.Catalog.ArtifactNames.KindName(job.Kind),
                    Paused = server.IsPaused(now),
                });
            }
        }

        return Task.FromResult<IReadOnlyList<ScheduledJobInfo>>(result);
    }

    public DateTimeOffset? NextDue()
    {
        var options = _options.CurrentValue;
        if (!options.Schedule.Enabled)
        {
            return null;
        }

        var zone = ZoneOf(options);
        var now = _time.GetUtcNow();
        DateTimeOffset? earliest = null;
        foreach (var server in options.Servers.Where(s => s.Enabled))
        {
            foreach (var job in server.Jobs.Where(j => j.Enabled))
            {
                var after = _cursors.TryGetValue((server.Id, job.Id), out var cursor) ? cursor.HandledUtc : now;
                if (JobScheduleEvaluator.NextAfter(job.Schedule, zone, after) is { } next && (earliest is null || next < earliest))
                {
                    earliest = next;
                }
            }
        }

        return earliest;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        IsRunning = true;
        while (!stoppingToken.IsCancellationRequested)
        {
            var wake = Interlocked.Exchange(ref _wake, new CancellationTokenSource());
            wake.Dispose();
            var woken = _wake.Token;
            try
            {
                await TickAsync(stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                LogTickFailed(ex);
            }

            var now = _time.GetUtcNow();
            var next = NextDue();
            var delay = next is { } due ? due - now : _tuning.IdleRecheck;
            if (delay > _tuning.IdleRecheck)
            {
                delay = _tuning.IdleRecheck;
            }

            if (delay < TimeSpan.Zero)
            {
                delay = TimeSpan.Zero;
            }

            using var linked = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken, woken);
            try
            {
                await Task.Delay(delay, _time, linked.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                if (stoppingToken.IsCancellationRequested)
                {
                    break;
                }
            }
        }

        IsRunning = false;
    }

    private static DateTimeOffset? LatestDue(JobSchedule schedule, TimeZoneInfo zone, DateTimeOffset after, DateTimeOffset now)
    {
        DateTimeOffset? latest = null;
        foreach (var occurrence in JobScheduleEvaluator.After(schedule, zone, after))
        {
            if (occurrence > now)
            {
                break;
            }

            latest = occurrence;
        }

        return latest;
    }

    private async Task LoadAsync(CancellationToken cancellationToken)
    {
        try
        {
            var options = _options.CurrentValue;
            var states = await _states.ListAsync(cancellationToken).ConfigureAwait(false);
            foreach (var state in states)
            {
                var job = options.Servers.FirstOrDefault(s => s.Id == state.SourceId)?.FindJob(state.JobId);
                if (job is not null && state.LastScheduledUtc is { } handled)
                {
                    _cursors[(state.SourceId, state.JobId)] = new Cursor(handled, JobScheduleText.Canonical(job.Schedule));
                }
            }
        }
        catch (PersistenceException ex)
        {
            LogStatesUnavailable(ex);
        }

        _loaded = true;
    }

    private async Task<SchedulerFire> FireAsync(ServerProfile server, BackupJob job, DateTimeOffset due, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var late = now - due > _tuning.MisfireThreshold;
        SchedulerDecision decision;
        string? operationId = null;
        if (server.IsPaused(now))
        {
            decision = SchedulerDecision.SkippedPaused;
            LogPaused(server.Id, job.Id, server.PausedUntilUtc);
        }
        else if (late && !job.Rules.RunMissedStart)
        {
            decision = SchedulerDecision.SkippedMisfire;
            LogMisfired(server.Id, job.Id, due);
        }
        else
        {
            var operation = _runs.TryStart(new JobRunStart
            {
                Server = server,
                Job = job,
                Trigger = late ? RunTrigger.Missed : RunTrigger.Scheduled,
                Actor = SchedulerActor,
                ScheduledUtc = due,
            });
            operationId = operation?.Id;
            decision = operation is null ? SchedulerDecision.SkippedRunning : late ? SchedulerDecision.Missed : SchedulerDecision.Started;
            if (operation is not null)
            {
                LogStarted(server.Id, job.Id, due, late);
            }
        }

        var skipReason = decision switch
        {
            SchedulerDecision.SkippedMisfire => Laganor.Core.Jobs.JobAlerts.StartTooLate,
            SchedulerDecision.SkippedRunning => Laganor.Core.Jobs.JobAlerts.PreviousRunRunning,
            _ => null,
        };
        try
        {
            await _states.RecordAsync(server.Id, job.Id, due, null, cancellationToken).ConfigureAwait(false);
            if (skipReason is not null)
            {
                await _states.RecordSkipAsync(server.Id, job.Id, due, skipReason, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (PersistenceException ex)
        {
            LogStatesUnavailable(ex);
        }

        if (skipReason is not null)
        {
            _notifier.Publish(new Laganor.Core.Notifications.NotificationEvent(
                Laganor.Core.Notifications.NotificationEventKinds.BackupMissed,
                Laganor.Core.Notifications.NotificationSeverity.Warning,
                now)
            {
                SourceId = server.Id,
                SourceName = server.DisplayName,
                EngineId = server.Engine,
                JobName = job.DisplayName,
                ScheduledUtc = due,
                FailureCode = skipReason,
            });
        }

        var fire = new SchedulerFire(server.Id, job.Id, due, now, decision, operationId);
        lock (_recentGate)
        {
            _recent.AddFirst(fire);
            while (_recent.Count > MaxRecentFires)
            {
                _recent.RemoveLast();
            }
        }

        return fire;
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Started job {JobId} of {ServerId} for its start at {ScheduledUtc:O} (missed start: {Missed}).")]
    private partial void LogStarted(string serverId, string jobId, DateTimeOffset scheduledUtc, bool missed);

    [LoggerMessage(Level = LogLevel.Information, Message = "Skipped job {JobId} of {ServerId}: the source is paused until {PausedUntilUtc:O}.")]
    private partial void LogPaused(string serverId, string jobId, DateTimeOffset? pausedUntilUtc);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Job {JobId} of {ServerId} missed its start at {ScheduledUtc:O} and does not run missed starts; it waits for its next start.")]
    private partial void LogMisfired(string serverId, string jobId, DateTimeOffset scheduledUtc);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The scheduler state could not be read or written.")]
    private partial void LogStatesUnavailable(Exception exception);

    [LoggerMessage(Level = LogLevel.Error, Message = "A scheduler pass failed.")]
    private partial void LogTickFailed(Exception exception);

    private sealed record Cursor(DateTimeOffset HandledUtc, string Signature);
}

public sealed class BackupShutdownCoordinator : IHostedService
{
    private readonly JobScheduler _scheduler;
    private readonly BackupRunTracker _tracker;
    private readonly Laganor.Server.Hosting.BootstrapSettings _bootstrap;

    public BackupShutdownCoordinator(JobScheduler scheduler, BackupRunTracker tracker, Laganor.Server.Hosting.BootstrapSettings bootstrap)
    {
        _scheduler = scheduler;
        _tracker = tracker;
        _bootstrap = bootstrap;
    }

    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        await _scheduler.StopAsync(cancellationToken).ConfigureAwait(false);
        await _tracker.DrainAsync(_bootstrap.Network.ShutdownGracePeriod, cancellationToken).ConfigureAwait(false);
    }
}
