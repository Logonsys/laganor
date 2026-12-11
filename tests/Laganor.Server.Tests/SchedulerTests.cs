using System.Diagnostics;
using Laganor.Core.Backup;
using Laganor.Core.Configuration;
using Laganor.Core.Engines;
using Laganor.Core.Jobs;
using Laganor.Persistence.Audit;
using Laganor.Persistence.Jobs;
using Laganor.Persistence.Profiles;
using Laganor.Persistence.Settings;
using Laganor.Server.Scheduling;
using Xunit;

namespace Laganor.Server.Tests;

public sealed class SchedulerTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task TheScheduleFollowsJobsSourcesAndScheduleSettingsLive()
    {
        await using var factory = new LaganorFactory();
        (await factory.CompleteSetupAsync()).Dispose();
        var profiles = factory.Service<IServerProfileRepository>();
        var jobs = factory.Service<IBackupJobRepository>();
        var settings = factory.Service<ISettingsRepository>();
        var scheduler = factory.Service<JobScheduler>();

        await profiles.CreateAsync(Profile("erp", Job("nightly", "0 0 2 * * ?")), Ct);
        await profiles.CreateAsync(Profile("crm", Job("nightly", "0 0 4 * * ?"), Job("logs", null, ScheduleRepeat.EveryMinutes, 15, BackupKind.Log)), Ct);
        await profiles.CreateAsync(Profile("off", [Job("nightly", "0 0 4 * * ?")], enabled: false), Ct);
        var initial = await scheduler.DescribeAsync(Ct);

        Assert.Equal(["crm", "crm", "erp", "off"], initial.Select(j => j.ServerId));
        Assert.Null(initial.Single(j => j.ServerId == "off").NextFireUtc);
        Assert.All(initial.Where(j => j.ServerId != "off"), j => Assert.NotNull(j.NextFireUtc));
        Assert.Equal("0 0/15 * ? * *", initial.Single(j => j.JobId == "logs").Cron);

        var stored = (await jobs.GetAsync("erp", "nightly", Ct))!;
        var changed = stored.Job.Clone();
        changed.Schedule = JobSchedule.FromCron("0 30 1 * * ?");
        await jobs.UpdateAsync("erp", changed, stored.Version, Ct);
        Assert.Contains(await scheduler.DescribeAsync(Ct), j => j.ServerId == "erp" && j.Cron == "0 30 1 * * ?");

        var schedule = await settings.GetAsync(SettingsSections.Schedule, Ct);
        await settings.UpdateAsync(SettingsSections.Schedule, new ScheduleOptions { Enabled = false }, schedule.Version, Ct);
        Assert.All(await scheduler.DescribeAsync(Ct), j => Assert.Null(j.NextFireUtc));
    }

    [Fact]
    public async Task ADueStartRunsTheJobThroughTheOrchestratorAndAJobNeverRunsTwiceAtOnce()
    {
        await using var factory = new LaganorFactory();
        factory.Orchestrator.Hold = null;
        (await factory.CompleteSetupAsync()).Dispose();
        await factory.Service<IServerProfileRepository>().CreateAsync(Profile("erp", Job("often", null, ScheduleRepeat.EveryMinutes, 1)), Ct);
        var scheduler = factory.Service<JobScheduler>();
        await scheduler.TickAsync(Ct);

        factory.Time.Advance(TimeSpan.FromMinutes(1));
        await scheduler.TickAsync(Ct);
        await factory.Orchestrator.Started.Task.WaitAsync(TimeSpan.FromSeconds(15), Ct);
        factory.Time.Advance(TimeSpan.FromMinutes(1));
        await scheduler.TickAsync(Ct);
        await LaganorFactory.WaitForAsync(() => Task.FromResult(scheduler.RecentFires.Any(f => f.Decision == SchedulerDecision.SkippedRunning)));

        Assert.Equal(1, factory.Orchestrator.MaxConcurrent);
        Assert.Equal([("erp", (string?)"often", RunTrigger.Scheduled)], factory.Orchestrator.JobCalls);
        var operation = Assert.Single(factory.Service<Laganor.Server.Operations.OperationManager>().List(), o => !o.IsFinished);
        Assert.Equal("often", operation.Scope.JobId);
    }

    [Fact]
    public async Task AMissedStartRunsOnceOnlyForJobsThatAskForIt()
    {
        await using var factory = new LaganorFactory();
        factory.Orchestrator.Hold = TimeSpan.Zero;
        (await factory.CompleteSetupAsync()).Dispose();
        AlignBeforeTheHour(factory.Time);
        var catchUp = Job("catch-up", "0 0 * * * ?");
        catchUp.Rules.RunMissedStart = true;
        await factory.Service<IServerProfileRepository>().CreateAsync(Profile("erp", Job("skip", "0 0 * * * ?"), catchUp), Ct);
        var scheduler = factory.Service<JobScheduler>();
        await scheduler.TickAsync(Ct);

        factory.Time.Advance(TimeSpan.FromHours(3));
        await scheduler.TickAsync(Ct);
        await LaganorFactory.WaitForAsync(() => Task.FromResult(factory.Orchestrator.Runs == 1));

        var fires = scheduler.RecentFires;
        Assert.Contains(fires, f => f.JobId == "skip" && f.Decision == SchedulerDecision.SkippedMisfire);
        Assert.Single(fires, f => f.JobId == "catch-up" && f.Decision == SchedulerDecision.Missed);
        Assert.Equal([("erp", (string?)"catch-up", RunTrigger.Missed)], factory.Orchestrator.JobCalls);
    }

    [Fact]
    public async Task TheScheduleSurvivesARestartAndRunsAMissedStartOnce()
    {
        using var home = new TempHome();
        var catchUp = Job("catch-up", "0 0 * * * ?");
        catchUp.Rules.RunMissedStart = true;
        DateTimeOffset stoppedAt;
        await using (var first = new LaganorFactory(home))
        {
            first.Orchestrator.Hold = TimeSpan.Zero;
            (await first.CompleteSetupAsync()).Dispose();
            AlignBeforeTheHour(first.Time);
            await first.Service<IServerProfileRepository>().CreateAsync(Profile("erp", catchUp), Ct);
            var scheduler = first.Service<JobScheduler>();
            await scheduler.TickAsync(Ct);
            first.Time.Advance(TimeSpan.FromMinutes(1));
            await scheduler.TickAsync(Ct);
            await LaganorFactory.WaitForAsync(() => Task.FromResult(first.Orchestrator.Runs == 1));
            var states = await first.Service<IJobStateStore>().ListAsync(Ct);
            Assert.NotNull(Assert.Single(states).LastScheduledUtc);
            stoppedAt = first.Time.GetUtcNow();
        }

        await using var second = new LaganorFactory(home);
        second.Orchestrator.Hold = TimeSpan.Zero;
        second.Time.Advance(stoppedAt - second.Time.GetUtcNow() + TimeSpan.FromHours(5.5));
        var restarted = second.Service<JobScheduler>();
        await restarted.TickAsync(Ct);
        await LaganorFactory.WaitForAsync(() => Task.FromResult(second.Orchestrator.Runs == 1));
        await restarted.TickAsync(Ct);

        Assert.Equal([("erp", (string?)"catch-up", RunTrigger.Missed)], second.Orchestrator.JobCalls);
    }

    [Fact]
    public async Task APausedSourceSkipsItsStartsUntilThePauseEnds()
    {
        await using var factory = new LaganorFactory();
        factory.Orchestrator.Hold = TimeSpan.Zero;
        (await factory.CompleteSetupAsync()).Dispose();
        AlignBeforeTheHour(factory.Time);
        var profile = Profile("erp", Job("hourly", "0 0 * * * ?"));
        profile.PausedUntilUtc = factory.Time.GetUtcNow().AddHours(1);
        await factory.Service<IServerProfileRepository>().CreateAsync(profile, Ct);
        var scheduler = factory.Service<JobScheduler>();
        await scheduler.TickAsync(Ct);

        var next = (await scheduler.DescribeAsync(Ct)).Single().NextFireUtc!.Value;
        Assert.True(next > profile.PausedUntilUtc);
        factory.Time.Advance(TimeSpan.FromMinutes(1));
        await scheduler.TickAsync(Ct);
        await LaganorFactory.WaitForAsync(() => Task.FromResult(scheduler.RecentFires.Any(f => f.Decision == SchedulerDecision.SkippedPaused)));
        Assert.Equal(0, factory.Orchestrator.Runs);

        factory.Time.Advance(TimeSpan.FromHours(1));
        await scheduler.TickAsync(Ct);
        await LaganorFactory.WaitForAsync(() => Task.FromResult(factory.Orchestrator.Runs == 1));
    }

    [Fact]
    public async Task TheConcurrencyLimitPerSourceQueuesTheSecondJob()
    {
        await using var factory = new LaganorFactory();
        factory.Orchestrator.Hold = TimeSpan.FromMilliseconds(300);
        (await factory.CompleteSetupAsync()).Dispose();
        var settings = factory.Service<ISettingsRepository>();
        var schedule = await settings.GetAsync(SettingsSections.Schedule, Ct);
        await settings.UpdateAsync(SettingsSections.Schedule, new ScheduleOptions { MaxConcurrentRunsPerSource = 1 }, schedule.Version, Ct);
        var created = await factory.Service<IServerProfileRepository>().CreateAsync(Profile("erp", Job("a", "0 0 1 * * ?"), Job("b", "0 0 2 * * ?")), Ct);
        var runs = factory.Service<RunCoordinator>();

        var first = runs.Start(new JobRunStart { Server = created.Profile, Job = created.Profile.Jobs[0], Actor = AuditActor.System });
        var second = runs.Start(new JobRunStart { Server = created.Profile, Job = created.Profile.Jobs[1], Actor = AuditActor.System });
        await LaganorFactory.WaitForAsync(() => Task.FromResult(first.IsFinished && second.IsFinished));

        Assert.Equal(2, factory.Orchestrator.Runs);
        Assert.Equal(1, factory.Orchestrator.MaxConcurrent);
        var queued = new[] { first, second }.Count(o => o.EventsAfter(0).Any(e => e.Type == "state" && e.Data?["state"]?.GetValue<string>() == "queued"));
        Assert.Equal(1, queued);
    }

    [Fact]
    public async Task ShutdownWaitsForARunningBackupThenCancelsItAfterTheGracePeriod()
    {
        var factory = new LaganorFactory().With("Server:ShutdownGracePeriod", "00:00:01");
        factory.Orchestrator.Hold = null;
        (await factory.CompleteSetupAsync()).Dispose();
        var created = await factory.Service<IServerProfileRepository>().CreateAsync(Profile("erp", Job("nightly", "0 0 2 * * ?")), Ct);
        factory.Service<RunCoordinator>().Start(new JobRunStart { Server = created.Profile, Job = created.Profile.Jobs[0], Actor = AuditActor.System, Trigger = RunTrigger.Scheduled });
        await factory.Orchestrator.Started.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        Assert.Equal(["erp"], factory.Service<BackupRunTracker>().RunningServers);

        var stopwatch = Stopwatch.StartNew();
        await factory.DisposeAsync();
        stopwatch.Stop();

        Assert.True(factory.Orchestrator.ObservedCancellation);
        Assert.True(stopwatch.Elapsed >= TimeSpan.FromSeconds(0.9), $"stopped after {stopwatch.Elapsed}");
    }

    [Fact]
    public async Task ShutdownLetsABackupThatFinishesWithinTheGracePeriodComplete()
    {
        var factory = new LaganorFactory().With("Server:ShutdownGracePeriod", "00:00:10");
        factory.Orchestrator.Hold = TimeSpan.FromMilliseconds(700);
        (await factory.CompleteSetupAsync()).Dispose();
        var created = await factory.Service<IServerProfileRepository>().CreateAsync(Profile("erp", Job("nightly", "0 0 2 * * ?")), Ct);
        factory.Service<RunCoordinator>().Start(new JobRunStart { Server = created.Profile, Job = created.Profile.Jobs[0], Actor = AuditActor.System, Trigger = RunTrigger.Scheduled });
        await factory.Orchestrator.Started.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);

        await factory.DisposeAsync();

        Assert.False(factory.Orchestrator.ObservedCancellation);
        Assert.Equal(1, factory.Orchestrator.Runs);
    }

    private static void AlignBeforeTheHour(ManualTimeProvider time)
    {
        var now = time.GetUtcNow();
        var target = new DateTimeOffset(now.Year, now.Month, now.Day, now.Hour, 59, 30, TimeSpan.Zero);
        if (target <= now)
        {
            target = target.AddHours(1);
        }

        time.Advance(target - now);
    }

    internal static BackupJob Job(string id, string? cron, ScheduleRepeat repeat = ScheduleRepeat.Cron, int interval = 1, BackupKind kind = BackupKind.Full)
        => new()
        {
            Id = id,
            Name = id,
            Kind = kind,
            Schedule = repeat == ScheduleRepeat.Cron ? JobSchedule.FromCron(cron!) : new JobSchedule { Repeat = repeat, Interval = interval, At = TimeOnly.MinValue },
        };

    internal static ServerProfile Profile(string id, params BackupJob[] jobs) => Profile(id, jobs, enabled: true);

    private static ServerProfile Profile(string id, BackupJob[] jobs, bool enabled)
        => new()
        {
            Id = id,
            Name = $"Server {id}",
            Engine = "sqlserver",
            Enabled = enabled,
            Jobs = [.. jobs],
            Connection = new ConnectionOptions { Host = $"{id}.example", Port = 1433, UserName = "backup", PasswordSecretName = $"db-password-{id}", ConnectTimeoutSeconds = 15 },
        };
}
