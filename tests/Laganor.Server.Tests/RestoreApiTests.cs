using System.Net;
using System.Text.Json;
using Laganor.Core.Identity;
using Laganor.Core.Restore;
using Xunit;

namespace Laganor.Server.Tests;

public sealed class RestoreApiTests
{
    private static readonly string[] DataLoss = ["data-loss"];

    private static object NewDatabase(string name = "sales_copy", bool check = false, bool drill = false)
        => new { database = "sales", point = new { kind = "latest" }, mode = "new-database", newName = name, check, drill };

    private static async Task<JsonElement> FinishAsync(ApiWorld world, HttpResponseMessage started, ApiSession? session = null)
    {
        var body = await started.Body();
        Assert.True(started.StatusCode == HttpStatusCode.Accepted, body.ToString());
        return await world.WaitForOperationAsync(body.GetProperty("id").GetString()!, session);
    }

    [Fact]
    public async Task OptionsListTheDatabasesWithBackupsAndSayWhyOptionsDoNotApply()
    {
        await using var world = await CatalogAndRestoreApiTests.BackedUpWorldAsync();

        var options = await world.Admin.JsonAsync("/api/v1/sources/erp/restore/options");

        Assert.True(options.GetProperty("restorable").GetBoolean());
        Assert.Equal(["hr", "sales"], options.GetProperty("databases").EnumerateArray().Select(d => d.GetProperty("name").GetString()));
        var capabilities = options.GetProperty("capabilities");
        Assert.False(capabilities.GetProperty("pointInTime").GetBoolean());
        Assert.Equal("fake-globals.point-in-time-not-supported", capabilities.GetProperty("pointInTimeReason").GetProperty("code").GetString());
        Assert.Equal("FAKE CHECK", capabilities.GetProperty("consistencyCheckName").GetString());
        Assert.True(options.GetProperty("canReplace").GetBoolean());
        var sales = options.GetProperty("databases")[1];
        Assert.False(sales.GetProperty("pointInTime").GetBoolean());
        Assert.Equal(2, sales.GetProperty("backups").GetArrayLength());

        var timeline = await world.Admin.JsonAsync("/api/v1/sources/erp/restore/timeline?database=sales");
        Assert.Equal(2, timeline.GetProperty("items").GetArrayLength());
        Assert.All(timeline.GetProperty("items").EnumerateArray(), i => Assert.Equal("stored", i.GetProperty("state").GetString()));
    }

    [Fact]
    public async Task EvaluationResolvesThePlanAndComputesEveryRowWithoutChangingAnything()
    {
        await using var world = await CatalogAndRestoreApiTests.BackedUpWorldAsync();

        using var response = await world.Admin.PostAsync("/api/v1/sources/erp/restore/evaluate", NewDatabase());
        var evaluation = await response.Body();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(evaluation.GetProperty("canStart").GetBoolean(), evaluation.ToString());
        Assert.Single(evaluation.GetProperty("plan").GetProperty("steps").EnumerateArray());
        Assert.Equal(2, evaluation.GetProperty("readOptions").GetArrayLength());
        Assert.Equal(
            ["data-loss", "download", "staging", "key", "permissions", "target-disk", "duration"],
            evaluation.GetProperty("checks").EnumerateArray().Select(c => c.GetProperty("code").GetString()));
        Assert.Empty(world.Engine.RestoreFake.Restores);

        using var pointInTime = await world.Admin.PostAsync("/api/v1/sources/erp/restore/evaluate", new { database = "sales", point = new { kind = "time", utc = DateTimeOffset.UtcNow }, mode = "new-database", newName = "x" });
        var refused = await pointInTime.Body();
        Assert.Contains(refused.GetProperty("fieldErrors").EnumerateArray(), e => e.GetProperty("code").GetString() == "fake-globals.point-in-time-not-supported");
        Assert.False(refused.GetProperty("canStart").GetBoolean());

        world.Engine.RestoreFake.Existing.Add("sales_copy");
        var taken = await (await world.Admin.PostAsync("/api/v1/sources/erp/restore/evaluate", NewDatabase())).Body();
        Assert.Contains(taken.GetProperty("fieldErrors").EnumerateArray(), e => e.GetProperty("field").GetString() == "newName" && e.GetProperty("code").GetString() == RestoreCodes.NameExists);
    }

    [Fact]
    public async Task AnOperatorRestoresIntoANewDatabaseAndTheRestoreIsAuditedAndListed()
    {
        await using var world = await CatalogAndRestoreApiTests.BackedUpWorldAsync();
        using var operatorSession = await RunAndOperationTests.SignInOperatorAsync(world);

        using var started = await operatorSession.PostAsync("/api/v1/sources/erp/restores", NewDatabase(check: true));
        var operation = await FinishAsync(world, started, operatorSession);

        Assert.True(operation.GetProperty("state").GetString() == "succeeded", operation.ToString());
        var result = operation.GetProperty("result");
        Assert.Equal("created", result.GetProperty("condition").GetString());
        Assert.Equal("passed", result.GetProperty("checkOutcome").GetString());
        Assert.True(result.GetProperty("stagingRemoved").GetBoolean());
        var request = Assert.Single(world.Engine.RestoreFake.Restores);
        Assert.Equal(("sales_copy", RestoreMode.NewDatabase), (request.Database, request.Mode));
        Assert.All(request.Steps, s => Assert.False(File.Exists(s.Path)));

        var list = await operatorSession.JsonAsync("/api/v1/sources/erp/restores");
        var run = Assert.Single(list.GetProperty("items").EnumerateArray());
        Assert.Equal(("succeeded", "created", "operator"), (run.GetProperty("outcome").GetString(), run.GetProperty("condition").GetString(), run.GetProperty("startedBy").GetString()));
        var audit = await world.Factory.AuditAsync();
        var startedAudit = Assert.Single(audit, a => a.Action == "restore.started");
        Assert.Equal("operator", startedAudit.Actor.Name);
        Assert.Contains("sales_copy", startedAudit.Detail!, StringComparison.Ordinal);
        var finished = Assert.Single(audit, a => a.Action == "restore.finished");
        Assert.Contains("\"condition\":\"created\"", finished.Detail!, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ReplacingNeedsAnAdministratorTheTypedNameAndEveryWarningAcknowledged()
    {
        await using var world = await CatalogAndRestoreApiTests.BackedUpWorldAsync();
        world.Engine.RestoreFake.Existing.Add("sales");
        var replace = new { database = "sales", point = new { kind = "latest" }, mode = "replace" };
        using var operatorSession = await RunAndOperationTests.SignInOperatorAsync(world);

        using var byOperator = await operatorSession.PostAsync("/api/v1/sources/erp/restores", replace);
        Assert.Equal(HttpStatusCode.Forbidden, byOperator.StatusCode);
        Assert.Equal("restore.replace-needs-administrator", await byOperator.Code());

        using var unconfirmed = await world.Admin.PostAsync("/api/v1/sources/erp/restores", new { database = "sales", point = new { kind = "latest" }, mode = "replace", acknowledged = DataLoss });
        Assert.Equal([("confirmation", "api.confirmation-required")], await SourceAndTargetApiTests.Fields(unconfirmed));

        using var unacknowledged = await world.Admin.PostAsync("/api/v1/sources/erp/restores", new { database = "sales", point = new { kind = "latest" }, mode = "replace", confirmation = "sales" });
        Assert.Equal(HttpStatusCode.Conflict, unacknowledged.StatusCode);
        Assert.Equal("restore.acknowledgement-required", await unacknowledged.Code());
        Assert.Empty(world.Engine.RestoreFake.Restores);

        using var started = await world.Admin.PostAsync("/api/v1/sources/erp/restores", new { database = "sales", point = new { kind = "latest" }, mode = "replace", confirmation = "sales", acknowledged = DataLoss });
        var operation = await FinishAsync(world, started);
        Assert.Equal("replaced", operation.GetProperty("result").GetProperty("condition").GetString());
        Assert.Equal(RestoreMode.Replace, Assert.Single(world.Engine.RestoreFake.Restores).Mode);

        var audit = await world.Factory.AuditAsync();
        Assert.Contains(audit, a => a.Action == "restore.refused" && a.Actor.Name == "operator" && a.Outcome == Laganor.Persistence.Audit.AuditOutcome.Denied);
        Assert.Contains(audit, a => a.Action == "restore.refused" && a.Actor.Name == "admin");
    }

    [Fact]
    public async Task AFailingRowBlocksTheStart()
    {
        await using var world = await CatalogAndRestoreApiTests.BackedUpWorldAsync();
        world.Engine.RestoreFake.CanRestore = false;

        var evaluation = await (await world.Admin.PostAsync("/api/v1/sources/erp/restore/evaluate", NewDatabase())).Body();
        using var started = await world.Admin.PostAsync("/api/v1/sources/erp/restores", NewDatabase());

        Assert.False(evaluation.GetProperty("canStart").GetBoolean());
        Assert.Contains(evaluation.GetProperty("checks").EnumerateArray(), c => c.GetProperty("code").GetString() == "permissions" && c.GetProperty("blocks").GetBoolean());
        Assert.Equal(HttpStatusCode.Conflict, started.StatusCode);
        Assert.Equal("restore.blocked", await started.Code());
        Assert.Empty(world.Engine.RestoreFake.Restores);
    }

    [Fact]
    public async Task ADrillRemovesItsCopyAndAFailedCheckFailsTheDrill()
    {
        await using var world = await CatalogAndRestoreApiTests.BackedUpWorldAsync();

        var passed = await FinishAsync(world, await world.Admin.PostAsync("/api/v1/sources/erp/restores", NewDatabase("drill_one", check: true, drill: true)));
        world.Engine.RestoreFake.CheckPasses = false;
        var failed = await FinishAsync(world, await world.Admin.PostAsync("/api/v1/sources/erp/restores", NewDatabase("drill_two", check: true, drill: true)));

        Assert.Equal("drill-removed", passed.GetProperty("result").GetProperty("condition").GetString());
        Assert.Equal("failed", failed.GetProperty("state").GetString());
        Assert.Equal(RestoreCodes.CheckFailed, failed.GetProperty("errorCode").GetString());
        Assert.Equal(["drill_one", "drill_two"], world.Engine.RestoreFake.Dropped);
        Assert.Empty(world.Engine.RestoreFake.Existing);
    }

    [Theory]
    [InlineData(true, RestoreCodes.CheckNotPermitted)]
    [InlineData(false, RestoreCodes.CheckNotRun)]
    public async Task ACheckThatDoesNotRunLeavesTheRestoredDatabaseAndSaysSo(bool refused, string code)
    {
        await using var world = await CatalogAndRestoreApiTests.BackedUpWorldAsync();
        world.Engine.RestoreFake.CheckNotRunCode = refused ? RestoreCodes.CheckNotPermitted : null;
        world.Engine.RestoreFake.CheckFailure = refused ? null : new InvalidOperationException("the connection broke");

        var operation = await FinishAsync(world, await world.Admin.PostAsync("/api/v1/sources/erp/restores", NewDatabase(check: true)));

        Assert.Equal("completed-with-errors", operation.GetProperty("state").GetString());
        Assert.Equal(code, operation.GetProperty("errorCode").GetString());
        Assert.Equal("created", operation.GetProperty("result").GetProperty("condition").GetString());
        Assert.Equal("not-run", operation.GetProperty("result").GetProperty("checkOutcome").GetString());
        Assert.Empty(world.Engine.RestoreFake.Dropped);
        Assert.Contains("sales_copy", world.Engine.RestoreFake.Existing);
        var run = (await world.Admin.JsonAsync("/api/v1/sources/erp/restores")).GetProperty("items")[0];
        Assert.Equal("completed-with-errors", run.GetProperty("outcome").GetString());
        Assert.Equal("not-run", run.GetProperty("checkOutcome").GetString());
        Assert.False(run.TryGetProperty("checkErrors", out _));
        Assert.Equal(code, run.GetProperty("error").GetProperty("code").GetString());
    }

    [Fact]
    public async Task ACancelledRestoreRemovesTheNewDatabaseAndSaysSo()
    {
        await using var world = await CatalogAndRestoreApiTests.BackedUpWorldAsync();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        world.Engine.RestoreFake.Gate = async token =>
        {
            entered.TrySetResult();
            await Task.Delay(Timeout.Infinite, token);
        };

        using var started = await world.Admin.PostAsync("/api/v1/sources/erp/restores", NewDatabase());
        var id = (await started.Body()).GetProperty("id").GetString()!;
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(15), TestContext.Current.CancellationToken);
        using var cancel = await world.Admin.PostAsync($"/api/v1/operations/{id}/cancel");
        var operation = await world.WaitForOperationAsync(id);

        Assert.Equal(HttpStatusCode.Accepted, cancel.StatusCode);
        Assert.Equal("cancelled", operation.GetProperty("state").GetString());
        Assert.Equal("new-database-removed", operation.GetProperty("result").GetProperty("condition").GetString());
        Assert.Equal(["sales_copy"], world.Engine.RestoreFake.Dropped);
        var run = (await world.Admin.JsonAsync("/api/v1/sources/erp/restores")).GetProperty("items")[0];
        Assert.Equal("cancelled", run.GetProperty("outcome").GetString());
    }

    [Fact]
    public async Task ViewersSeeRestoresButCannotEvaluateOrStartThem()
    {
        await using var world = await CatalogAndRestoreApiTests.BackedUpWorldAsync();
        await LaganorFactory.CreateUserAsync(world.Admin, "viewer", UserRole.Viewer);
        using var viewer = await world.Factory.SignInAsync("viewer", TestPasswords.Other);

        using var list = await viewer.GetAsync("/api/v1/sources/erp/restores");
        using var evaluate = await viewer.PostAsync("/api/v1/sources/erp/restore/evaluate", NewDatabase());
        using var start = await viewer.PostAsync("/api/v1/sources/erp/restores", NewDatabase());

        Assert.Equal(HttpStatusCode.OK, list.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, evaluate.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, start.StatusCode);
    }
}
