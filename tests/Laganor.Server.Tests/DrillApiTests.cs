using System.Net;
using System.Text.Json;
using Laganor.Core.Restore;
using Xunit;

namespace Laganor.Server.Tests;

public sealed class DrillApiTests
{
    private static readonly string[] Saturday = ["saturday"];

    private static async Task<JsonElement> DrillAsync(ApiWorld world)
    {
        using var started = await world.Admin.PostAsync("/api/v1/sources/erp/drills");
        var body = await started.Body();
        Assert.True(started.StatusCode == HttpStatusCode.Accepted, body.ToString());
        return await world.WaitForOperationAsync(body.GetProperty("id").GetString()!);
    }

    private static async Task<JsonElement> ReportAsync(ApiWorld world, JsonElement operation)
    {
        var id = operation.GetProperty("result").GetProperty("drillRunId").GetInt64();
        return await world.Admin.JsonAsync($"/api/v1/sources/erp/drills/{id}");
    }

    private static async Task<HttpResponseMessage> SetPlanAsync(ApiWorld world, object plan)
    {
        using var get = await world.Admin.GetAsync("/api/v1/sources/erp/drill");
        return await world.Admin.PutAsync("/api/v1/sources/erp/drill", plan, get.ETag());
    }

    [Fact]
    public async Task TheDefaultPlanIsOffAndNamesTheDatabaseTheFirstDrillWouldTake()
    {
        await using var world = await CatalogAndRestoreApiTests.BackedUpWorldAsync();

        var plan = await world.Admin.JsonAsync("/api/v1/sources/erp/drill");

        Assert.False(plan.GetProperty("stored").GetBoolean());
        Assert.False(plan.GetProperty("enabled").GetBoolean());
        Assert.Equal("one-at-a-time", plan.GetProperty("selection").GetString());
        Assert.Equal("sunday", plan.GetProperty("schedule").GetProperty("days")[0].GetString());
        Assert.Equal("04:00", plan.GetProperty("schedule").GetProperty("at").GetString());
        Assert.Equal("erp", plan.GetProperty("targetSourceId").GetString());
        Assert.True(plan.GetProperty("check").GetBoolean());
        Assert.True(plan.GetProperty("checkAvailable").GetBoolean());
        Assert.Equal(4, plan.GetProperty("maxHours").GetInt32());
        Assert.Equal("failures", plan.GetProperty("notify").GetString());
        Assert.False(plan.TryGetProperty("nextRunUtc", out _));
        Assert.False(plan.TryGetProperty("latest", out _));
        Assert.Equal(["hr"], plan.GetProperty("nextDatabases").EnumerateArray().Select(e => e.GetString()));
        Assert.Equal(["hr", "sales"], plan.GetProperty("candidates").EnumerateArray().Select(e => e.GetProperty("name").GetString()));
    }

    [Fact]
    public async Task APlanIsSavedWithIfMatchValidatedAndAudited()
    {
        await using var world = await CatalogAndRestoreApiTests.BackedUpWorldAsync();

        using var withoutMatch = await world.Admin.PutAsync("/api/v1/sources/erp/drill", new { enabled = true }, null);
        Assert.Equal(HttpStatusCode.PreconditionRequired, withoutMatch.StatusCode);

        using var invalid = await SetPlanAsync(world, new { maxHours = 30, targetSourceId = "missing", selection = "chosen", databases = Array.Empty<string>() });
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        var errors = (await invalid.Body()).GetProperty("errors");
        Assert.Contains(errors.EnumerateArray(), e => e.GetProperty("field").GetString() == "maxHours");
        Assert.Contains(errors.EnumerateArray(), e => e.GetProperty("field").GetString() == "databases");
        Assert.Contains(errors.EnumerateArray(), e => e.GetProperty("field").GetString() == "targetSourceId" && e.GetProperty("code").GetString() == RestoreDrillCodes.TargetMissing);

        using var saved = await SetPlanAsync(world, new { enabled = true, schedule = new { repeat = "on-days", days = Saturday, at = "02:30" }, maxHours = 6, notify = "always" });
        var plan = await saved.Body();
        Assert.Equal(HttpStatusCode.OK, saved.StatusCode);
        Assert.True(plan.GetProperty("stored").GetBoolean());
        Assert.True(plan.GetProperty("enabled").GetBoolean());
        Assert.Equal(6, plan.GetProperty("maxHours").GetInt32());
        Assert.Equal("always", plan.GetProperty("notify").GetString());
        Assert.True(plan.TryGetProperty("nextRunUtc", out _));
        var audit = await world.Factory.AuditAsync();
        Assert.Contains(audit, r => r.Action == "source.drill-changed" && r.Outcome == Persistence.Audit.AuditOutcome.Success);
    }

    [Fact]
    public async Task ADrillRestoresTheChosenDatabaseUnderItsDrillNameChecksItRemovesItAndReportsEveryFigure()
    {
        await using var world = await CatalogAndRestoreApiTests.BackedUpWorldAsync();

        var operation = await DrillAsync(world);

        Assert.Equal("succeeded", operation.GetProperty("state").GetString());
        Assert.Equal("drill", operation.GetProperty("kind").GetString());
        var report = await ReportAsync(world, operation);
        var run = report.GetProperty("run");
        Assert.Equal("succeeded", run.GetProperty("outcome").GetString());
        Assert.Equal("manual", run.GetProperty("trigger").GetString());
        Assert.Equal(1, run.GetProperty("databases").GetInt32());
        Assert.Equal(1, run.GetProperty("passed").GetInt32());
        Assert.True(run.GetProperty("longestMs").GetInt64() >= 0);
        var item = report.GetProperty("items")[0];
        Assert.Equal("hr", item.GetProperty("database").GetString());
        Assert.Equal("hr" + RestoreDrillPlanner.NameSuffix, item.GetProperty("drillDatabase").GetString());
        Assert.Equal("passed", item.GetProperty("outcome").GetString());
        Assert.Equal("passed", item.GetProperty("checkOutcome").GetString());
        Assert.Equal("drill-removed", item.GetProperty("condition").GetString());
        Assert.True(item.GetProperty("stagingRemoved").GetBoolean());
        Assert.True(item.TryGetProperty("restoredPointUtc", out _));
        Assert.True(item.GetProperty("pointAgeSeconds").GetInt64() >= 0);
        Assert.NotEmpty(item.GetProperty("steps").EnumerateArray());
        Assert.Equal(["hr" + RestoreDrillPlanner.NameSuffix], world.Engine.RestoreFake.Dropped);
        Assert.Empty(world.Engine.RestoreFake.Existing);

        var restores = await world.Admin.JsonAsync("/api/v1/sources/erp/restores");
        Assert.True(restores.GetProperty("items")[0].GetProperty("drill").GetBoolean());
        var audit = await world.Factory.AuditAsync();
        Assert.Contains(audit, r => r.Action == "drill.finished" && r.Outcome == Persistence.Audit.AuditOutcome.Success);
        var plan = await world.Admin.JsonAsync("/api/v1/sources/erp/drill");
        Assert.Equal("succeeded", plan.GetProperty("latest").GetProperty("outcome").GetString());
        Assert.Equal(["sales"], plan.GetProperty("nextDatabases").EnumerateArray().Select(e => e.GetString()));
    }

    [Fact]
    public async Task OneAtATimeTakesTheNextDatabaseAndAllTakesEveryDatabase()
    {
        await using var world = await CatalogAndRestoreApiTests.BackedUpWorldAsync();

        var first = await ReportAsync(world, await DrillAsync(world));
        var second = await ReportAsync(world, await DrillAsync(world));
        using var all = await SetPlanAsync(world, new { selection = "all" });
        var both = await ReportAsync(world, await DrillAsync(world));

        Assert.Equal("hr", first.GetProperty("items")[0].GetProperty("database").GetString());
        Assert.Equal("sales", second.GetProperty("items")[0].GetProperty("database").GetString());
        Assert.Equal(["hr", "sales"], both.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("database").GetString()));
        Assert.Equal(2, both.GetProperty("run").GetProperty("passed").GetInt32());
        var list = await world.Admin.JsonAsync("/api/v1/sources/erp/drills");
        Assert.Equal(3, list.GetProperty("total").GetInt32());
    }

    [Fact]
    public async Task ADatabaseWithTheDrillNameThatNoDrillLeftIsNeverTouched()
    {
        await using var world = await CatalogAndRestoreApiTests.BackedUpWorldAsync();
        world.Engine.RestoreFake.Existing.Add("hr" + RestoreDrillPlanner.NameSuffix);

        var operation = await DrillAsync(world);

        Assert.Equal("failed", operation.GetProperty("state").GetString());
        Assert.Equal(RestoreDrillCodes.NameTaken, operation.GetProperty("errorCode").GetString());
        var item = (await ReportAsync(world, operation)).GetProperty("items")[0];
        Assert.Equal("skipped", item.GetProperty("outcome").GetString());
        Assert.Equal(RestoreDrillCodes.NameTaken, item.GetProperty("error").GetProperty("code").GetString());
        Assert.Empty(world.Engine.RestoreFake.Dropped);
        Assert.Empty(world.Engine.RestoreFake.Restores);
    }

    [Fact]
    public async Task AFailedCheckFailsTheDatabaseAndPartOfTheDatabasesFailingCompletesWithErrors()
    {
        await using var world = await CatalogAndRestoreApiTests.BackedUpWorldAsync();
        using var all = await SetPlanAsync(world, new { selection = "all" });
        world.Engine.RestoreFake.CheckPasses = false;

        var failed = await DrillAsync(world);
        world.Engine.RestoreFake.CheckPasses = true;
        world.Engine.RestoreFake.Existing.Add("sales" + RestoreDrillPlanner.NameSuffix);
        var partial = await DrillAsync(world);

        Assert.Equal("failed", failed.GetProperty("state").GetString());
        Assert.Equal(RestoreCodes.CheckFailed, failed.GetProperty("errorCode").GetString());
        Assert.Equal("completed-with-errors", partial.GetProperty("state").GetString());
        var report = await ReportAsync(world, partial);
        Assert.Equal("completed-with-errors", report.GetProperty("run").GetProperty("outcome").GetString());
        Assert.Equal(["passed", "skipped"], report.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("outcome").GetString()));
    }

    [Theory]
    [InlineData(true, false, RestoreCodes.RemovalNotPermitted)]
    [InlineData(false, true, RestoreCodes.CheckNotPermitted)]
    public async Task ADrillTheSignInCannotFinishIsRefusedBeforeItRestores(bool canCheck, bool canRemove, string code)
    {
        await using var world = await CatalogAndRestoreApiTests.BackedUpWorldAsync();
        world.Engine.RestoreFake.CanCheckCopy = canCheck;
        world.Engine.RestoreFake.CanRemoveCopy = canRemove;

        var operation = await DrillAsync(world);

        Assert.Equal("failed", operation.GetProperty("state").GetString());
        Assert.Equal(code, operation.GetProperty("errorCode").GetString());
        Assert.Empty(world.Engine.RestoreFake.Restores);
        Assert.Empty(world.Engine.RestoreFake.Existing);
    }

    [Fact]
    public async Task ACopyThatCannotBeRemovedFailsTheNextDrillWithItsReason()
    {
        await using var world = await CatalogAndRestoreApiTests.BackedUpWorldAsync();
        world.Engine.RestoreFake.DropFailure = new Laganor.Core.Engines.EngineOperationException(RestoreCodes.RemovalNotPermitted, "refused");

        var left = await DrillAsync(world);
        var next = await DrillAsync(world);

        Assert.Equal(RestoreCodes.DrillDropFailed, left.GetProperty("errorCode").GetString());
        Assert.Equal("drill-left", (await ReportAsync(world, left)).GetProperty("items")[0].GetProperty("condition").GetString());
        Assert.Equal("failed", next.GetProperty("state").GetString());
        Assert.Equal(RestoreCodes.RemovalNotPermitted, next.GetProperty("errorCode").GetString());
        Assert.Single(world.Engine.RestoreFake.Restores);
    }

    [Fact]
    public async Task ADrillThatRunsPastItsTimeLimitStopsRemovesItsCopyAndSaysSo()
    {
        await using var world = await CatalogAndRestoreApiTests.BackedUpWorldAsync();
        using var limit = await SetPlanAsync(world, new { maxHours = 1 });
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        world.Engine.RestoreFake.Gate = async token =>
        {
            entered.TrySetResult();
            await Task.Delay(Timeout.Infinite, token);
        };

        using var started = await world.Admin.PostAsync("/api/v1/sources/erp/drills");
        var id = (await started.Body()).GetProperty("id").GetString()!;
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(15), TestContext.Current.CancellationToken);
        world.Factory.Time.Advance(TimeSpan.FromHours(1));
        using var fresh = await world.Factory.SignInAsync("admin", TestPasswords.Admin);
        var operation = await world.WaitForOperationAsync(id, fresh);

        Assert.Equal("failed", operation.GetProperty("state").GetString());
        Assert.Equal(RestoreDrillCodes.TimedOut, operation.GetProperty("errorCode").GetString());
        var report = await fresh.JsonAsync($"/api/v1/sources/erp/drills/{operation.GetProperty("result").GetProperty("drillRunId").GetInt64()}");
        var item = report.GetProperty("items")[0];
        Assert.Equal("timed-out", item.GetProperty("outcome").GetString());
        Assert.Equal("new-database-removed", item.GetProperty("condition").GetString());
        Assert.Equal(["hr" + RestoreDrillPlanner.NameSuffix], world.Engine.RestoreFake.Dropped);
    }

    [Fact]
    public async Task AnEnabledPlanStartsTheDrillAtItsScheduledTime()
    {
        await using var world = await CatalogAndRestoreApiTests.BackedUpWorldAsync();
        var current = await world.Admin.JsonAsync("/api/v1/sources/erp/drill");
        var zone = TimeZoneInfo.FindSystemTimeZoneById(current.GetProperty("timeZone").GetString()!);
        var due = TimeZoneInfo.ConvertTime(world.Factory.Time.GetUtcNow(), zone).AddMinutes(10);
        using var saved = await SetPlanAsync(world, new
        {
            enabled = true,
            schedule = new { repeat = "on-days", days = new[] { due.DayOfWeek.ToString().ToLowerInvariant() }, at = due.ToString("HH:mm", System.Globalization.CultureInfo.InvariantCulture) },
        });
        Assert.Equal(HttpStatusCode.OK, saved.StatusCode);
        Assert.Equal(0, (await world.Admin.JsonAsync("/api/v1/sources/erp/drills")).GetProperty("total").GetInt32());

        world.Factory.Time.Advance(TimeSpan.FromMinutes(11));

        JsonElement list;
        do
        {
            await Task.Yield();
            list = await world.Admin.JsonAsync("/api/v1/sources/erp/drills");
        }
        while (list.GetProperty("total").GetInt32() == 0 || list.GetProperty("items")[0].GetProperty("outcome").GetString() == "running");

        var run = list.GetProperty("items")[0];
        Assert.Equal("schedule", run.GetProperty("trigger").GetString());
        Assert.Equal("scheduler", run.GetProperty("startedBy").GetString());
        Assert.Equal("succeeded", run.GetProperty("outcome").GetString());
    }

    [Fact]
    public async Task ViewersSeeDrillsButCannotStartThemOrChangeThePlan()
    {
        await using var world = await CatalogAndRestoreApiTests.BackedUpWorldAsync();
        await DrillAsync(world);
        await LaganorFactory.CreateUserAsync(world.Admin, "viewer", Core.Identity.UserRole.Viewer);
        using var viewer = await world.Factory.SignInAsync("viewer", TestPasswords.Other);

        using var plan = await viewer.GetAsync("/api/v1/sources/erp/drill");
        using var list = await viewer.GetAsync("/api/v1/sources/erp/drills");
        using var start = await viewer.PostAsync("/api/v1/sources/erp/drills");
        using var change = await viewer.PutAsync("/api/v1/sources/erp/drill", new { enabled = true }, plan.ETag());

        Assert.Equal(HttpStatusCode.OK, plan.StatusCode);
        Assert.Equal(HttpStatusCode.OK, list.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, start.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, change.StatusCode);
    }
}
