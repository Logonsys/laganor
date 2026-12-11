using Laganor.Core.Configuration;
using Laganor.Core.Jobs;
using Laganor.Core.Notifications;
using Laganor.Persistence;
using Laganor.Persistence.History;
using Laganor.Persistence.Jobs;
using Microsoft.Extensions.Options;

namespace Laganor.Server.Scheduling;

public sealed partial class JobAlarmWatcher : BackgroundService
{
    private readonly IOptionsMonitor<LaganorOptions> _options;
    private readonly IBackupJobRepository _jobs;
    private readonly IJobStateStore _states;
    private readonly IRunHistoryStore _history;
    private readonly INotifier _notifier;
    private readonly SchedulerTuning _tuning;
    private readonly TimeProvider _time;
    private readonly ILogger<JobAlarmWatcher> _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private int _open = -1;
    private int _passes;

    public JobAlarmWatcher(
        IOptionsMonitor<LaganorOptions> options,
        IBackupJobRepository jobs,
        IJobStateStore states,
        IRunHistoryStore history,
        INotifier notifier,
        SchedulerTuning tuning,
        TimeProvider time,
        ILogger<JobAlarmWatcher> logger)
    {
        _options = options;
        _jobs = jobs;
        _states = states;
        _history = history;
        _notifier = notifier;
        _tuning = tuning;
        _time = time;
        _logger = logger;
    }

    public int? OpenAlarms => Volatile.Read(ref _open) is var open && open < 0 ? null : open;

    public int CompletedPasses => Volatile.Read(ref _passes);

    public override void Dispose()
    {
        _gate.Dispose();
        base.Dispose();
    }

    public async Task<int> EvaluateAsync(CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await EvaluateCoreAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<int> EvaluateCoreAsync(CancellationToken cancellationToken)
    {
        var now = _time.GetUtcNow();
        var profiles = _options.CurrentValue.Servers.ToDictionary(s => s.Id, StringComparer.Ordinal);
        var states = (await _states.ListAsync(cancellationToken).ConfigureAwait(false)).ToDictionary(s => (s.SourceId, s.JobId));
        var open = 0;
        foreach (var stored in await _jobs.ListAllAsync(cancellationToken).ConfigureAwait(false))
        {
            if (!profiles.TryGetValue(stored.SourceId, out var profile))
            {
                continue;
            }

            var job = stored.Job;
            var page = await _history.QueryAsync(
                    new RunHistoryQuery { ServerId = profile.Id, JobId = job.Id, Outcomes = [RunOutcome.Succeeded], Limit = 1 },
                    cancellationToken)
                .ConfigureAwait(false);
            var lastSuccess = page.Items.Count > 0 ? page.Items[0].Report.FinishedUtc : null;
            var alert = JobAlerts.Evaluate(job, lastSuccess, stored.CreatedUtc, now, profile.Enabled);
            var alerted = states.TryGetValue((profile.Id, job.Id), out var state) ? state.AlertedUtc : null;
            if (alert is null)
            {
                if (alerted is not null)
                {
                    await _states.SetAlertedAsync(profile.Id, job.Id, null, cancellationToken).ConfigureAwait(false);
                }

                continue;
            }

            open++;
            if (alerted is not null)
            {
                continue;
            }

            await _states.SetAlertedAsync(profile.Id, job.Id, now, cancellationToken).ConfigureAwait(false);
            _notifier.Publish(new NotificationEvent(NotificationEventKinds.BackupOverdue, NotificationSeverity.Critical, now)
            {
                SourceId = profile.Id,
                SourceName = profile.DisplayName,
                EngineId = profile.Engine,
                JobName = job.DisplayName,
                LastSuccessUtc = lastSuccess,
                Threshold = alert.Threshold,
                FailureCode = alert.Code,
            });
            LogAlarm(profile.Id, job.Id, alert.Threshold);
        }

        Volatile.Write(ref _open, open);
        Interlocked.Increment(ref _passes);
        return open;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await EvaluateAsync(stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex) when (ex is PersistenceException or InvalidOperationException)
            {
                LogFailed(ex);
            }

            try
            {
                await Task.Delay(_tuning.AlarmRecheck, _time, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    [LoggerMessage(EventId = 7401, Level = LogLevel.Warning, Message = "Job {JobId} of {ServerId} has had no successful backup for longer than {Threshold}; the alarm was sent.")]
    private partial void LogAlarm(string serverId, string jobId, TimeSpan threshold);

    [LoggerMessage(EventId = 7402, Level = LogLevel.Error, Message = "Evaluating the job alarms failed")]
    private partial void LogFailed(Exception exception);
}
