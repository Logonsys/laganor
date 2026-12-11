using System.Net;
using System.Text.Json;
using Laganor.Core.Configuration;
using Laganor.Core.Jobs;
using Laganor.Notifications;
using Laganor.Persistence.Jobs;
using Laganor.Persistence.Profiles;
using Laganor.Persistence.Settings;
using Laganor.Server.Scheduling;
using Xunit;

namespace Laganor.Server.Tests;

public sealed class MissedBackupAlarmTests
{
    private static readonly string[] _alarmEvents = ["backup.missed", "backup.overdue"];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static object Hook(HookReceiver receiver) => new
    {
        name = "Operations",
        kind = "webhook",
        language = "en",
        events = _alarmEvents,
        settings = new { allowHttp = true },
        secrets = new { url = receiver.Address },
    };

    private static void AlignBeforeTheHour(ManualTimeProvider time)
    {
        var now = time.GetUtcNow();
        var target = new DateTimeOffset(now.Year, now.Month, now.Day, now.Hour, 59, 30, TimeSpan.Zero);
        time.Advance((target <= now ? target.AddHours(1) : target) - now);
    }

    private static async Task ChangeJobAsync(JobWorld world, object change)
    {
        using var current = await world.Admin.GetAsync("/api/v1/sources/erp/jobs/full");
        using var updated = await world.Admin.PutAsync("/api/v1/sources/erp/jobs/full", change, current.ETag());
        Assert.True(updated.StatusCode == HttpStatusCode.OK, (await updated.Body()).ToString());
    }

    private static async Task CreateChannelAsync(JobWorld world, HookReceiver receiver)
    {
        using var created = await world.Admin.PostAsync("/api/v1/notification-channels", Hook(receiver));
        Assert.True(created.StatusCode == HttpStatusCode.Created, (await created.Body()).ToString());
    }

    private static Task IdleAsync(JobWorld world) => world.Factory.Service<NotificationDispatcher>().WhenIdleAsync();

    [Fact]
    public async Task AStartMissedWhileTheServiceWasDownIsReportedOnTheJobTheOverviewAndTheChannelsUntilABackupSucceeds()
    {
        await using var world = await JobWorld.CreateAsync();
        await using var receiver = await HookReceiver.StartAsync();
        await CreateChannelAsync(world, receiver);
        AlignBeforeTheHour(world.Factory.Time);
        using (var early = await world.Factory.SignInAsync("admin", TestPasswords.Admin))
        {
            using var current = await early.GetAsync("/api/v1/sources/erp/jobs/full");
            using var updated = await early.PutAsync("/api/v1/sources/erp/jobs/full", new { schedule = new { repeat = "cron", cron = "0 0 * * * ?" } }, current.ETag());
            Assert.True(updated.StatusCode == HttpStatusCode.OK, (await updated.Body()).ToString());
        }

        var scheduler = world.Factory.Service<JobScheduler>();
        await scheduler.TickAsync(Ct);
        var due = scheduler.NextDue()!.Value;

        world.Factory.Time.Advance(TimeSpan.FromHours(3));
        await scheduler.TickAsync(Ct);
        await LaganorFactory.WaitForAsync(() => Task.FromResult(scheduler.RecentFires.Any(f => f.Decision == SchedulerDecision.SkippedMisfire)));
        await IdleAsync(world);
        using var session = await world.Factory.SignInAsync("admin", TestPasswords.Admin);

        var job = await session.JsonAsync("/api/v1/sources/erp/jobs/full");
        var missed = job.GetProperty("missedStart");
        Assert.Equal("job.start-too-late", missed.GetProperty("code").GetString());
        Assert.Contains("missed starts", missed.GetProperty("message").GetString(), StringComparison.Ordinal);
        Assert.False(string.IsNullOrEmpty(missed.GetProperty("fix").GetString()));
        Assert.True(missed.GetProperty("scheduledUtc").GetDateTimeOffset() >= due);
        var overview = await session.JsonAsync("/api/v1/overview");
        Assert.Contains(
            overview.GetProperty("warnings").EnumerateArray(),
            w => w.GetProperty("code").GetString() == "overview.job-start-missed" && w.GetProperty("subject").GetString() == "erp/full");
        Assert.Equal(["backup.missed"], receiver.Events);
        var body = receiver.Received.Single().Body;
        Assert.Equal("erp", body.GetProperty("source").GetProperty("id").GetString());
        Assert.Equal("job.start-too-late", body.GetProperty("failureCode").GetString());
        Assert.True(body.TryGetProperty("scheduledUtc", out _));

        var finished = await world.RunJobAsync("full", session);
        Assert.True(finished.GetProperty("state").GetString() == "succeeded", finished.ToString());

        Assert.False((await session.JsonAsync("/api/v1/sources/erp/jobs/full")).TryGetProperty("missedStart", out _));
        Assert.DoesNotContain(
            (await session.JsonAsync("/api/v1/overview")).GetProperty("warnings").EnumerateArray(),
            w => w.GetProperty("code").GetString() == "overview.job-start-missed");
    }

    [Fact]
    public async Task TheSkippedStartSurvivesARestartOfTheService()
    {
        using var home = new TempHome();
        DateTimeOffset stoppedAt;
        await using (var first = new LaganorFactory(home))
        {
            first.Orchestrator.Hold = TimeSpan.Zero;
            (await first.CompleteSetupAsync()).Dispose();
            AlignBeforeTheHour(first.Time);
            await first.Service<IServerProfileRepository>().CreateAsync(SchedulerTests.Profile("erp", SchedulerTests.Job("hourly", "0 0 * * * ?")), Ct);
            var scheduler = first.Service<JobScheduler>();
            await scheduler.TickAsync(Ct);
            first.Time.Advance(TimeSpan.FromMinutes(1));
            await scheduler.TickAsync(Ct);
            await LaganorFactory.WaitForAsync(() => Task.FromResult(first.Orchestrator.Runs == 1));
            stoppedAt = first.Time.GetUtcNow();
        }

        await using var second = new LaganorFactory(home);
        second.Orchestrator.Hold = TimeSpan.Zero;
        second.Time.Advance(stoppedAt - second.Time.GetUtcNow() + TimeSpan.FromHours(5.5));
        var restarted = second.Service<JobScheduler>();
        await restarted.TickAsync(Ct);
        await LaganorFactory.WaitForAsync(() => Task.FromResult(restarted.RecentFires.Any(f => f.Decision == SchedulerDecision.SkippedMisfire)));

        var state = Assert.Single(await second.Service<IJobStateStore>().ListAsync(Ct));
        Assert.Equal(JobAlerts.StartTooLate, state.LastSkipReason);
        Assert.NotNull(state.LastSkippedUtc);
        Assert.Equal(0, second.Orchestrator.Runs);
    }

    [Fact]
    public async Task AJobWithoutASuccessWithinItsThresholdSendsOneAlarmUntilItSucceedsAgain()
    {
        await using var world = await JobWorld.CreateAsync();
        await using var receiver = await HookReceiver.StartAsync();
        await CreateChannelAsync(world, receiver);
        await ChangeJobAsync(world, new { alertAfterMinutes = 60 });
        var watcher = world.Factory.Service<JobAlarmWatcher>();

        Assert.Equal(0, await watcher.EvaluateAsync(Ct));
        world.Factory.Time.Advance(TimeSpan.FromMinutes(61));
        Assert.Equal(1, await watcher.EvaluateAsync(Ct));
        world.Factory.Time.Advance(TimeSpan.FromMinutes(30));
        Assert.Equal(1, await watcher.EvaluateAsync(Ct));
        await IdleAsync(world);

        Assert.Equal(["backup.overdue"], receiver.Events);
        var body = receiver.Received.Single().Body;
        Assert.Equal("job.no-recent-success", body.GetProperty("failureCode").GetString());
        Assert.Equal(3600, body.GetProperty("thresholdSeconds").GetDouble());
        Assert.False(body.TryGetProperty("lastSuccessUtc", out _));
        Assert.Equal("critical", body.GetProperty("severity").GetString());

        using var session = await world.Factory.SignInAsync("admin", TestPasswords.Admin);
        var finished = await world.RunJobAsync("full", session);
        Assert.True(finished.GetProperty("state").GetString() == "succeeded", finished.ToString());
        Assert.Equal(0, await watcher.EvaluateAsync(Ct));
        Assert.Null(Assert.Single(await world.Factory.Service<IJobStateStore>().ListAsync(Ct)).AlertedUtc);

        world.Factory.Time.Advance(TimeSpan.FromMinutes(61));
        Assert.Equal(1, await watcher.EvaluateAsync(Ct));
        await IdleAsync(world);
        Assert.Equal(["backup.overdue", "backup.overdue"], receiver.Events);
        Assert.True(receiver.Received.Last().Body.TryGetProperty("lastSuccessUtc", out _));
    }

    [Fact]
    public async Task AfterARestartTheHeartbeatIsWithheldFromTheFirstBeatWhenAnAlarmIsAlreadyOpen()
    {
        using var home = new TempHome();
        await using var receiver = await HookReceiver.StartAsync();
        DateTimeOffset stoppedAt;
        int sent;
        await using (var first = new LaganorFactory(home))
        {
            (await first.CompleteSetupAsync()).Dispose();
            var job = SchedulerTests.Job("nightly", "0 0 2 * * ?");
            job.AlertAfter = TimeSpan.FromMinutes(30);
            await first.Service<IServerProfileRepository>().CreateAsync(SchedulerTests.Profile("erp", job), Ct);
            first.Service<Laganor.Core.Secrets.ISecretStore>().SetString(HeartbeatOptions.AddressSecretName, receiver.BeatAddress);
            var settings = first.Service<ISettingsRepository>();
            var current = await settings.GetAsync(SettingsSections.Heartbeat, Ct);
            await settings.UpdateAsync(SettingsSections.Heartbeat, new HeartbeatOptions { Enabled = true, AllowHttp = true, WithholdOnAlarm = true }, current.Version, Ct);
            await LaganorFactory.WaitForAsync(() => Task.FromResult(first.Service<HeartbeatService>().GetStatus().State == HeartbeatStates.Sent));
            sent = receiver.Beats;
            stoppedAt = first.Time.GetUtcNow();
        }

        await using var second = new LaganorFactory(home);
        second.Time.Advance(stoppedAt - second.Time.GetUtcNow() + TimeSpan.FromHours(1));
        var heartbeat = second.Service<HeartbeatService>();
        await LaganorFactory.WaitForAsync(() => Task.FromResult(heartbeat.CompletedBeats > 0));

        Assert.Equal((HeartbeatStates.Withheld, (int?)1), (heartbeat.GetStatus().State, heartbeat.GetStatus().OpenAlarms));
        Assert.Equal(sent, receiver.Beats);
    }

    [Fact]
    public async Task TheHeartbeatIsSentToTheStoredAddressAndIsWithheldWhileAnAlarmIsOpen()
    {
        await using var world = await JobWorld.CreateAsync();
        await using var receiver = await HookReceiver.StartAsync();
        var heartbeat = world.Factory.Service<HeartbeatService>();

        var initial = await world.Admin.JsonAsync("/api/v1/system/heartbeat");
        Assert.Equal(("disabled", false), (initial.GetProperty("state").GetString(), initial.GetProperty("addressSet").GetBoolean()));
        using (var insecure = await world.Admin.PutAsync("/api/v1/system/heartbeat/address", new { address = receiver.BeatAddress }, null))
        {
            Assert.Equal(HttpStatusCode.BadRequest, insecure.StatusCode);
            Assert.Contains("notify.insecure-address", (await insecure.Body()).ToString(), StringComparison.Ordinal);
        }

        using (var settings = await world.Admin.GetAsync("/api/v1/settings/heartbeat"))
        {
            using var enabled = await world.Admin.PutAsync(
                "/api/v1/settings/heartbeat",
                new { enabled = true, intervalMinutes = 5, allowHttp = true, withholdOnAlarm = true },
                settings.ETag());
            Assert.True(enabled.StatusCode == HttpStatusCode.OK, (await enabled.Body()).ToString());
        }

        Assert.Equal("not-configured", (await world.Admin.JsonAsync("/api/v1/system/heartbeat")).GetProperty("state").GetString());
        using (var stored = await world.Admin.PutAsync("/api/v1/system/heartbeat/address", new { address = receiver.BeatAddress }, null))
        {
            var body = await stored.Body();
            Assert.True(stored.StatusCode == HttpStatusCode.OK, body.ToString());
            Assert.Equal("127.0.0.1", body.GetProperty("addressHost").GetString());
            Assert.DoesNotContain("receiver-secret-path", body.ToString(), StringComparison.Ordinal);
        }

        await LaganorFactory.WaitForAsync(() => Task.FromResult(receiver.Beats >= 1));
        await LaganorFactory.WaitForAsync(() => Task.FromResult(heartbeat.GetStatus().State == HeartbeatStates.Sent));
        var before = receiver.Beats;
        heartbeat.Wake();
        await LaganorFactory.WaitForAsync(() => Task.FromResult(receiver.Beats > before));

        receiver.Status = 503;
        using (var failed = await world.Admin.PostAsync("/api/v1/system/heartbeat/test"))
        {
            var body = await failed.Body();
            Assert.Equal(("failed", "notify.rejected"), (body.GetProperty("state").GetString(), body.GetProperty("errorCode").GetString()));
            Assert.False(string.IsNullOrEmpty(body.GetProperty("message").GetString()));
        }

        Assert.Contains(
            (await world.Admin.JsonAsync("/api/v1/overview")).GetProperty("warnings").EnumerateArray(),
            w => w.GetProperty("code").GetString() == "overview.heartbeat-failed");

        receiver.Status = 200;
        await ChangeJobAsync(world, new { alertAfterMinutes = 1 });
        world.Factory.Time.Advance(TimeSpan.FromMinutes(2));
        Assert.Equal(1, await world.Factory.Service<JobAlarmWatcher>().EvaluateAsync(Ct));
        heartbeat.Wake();
        await LaganorFactory.WaitForAsync(() => Task.FromResult(heartbeat.GetStatus().State == HeartbeatStates.Withheld));
        var held = receiver.Beats;
        using var session = await world.Factory.SignInAsync("admin", TestPasswords.Admin);
        var status = await session.JsonAsync("/api/v1/system/heartbeat");
        Assert.Equal(("withheld", 1), (status.GetProperty("state").GetString(), status.GetProperty("openAlarms").GetInt32()));

        using (var cleared = await session.DeleteAsync("/api/v1/system/heartbeat/address"))
        {
            Assert.Equal("not-configured", (await cleared.Body()).GetProperty("state").GetString());
        }

        Assert.Equal(held, receiver.Beats);
        var audit = await world.Factory.AuditAsync();
        Assert.Contains(audit, a => a.Action == "heartbeat.address-set");
        Assert.Contains(audit, a => a.Action == "heartbeat.address-cleared");
        Assert.Contains(audit, a => a.Action == "heartbeat.tested" && a.Outcome == Laganor.Persistence.Audit.AuditOutcome.Failure);
        Assert.DoesNotContain(audit, a => JsonSerializer.Serialize(a).Contains("receiver-secret-path", StringComparison.Ordinal));
    }
}
