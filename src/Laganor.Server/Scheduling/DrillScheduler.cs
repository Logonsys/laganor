using System.Collections.Concurrent;
using Laganor.Core.Configuration;
using Laganor.Core.Jobs;
using Laganor.Persistence;
using Laganor.Persistence.Profiles;
using Laganor.Persistence.Restores;
using Laganor.Server.Api;
using Laganor.Server.Restores;
using Microsoft.Extensions.Options;

namespace Laganor.Server.Scheduling;

public sealed partial class DrillScheduler : BackgroundService
{
    private readonly IServerProfileRepository _profiles;
    private readonly DrillRunner _runner;
    private readonly IOptionsMonitor<LaganorOptions> _options;
    private readonly SchedulerTuning _tuning;
    private readonly TimeProvider _time;
    private readonly ILogger<DrillScheduler> _logger;
    private readonly ConcurrentDictionary<string, DateTimeOffset> _baselines = new(StringComparer.Ordinal);
    private DateTimeOffset _started;
    private CancellationTokenSource _wake = new();

    public DrillScheduler(
        IServerProfileRepository profiles,
        DrillRunner runner,
        IOptionsMonitor<LaganorOptions> options,
        SchedulerTuning tuning,
        TimeProvider time,
        ILogger<DrillScheduler> logger)
    {
        _profiles = profiles;
        _runner = runner;
        _options = options;
        _tuning = tuning;
        _time = time;
        _logger = logger;
        _started = time.GetUtcNow();
    }

    public override void Dispose()
    {
        _wake.Dispose();
        base.Dispose();
    }

    public void PlanChanged(string sourceId)
    {
        _baselines[sourceId] = _time.GetUtcNow();
        Wake();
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

    public DateTimeOffset? NextRun(ServerProfile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);
        if (profile.Drill is not { Enabled: true } plan || !profile.Enabled)
        {
            return null;
        }

        var zone = JobScheduler.ZoneOf(_options.CurrentValue);
        var now = _time.GetUtcNow();
        var after = Baseline(profile.Id);
        var next = JobScheduleEvaluator.NextAfter(plan.Schedule, zone, after);
        return next is { } due && due <= now ? JobScheduleEvaluator.NextAfter(plan.Schedule, zone, now) ?? due : next;
    }

    public override Task StartAsync(CancellationToken cancellationToken)
    {
        _started = _time.GetUtcNow();
        return base.StartAsync(cancellationToken);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            var wake = Interlocked.Exchange(ref _wake, new CancellationTokenSource());
            wake.Dispose();
            var woken = _wake.Token;
            var delay = _tuning.IdleRecheck;
            try
            {
                delay = await StartDueAsync(stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (PersistenceException ex)
            {
                LogScanFailed(ex);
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
    }

    internal async Task<TimeSpan> StartDueAsync(CancellationToken cancellationToken)
    {
        var zone = JobScheduler.ZoneOf(_options.CurrentValue);
        var now = _time.GetUtcNow();
        var delay = _tuning.IdleRecheck;
        foreach (var stored in await _profiles.ListAsync(cancellationToken).ConfigureAwait(false))
        {
            var profile = stored.Profile;
            if (profile.Drill is not { Enabled: true } plan || !profile.Enabled)
            {
                continue;
            }

            var next = JobScheduleEvaluator.NextAfter(plan.Schedule, zone, Baseline(profile.Id));
            if (next is null)
            {
                continue;
            }

            if (next <= now)
            {
                _baselines[profile.Id] = now;
                if (profile.IsPaused(now))
                {
                    LogSkippedPaused(profile.Id);
                }
                else
                {
                    try
                    {
                        _runner.Start(profile, DrillTriggers.Schedule, DrillRunner.ScheduleActor, null);
                        LogStarted(profile.Id);
                    }
                    catch (ApiException ex)
                    {
                        LogNotStarted(profile.Id, ex.Code);
                    }
                }

                next = JobScheduleEvaluator.NextAfter(plan.Schedule, zone, now);
            }

            if (next is { } upcoming && upcoming - now < delay)
            {
                delay = upcoming - now;
            }
        }

        return delay < TimeSpan.Zero ? TimeSpan.Zero : delay;
    }

    private DateTimeOffset Baseline(string sourceId) => _baselines.TryGetValue(sourceId, out var at) ? at : _started;

    [LoggerMessage(EventId = 7611, Level = LogLevel.Information, Message = "Started the scheduled restore drill of source {SourceId}")]
    private partial void LogStarted(string sourceId);

    [LoggerMessage(EventId = 7612, Level = LogLevel.Warning, Message = "The scheduled restore drill of source {SourceId} did not start: {Code}")]
    private partial void LogNotStarted(string sourceId, string code);

    [LoggerMessage(EventId = 7613, Level = LogLevel.Information, Message = "Skipped the scheduled restore drill of source {SourceId} because the source is paused")]
    private partial void LogSkippedPaused(string sourceId);

    [LoggerMessage(EventId = 7614, Level = LogLevel.Error, Message = "The restore drill scheduler could not read the sources")]
    private partial void LogScanFailed(Exception exception);
}
