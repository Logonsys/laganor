using System.Net;
using System.Text.Json;
using Laganor.Core.Engines;
using Laganor.Core.Tests.Fakes;
using Laganor.Persistence.Audit;
using Laganor.Storage.Contract;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Laganor.Server.Tests;

internal sealed class JobWorld : IAsyncDisposable
{
    private JobWorld(LaganorFactory factory, FakeEngine engine, FakeEngine plain, ApiSession admin)
    {
        Factory = factory;
        Engine = engine;
        Plain = plain;
        Admin = admin;
    }

    public LaganorFactory Factory { get; }

    public FakeEngine Engine { get; }

    public FakeEngine Plain { get; }

    public ApiSession Admin { get; }

    public static async Task<JobWorld> CreateAsync()
    {
        var engine = FakeEngine.Chained();
        engine.Databases.Add(FakeEngine.User("Sales"));
        engine.Databases.Add(FakeEngine.Simple("Temp"));
        var plain = FakeEngine.ServerWrites();
        plain.Databases.Add(FakeEngine.User("Sales"));
        var factory = new LaganorFactory().WithRealOrchestrator();
        var storage = new InMemoryStorageProvider(factory.Time);
        factory.WithServices(services =>
        {
            services.AddSingleton<IDatabaseEngine>(engine);
            services.AddSingleton<IDatabaseEngine>(plain);
            services.AddSingleton<IDatabaseEngine>(FakeEngine.LogicalDump());
            services.AddSingleton<Laganor.Core.Storage.IStorageProvider>(storage);
        });
        var admin = await factory.CompleteSetupAsync();
        var world = new JobWorld(factory, engine, plain, admin);
        using (var key = await admin.PostAsync("/api/v1/keys/rotate"))
        {
            Assert.Equal(HttpStatusCode.Created, key.StatusCode);
        }

        using (var target = await admin.PostAsync("/api/v1/storage-targets", new
        {
            id = "vault",
            name = "Vault",
            kind = InMemoryStorageProvider.ProviderKind,
            settings = new Dictionary<string, object> { [InMemoryStorageProvider.BucketSetting] = "vault" },
            retry = new { maxAttempts = 1, initialDelaySeconds = 0, maxDelaySeconds = 0 },
        }))
        {
            Assert.Equal(HttpStatusCode.Created, target.StatusCode);
        }

        await world.CreateSourceAsync("erp", FakeChain.EngineId);
        return world;
    }

    public async Task CreateSourceAsync(string id, string engine, string? cron = null)
    {
        using var response = await Admin.PostAsync("/api/v1/sources", new
        {
            id,
            name = "Source " + id,
            engine,
            connection = new { host = "db.example", port = 5000, userName = "backup" },
            password = "source-password-for-tests-7",
            cron,
        });
        Assert.True(response.StatusCode == HttpStatusCode.Created, (await response.Body()).ToString());
    }

    public async Task<JsonElement> CreateJobAsync(object job, string source = "erp")
    {
        using var response = await Admin.PostAsync($"/api/v1/sources/{source}/jobs", job);
        var body = await response.Body();
        Assert.True(response.StatusCode == HttpStatusCode.Created, body.ToString());
        return body;
    }

    public async Task<JsonElement> RunJobAsync(string jobId, ApiSession? session = null)
    {
        using var response = await (session ?? Admin).PostAsync($"/api/v1/sources/erp/jobs/{jobId}/runs", new { });
        var started = await response.Body();
        Assert.True(response.StatusCode == HttpStatusCode.Accepted, started.ToString());
        JsonElement finished = default;
        await LaganorFactory.WaitForAsync(async () =>
        {
            finished = await (session ?? Admin).JsonAsync("/api/v1/operations/" + started.GetProperty("id").GetString());
            return finished.GetProperty("state").GetString() != "running";
        });
        return finished;
    }

    public async ValueTask DisposeAsync()
    {
        Admin.Dispose();
        await Factory.DisposeAsync();
    }
}

public sealed class JobApiTests
{
    private static readonly string[] _everyDay = ["monday", "tuesday", "wednesday", "thursday", "friday", "saturday", "sunday"];
    private static readonly string[] _mondayOnly = ["monday"];

    private static object LogJob(string name = "Log every 15 minutes") => new
    {
        name,
        kind = "log",
        schedule = new { repeat = "every-minutes", interval = 15, at = "00:00" },
        scope = new { mode = "eligible" },
        rules = new { fullWhenChainBroken = true },
    };

    [Fact]
    public async Task JobsHaveTheFullLifecycleWithConcurrencyAndAudit()
    {
        await using var world = await JobWorld.CreateAsync();

        var list = await world.Admin.JsonAsync("/api/v1/sources/erp/jobs");
        var implicitJob = list.GetProperty("jobs")[0];
        Assert.Equal("full", implicitJob.GetProperty("id").GetString());
        Assert.Equal("0 0 3 * * ?", implicitJob.GetProperty("schedule").GetProperty("cron").GetString());
        Assert.Equal("UTC", list.GetProperty("timeZone").GetString());

        var created = await world.CreateJobAsync(new
        {
            name = "Six-hourly differential",
            kind = "differential",
            schedule = new { repeat = "every-hours", interval = 6, at = "00:00" },
            parallelism = 2,
            retry = new { attempts = 3, delayMinutes = 10 },
            stopAfterMinutes = 360,
            alertAfterMinutes = 1560,
            targets = new[] { new { targetId = "vault", enabled = true, retention = new { keepDaily = 7, keepWeekly = 5, keepMonthly = 12 } } },
        });
        Assert.Equal("six-hourly-differential", created.GetProperty("id").GetString());
        Assert.Equal("0 0 0/6 ? * *", created.GetProperty("schedule").GetProperty("canonical").GetString());
        Assert.Equal(12, created.GetProperty("targets")[0].GetProperty("retention").GetProperty("keepMonthly").GetInt32());
        Assert.Equal("Vault", created.GetProperty("storedIn")[0].GetProperty("name").GetString());
        Assert.NotNull(created.GetProperty("nextRunUtc").GetString());

        using var get = await world.Admin.GetAsync("/api/v1/sources/erp/jobs/six-hourly-differential");
        var etag = get.ETag();
        Assert.Equal("\"1\"", etag);
        using (var noIfMatch = await world.Admin.PutAsync("/api/v1/sources/erp/jobs/six-hourly-differential", new { parallelism = 4 }, null))
        {
            Assert.Equal(HttpStatusCode.PreconditionRequired, noIfMatch.StatusCode);
        }

        using var updated = await world.Admin.PutAsync("/api/v1/sources/erp/jobs/six-hourly-differential", new { parallelism = 4, clearStopAfter = true }, etag);
        var updatedBody = await updated.Body();
        Assert.Equal(HttpStatusCode.OK, updated.StatusCode);
        Assert.Equal(4, updatedBody.GetProperty("parallelism").GetInt32());
        Assert.False(updatedBody.TryGetProperty("stopAfterMinutes", out _));
        Assert.Equal(1560, updatedBody.GetProperty("alertAfterMinutes").GetInt32());
        using (var stale = await world.Admin.PutAsync("/api/v1/sources/erp/jobs/six-hourly-differential", new { parallelism = 1 }, etag))
        {
            Assert.Equal(HttpStatusCode.PreconditionFailed, stale.StatusCode);
        }

        using var disabled = await world.Admin.PostAsync("/api/v1/sources/erp/jobs/six-hourly-differential/disable", null, updated.ETag());
        Assert.False((await disabled.Body()).GetProperty("enabled").GetBoolean());
        using var enabled = await world.Admin.PostAsync("/api/v1/sources/erp/jobs/six-hourly-differential/enable", null, disabled.ETag());
        using var deleted = await world.Admin.DeleteAsync("/api/v1/sources/erp/jobs/six-hourly-differential", enabled.ETag());
        Assert.Equal(HttpStatusCode.NoContent, deleted.StatusCode);
        using var gone = await world.Admin.GetAsync("/api/v1/sources/erp/jobs/six-hourly-differential");
        Assert.Equal(HttpStatusCode.NotFound, gone.StatusCode);

        var audit = await world.Factory.AuditAsync();
        foreach (var action in new[] { "job.created", "job.updated", "job.disabled", "job.enabled", "job.deleted" })
        {
            Assert.Contains(audit, a => a.Action == action && a.TargetId == "erp/six-hourly-differential" && a.Outcome == AuditOutcome.Success);
        }

        Assert.Contains(audit, a => a.Action == "job.updated" && a.Outcome == AuditOutcome.Failure);
    }

    [Fact]
    public async Task InvalidJobsAreRefusedWithFieldCodes()
    {
        await using var world = await JobWorld.CreateAsync();
        await world.CreateSourceAsync("plain", FakeEngine.ServerWritesId);

        using var copyOnlyLog = await world.Admin.PostAsync("/api/v1/sources/erp/jobs", new { name = "x", kind = "log", rules = new { copyOnly = true }, targets = new[] { new { targetId = "nowhere" } } });
        var body = await copyOnlyLog.Body();
        Assert.Equal(HttpStatusCode.BadRequest, copyOnlyLog.StatusCode);
        var errors = body.GetProperty("errors").EnumerateArray().Select(e => (e.GetProperty("field").GetString(), e.GetProperty("code").GetString())).ToList();
        Assert.Contains(("rules.copyOnly", "job.copy-only-full-only"), errors);
        Assert.Contains(("targets[0].targetId", "job.target-unknown"), errors);

        using var badCron = await world.Admin.PostAsync("/api/v1/sources/erp/jobs", new { name = "y", kind = "full", schedule = new { repeat = "cron", cron = "every night" } });
        Assert.Contains("schedule.cron", (await badCron.Body()).ToString(), StringComparison.Ordinal);

        using var unsupported = await world.Admin.PostAsync("/api/v1/sources/plain/jobs", new { name = "z", kind = "differential" });
        Assert.Equal(HttpStatusCode.BadRequest, unsupported.StatusCode);
        Assert.Contains("job.kind-unsupported", (await unsupported.Body()).ToString(), StringComparison.Ordinal);

        using var duplicate = await world.Admin.PostAsync("/api/v1/sources/erp/jobs", new { name = "Full backup", kind = "full" });
        Assert.Equal(HttpStatusCode.Conflict, duplicate.StatusCode);
    }

    private static readonly string[] _monday = ["monday"];
    private static readonly string[] _fourTimes = ["22:00", "08:00", "12:00", "16:00"];
    private static readonly string[] _badTimes = ["08:00", "8 pm", "08:00"];

    [Fact]
    public async Task AJobStartsAtSeveralTimesOfTheChosenDays()
    {
        await using var world = await JobWorld.CreateAsync();

        var created = await world.CreateJobAsync(new { name = "Four a day", kind = "full", schedule = new { repeat = "on-days", days = _everyDay, times = _fourTimes } });
        var schedule = created.GetProperty("schedule");
        Assert.Equal(["08:00", "12:00", "16:00", "22:00"], schedule.GetProperty("times").EnumerateArray().Select(t => t.GetString()));
        Assert.Equal("08:00", schedule.GetProperty("at").GetString());
        Assert.Equal("0 0 8,12,16,22 ? * *", schedule.GetProperty("canonical").GetString());

        using var get = await world.Admin.GetAsync("/api/v1/sources/erp/jobs/four-a-day");
        using var single = await world.Admin.PutAsync("/api/v1/sources/erp/jobs/four-a-day", new { schedule = new { repeat = "on-days", days = _monday, at = "09:30" } }, get.ETag());
        var changed = (await single.Body()).GetProperty("schedule");
        Assert.Equal(["09:30"], changed.GetProperty("times").EnumerateArray().Select(t => t.GetString()));

        using var invalid = await world.Admin.PostAsync("/api/v1/sources/erp/jobs", new { name = "Bad times", kind = "full", schedule = new { repeat = "on-days", days = _monday, times = _badTimes } });
        var errors = (await invalid.Body()).GetProperty("errors").EnumerateArray().Select(e => e.GetProperty("field").GetString()).ToList();
        Assert.Contains("schedule.times[1]", errors);
        Assert.Contains("schedule.times", errors);
    }

    [Fact]
    public async Task AJobCanCoverTheWholeServerWhereTheEngineBacksItUpAsOne()
    {
        await using var world = await JobWorld.CreateAsync();
        await world.CreateSourceAsync("cluster", FakeEngine.LogicalDumpId);

        using var options = await world.Admin.GetAsync("/api/v1/sources/cluster/job-options");
        var full = (await options.Body()).GetProperty("kinds").EnumerateArray().Single(k => k.GetProperty("kind").GetString() == "full");
        Assert.Equal(["database", "instance"], full.GetProperty("units").EnumerateArray().Select(u => u.GetString()));

        using var created = await world.Admin.PostAsync("/api/v1/sources/cluster/jobs", new { name = "Whole server", kind = "full", unit = "instance" });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        Assert.Equal("instance", (await created.Body()).GetProperty("unit").GetString());

        using var plain = await world.Admin.PostAsync("/api/v1/sources/cluster/jobs", new { name = "Each database", kind = "full" });
        Assert.Equal("database", (await plain.Body()).GetProperty("unit").GetString());

        using var log = await world.Admin.PostAsync("/api/v1/sources/cluster/jobs", new { name = "Logs", kind = "log", unit = "instance" });
        Assert.Equal(HttpStatusCode.BadRequest, log.StatusCode);
        Assert.Contains("job.kind-unsupported", (await log.Body()).ToString(), StringComparison.Ordinal);

        using var globals = await world.Admin.PostAsync("/api/v1/sources/cluster/jobs", new { name = "Globals", kind = "full", unit = "globals" });
        Assert.Equal(HttpStatusCode.BadRequest, globals.StatusCode);
        Assert.Contains("job.unit-unsupported", (await globals.Body()).ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task JobOptionsTellWhichKindsASourceCanUseAndWhyNot()
    {
        await using var world = await JobWorld.CreateAsync();
        await world.CreateSourceAsync("plain", FakeEngine.ServerWritesId);

        var chained = await world.Admin.JsonAsync("/api/v1/sources/erp/job-options");
        var plain = await world.Admin.JsonAsync("/api/v1/sources/plain/job-options");

        var log = chained.GetProperty("kinds").EnumerateArray().Single(k => k.GetProperty("kind").GetString() == "log");
        Assert.True(log.GetProperty("supported").GetBoolean());
        Assert.Equal(1, log.GetProperty("eligibility").GetProperty("eligibleCount").GetInt32());
        Assert.Equal(2, log.GetProperty("eligibility").GetProperty("totalCount").GetInt32());
        Assert.False(string.IsNullOrWhiteSpace(log.GetProperty("meaning").GetString()));
        Assert.True(chained.GetProperty("supportsCopyOnly").GetBoolean());
        var temp = chained.GetProperty("units").EnumerateArray().Single(u => u.GetProperty("name").GetString() == "Temp");
        Assert.Equal(FakeChain.SimpleCode, temp.GetProperty("ineligible")[0].GetProperty("reason").GetProperty("code").GetString());
        var plainDifferential = plain.GetProperty("kinds").EnumerateArray().Single(k => k.GetProperty("kind").GetString() == "differential");
        Assert.False(plainDifferential.GetProperty("supported").GetBoolean());
        Assert.Equal(EngineErrorCodes.BackupKindNotDeclared, plainDifferential.GetProperty("reason").GetProperty("code").GetString());
    }

    [Fact]
    public async Task RunningAJobNowTakesAFullFirstThenALogAndTheChainCanBeRestored()
    {
        await using var world = await JobWorld.CreateAsync();
        var logs = await world.CreateJobAsync(new
        {
            name = "Log every 15 minutes",
            kind = "log",
            enabled = false,
            schedule = new { repeat = "every-minutes", interval = 15, at = "00:00" },
            scope = new { mode = "eligible" },
        });
        var jobId = logs.GetProperty("id").GetString()!;
        await LaganorFactory.CreateUserAsync(world.Admin, "operator", Laganor.Core.Identity.UserRole.Operator);
        using var operatorSession = await world.Factory.SignInAsync("operator", TestPasswords.Other);

        var first = await world.RunJobAsync(jobId, operatorSession);
        var afterFirst = (await world.Admin.JsonAsync($"/api/v1/sources/erp/jobs/{jobId}")).GetProperty("lastRun");
        Assert.Equal(1, afterFirst.GetProperty("fullInstead").GetInt32());
        Assert.Equal("core.chain-no-base", afterFirst.GetProperty("chainReason").GetProperty("code").GetString());
        Assert.False(string.IsNullOrWhiteSpace(afterFirst.GetProperty("chainReason").GetProperty("message").GetString()));
        world.Factory.Time.Advance(TimeSpan.FromMinutes(15));
        var second = await world.RunJobAsync(jobId, operatorSession);

        Assert.Equal("succeeded", first.GetProperty("state").GetString());
        Assert.Equal(jobId, first.GetProperty("jobId").GetString());
        Assert.Equal("Log every 15 minutes", first.GetProperty("jobName").GetString());
        var firstUnit = first.GetProperty("result").GetProperty("units")[0];
        Assert.Equal("full", firstUnit.GetProperty("backupKind").GetString());
        Assert.Equal("core.chain-no-base", firstUnit.GetProperty("chain").GetProperty("code").GetString());
        Assert.Equal("log", second.GetProperty("result").GetProperty("units")[0].GetProperty("backupKind").GetString());
        Assert.Equal("log", second.GetProperty("result").GetProperty("jobKind").GetString());

        var runs = await world.Admin.JsonAsync("/api/v1/runs?sourceId=erp");
        Assert.All(runs.GetProperty("items").EnumerateArray(), r => Assert.Equal(jobId, r.GetProperty("jobId").GetString()));
        Assert.Equal(2, (await world.Admin.JsonAsync($"/api/v1/runs?jobId={jobId}")).GetProperty("items").GetArrayLength());
        Assert.Equal(0, (await world.Admin.JsonAsync("/api/v1/runs?jobId=full")).GetProperty("items").GetArrayLength());

        var job = await world.Admin.JsonAsync($"/api/v1/sources/erp/jobs/{jobId}");
        Assert.Equal("succeeded", job.GetProperty("lastRun").GetProperty("outcome").GetString());
        Assert.Equal(1, job.GetProperty("lastRun").GetProperty("total").GetInt32());
        Assert.Equal(0, job.GetProperty("lastRun").GetProperty("fullInstead").GetInt32());
        Assert.False(job.GetProperty("lastRun").TryGetProperty("chainReason", out var reason) && reason.ValueKind != JsonValueKind.Null);

        var chains = await world.Admin.JsonAsync("/api/v1/sources/erp/chains");
        Assert.True(chains.GetProperty("chainsSupported").GetBoolean());
        var sales = chains.GetProperty("units").EnumerateArray().Single(u => u.GetProperty("unit").GetString() == "Sales");
        Assert.True(sales.GetProperty("intact").GetBoolean());
        Assert.Equal("log", sales.GetProperty("members")[0].GetProperty("kind").GetString());
        Assert.True(sales.GetProperty("targets")[0].GetProperty("complete").GetBoolean());

        var plan = await world.Admin.JsonAsync("/api/v1/sources/erp/chains/Sales/restore-plan");
        Assert.Equal(["full", "log"], plan.GetProperty("steps").EnumerateArray().Select(s => s.GetProperty("kind").GetString()));
        Assert.Equal("vault", plan.GetProperty("steps")[0].GetProperty("targetId").GetString());
        Assert.Equal(1, plan.GetProperty("logs").GetInt32());
        using var unknown = await world.Admin.GetAsync("/api/v1/sources/erp/chains/Nope/restore-plan");
        Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
    }

    [Fact]
    public async Task ABrokenChainWithoutTheFullFirstRuleEndsFailedWithTheReason()
    {
        await using var world = await JobWorld.CreateAsync();
        await world.CreateJobAsync(new { name = "Strict logs", kind = "log", scope = new { mode = "eligible" }, rules = new { fullWhenChainBroken = false } });

        var finished = await world.RunJobAsync("strict-logs");

        Assert.Equal("failed", finished.GetProperty("state").GetString());
        var unit = finished.GetProperty("result").GetProperty("units")[0];
        Assert.Equal("core.chain-broken", unit.GetProperty("errorCode").GetString());
        Assert.Equal("core.chain-no-base", unit.GetProperty("chain").GetProperty("code").GetString());
        Assert.Equal("Sales", unit.GetProperty("unit").GetString());
    }

    [Fact]
    public async Task TheSchedulePlanIsComputedForSavedAndForUnsavedJobs()
    {
        await using var world = await JobWorld.CreateAsync();
        using (var objective = await world.Admin.PutAsync("/api/v1/sources/erp/objective", new { maxDataLossMinutes = 15, maxDowntimeMinutes = 60 }, "\"1\""))
        {
            Assert.Equal(HttpStatusCode.OK, objective.StatusCode);
        }

        var saved = await world.Admin.JsonAsync("/api/v1/sources/erp/schedule-plan");
        Assert.False(saved.GetProperty("unsaved").GetBoolean());
        Assert.Equal(7, saved.GetProperty("week").GetProperty("lanes")[0].GetProperty("starts").GetArrayLength());

        using var evaluated = await world.Admin.PostAsync("/api/v1/sources/erp/schedule-plan/evaluate", new
        {
            jobs = new object[]
            {
                new { id = "full", name = "Nightly full", kind = "full", schedule = new { repeat = "on-days", at = "03:00" } },
                new { name = "Six-hourly differential", kind = "differential", schedule = new { repeat = "every-hours", interval = 6, at = "00:00" } },
                LogJob(),
            },
            window = new { days = _everyDay, from = "22:00", to = "06:00" },
        });
        var plan = await evaluated.Body();
        Assert.Equal(HttpStatusCode.OK, evaluated.StatusCode);
        Assert.True(plan.GetProperty("unsaved").GetBoolean());
        Assert.Equal([7, 28, 672], plan.GetProperty("week").GetProperty("lanes").EnumerateArray().Select(l => l.GetProperty("starts").GetArrayLength()));
        Assert.Equal(8, plan.GetProperty("week").GetProperty("window").GetArrayLength());
        var give = plan.GetProperty("give");
        Assert.Equal(672, give.GetProperty("runsPerWeek").GetProperty("log").GetInt32());
        Assert.Equal(900, give.GetProperty("databases").EnumerateArray().Single(d => d.GetProperty("database").GetString() == "Sales").GetProperty("worstCaseLossSeconds").GetDouble());
        var temp = give.GetProperty("outsideObjective").EnumerateArray().Single();
        Assert.Equal("Temp", temp.GetProperty("database").GetString());
        Assert.Equal(FakeChain.SimpleCode, temp.GetProperty("reason").GetProperty("code").GetString());
        Assert.Equal(24, give.GetProperty("longestRestore").GetProperty("logs").GetInt32());
        Assert.True(give.GetProperty("uploadIsEstimate").GetBoolean());
        Assert.Equal("job.no-restore-drill", give.GetProperty("restoreDuration").GetProperty("reason").GetProperty("code").GetString());
        var keep = plan.GetProperty("keep")[0].GetProperty("targets")[0];
        Assert.Equal("vault", keep.GetProperty("targetId").GetString());
        Assert.False(keep.GetProperty("lock").GetProperty("supported").GetBoolean());
        Assert.True(keep.GetProperty("projectionIsEstimate").GetBoolean());

        var jobs = await world.Admin.JsonAsync("/api/v1/sources/erp/jobs");
        Assert.Single(jobs.GetProperty("jobs").EnumerateArray());

        using var invalid = await world.Admin.PostAsync("/api/v1/sources/erp/schedule-plan/evaluate", new { jobs = new object[] { new { name = "bad", kind = "full", parallelism = 99 } } });
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        Assert.Contains("jobs[0].parallelism", (await invalid.Body()).ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ThePreviewListsTheNextStartsOfAnUnsavedSchedule()
    {
        await using var world = await JobWorld.CreateAsync();

        using var response = await world.Admin.PostAsync("/api/v1/schedules/preview", new { schedule = new { repeat = "on-days", days = _mondayOnly, at = "03:00" }, count = 3 });
        var body = await response.Body();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var occurrences = body.GetProperty("occurrences").EnumerateArray().ToList();
        Assert.Equal(3, occurrences.Count);
        Assert.All(occurrences, o => Assert.Equal(DayOfWeek.Monday, o.GetProperty("utc").GetDateTimeOffset().DayOfWeek));
        Assert.EndsWith("T03:00:00", occurrences[0].GetProperty("local").GetString(), StringComparison.Ordinal);
        Assert.Equal("0 0 3 ? * MON", body.GetProperty("canonical").GetString());
        using var tooMany = await world.Admin.PostAsync("/api/v1/schedules/preview", new { schedule = new { repeat = "on-days" }, count = 1000 });
        Assert.Equal(HttpStatusCode.BadRequest, tooMany.StatusCode);
    }

    [Fact]
    public async Task ObjectiveWindowAndPauseChangeTheSourceWithIfMatchAndAudit()
    {
        await using var world = await JobWorld.CreateAsync();

        using var window = await world.Admin.PutAsync("/api/v1/sources/erp/backup-window", new { days = _mondayOnly, from = "22:00", to = "06:00" }, "\"1\"");
        Assert.Equal("22:00", (await window.Body()).GetProperty("window").GetProperty("from").GetString());
        using var past = await world.Admin.PostAsync("/api/v1/sources/erp/pause", new { untilUtc = world.Factory.Time.GetUtcNow().AddHours(-1) }, window.ETag());
        Assert.Equal(HttpStatusCode.BadRequest, past.StatusCode);
        Assert.Contains("job.pause-in-past", (await past.Body()).ToString(), StringComparison.Ordinal);
        var until = world.Factory.Time.GetUtcNow().AddHours(4);
        using var paused = await world.Admin.PostAsync("/api/v1/sources/erp/pause", new { untilUtc = until }, window.ETag());
        Assert.Equal(until, (await paused.Body()).GetProperty("pausedUntilUtc").GetDateTimeOffset());
        var jobs = await world.Admin.JsonAsync("/api/v1/sources/erp/jobs");
        Assert.Equal(until, jobs.GetProperty("pausedUntilUtc").GetDateTimeOffset());
        Assert.True(jobs.GetProperty("jobs")[0].GetProperty("nextRunUtc").GetDateTimeOffset() > until);
        var overview = await world.Admin.JsonAsync("/api/v1/overview");
        Assert.Contains(overview.GetProperty("warnings").EnumerateArray(), w => w.GetProperty("code").GetString() == "overview.source-paused");
        using var resumed = await world.Admin.DeleteAsync("/api/v1/sources/erp/pause", paused.ETag());
        Assert.False((await resumed.Body()).TryGetProperty("pausedUntilUtc", out _));

        using var objective = await world.Admin.PutAsync("/api/v1/sources/erp/objective", new { maxDataLossMinutes = 0 }, resumed.ETag());
        Assert.Equal(HttpStatusCode.BadRequest, objective.StatusCode);

        var audit = await world.Factory.AuditAsync();
        Assert.Contains(audit, a => a.Action == "source.window-changed" && a.TargetId == "erp");
        Assert.Contains(audit, a => a.Action == "source.paused" && a.TargetId == "erp");
        Assert.Contains(audit, a => a.Action == "source.resumed" && a.TargetId == "erp");
    }

    [Fact]
    public async Task AJobWithoutARecentSuccessRaisesItsAlertOnTheJobAndTheOverview()
    {
        await using var world = await JobWorld.CreateAsync();
        var full = await world.Admin.GetAsync("/api/v1/sources/erp/jobs/full");
        using (var updated = await world.Admin.PutAsync("/api/v1/sources/erp/jobs/full", new { alertAfterMinutes = 60 }, full.ETag()))
        {
            Assert.Equal(HttpStatusCode.OK, updated.StatusCode);
        }

        full.Dispose();
        Assert.False((await world.Admin.JsonAsync("/api/v1/sources/erp/jobs/full")).TryGetProperty("alert", out _));
        world.Factory.Time.Advance(TimeSpan.FromHours(2));
        using var fresh = await world.Factory.SignInAsync("admin", TestPasswords.Admin);

        var job = await fresh.JsonAsync("/api/v1/sources/erp/jobs/full");
        var overview = await fresh.JsonAsync("/api/v1/overview");

        Assert.Equal("job.no-recent-success", job.GetProperty("alert").GetProperty("code").GetString());
        Assert.Contains(overview.GetProperty("warnings").EnumerateArray(), w => w.GetProperty("code").GetString() == "overview.job-no-recent-success" && w.GetProperty("subject").GetString() == "erp/full");
        var kinds = overview.GetProperty("sources")[0].GetProperty("backupKinds").EnumerateArray().Select(k => k.GetProperty("backupKind").GetString()).ToList();
        Assert.Equal(["full"], kinds);
        var untracked = overview.GetProperty("sources")[0].GetProperty("untracked").EnumerateArray().Select(u => (u.GetProperty("field").GetString(), u.GetProperty("reason").GetString())).ToList();
        Assert.Contains(("backupKinds.log", "overview.no-job-of-kind"), untracked);
    }
}
