using System.Net;
using System.Text.Json;
using Laganor.Core.Identity;
using Xunit;

namespace Laganor.Server.Tests;

public sealed class RunAndOperationTests
{
    [Fact]
    public async Task ABackupRunStreamsOrderedProgressAndIsRecordedWithUnitsAndCopies()
    {
        await using var world = await ApiWorld.CreateAsync();
        await world.CreateKeyAsync();
        await world.CreateTargetAsync("vault");
        await world.CreateTargetAsync("offsite");
        await world.CreateSourceAsync("erp");

        var started = await world.StartRunAsync("erp");
        Assert.Equal("backup", started.GetProperty("kind").GetString());
        Assert.Equal("erp", started.GetProperty("sourceId").GetString());
        var operationId = started.GetProperty("id").GetString()!;

        var events = await world.ReadEventsAsync(operationId);

        Assert.Equal(Enumerable.Range(1, events.Count).Select(i => (long)i), events.Select(e => e.Id));
        Assert.Equal("state", events[0].Type);
        Assert.Equal("completed", events[^1].Type);
        Assert.Equal("succeeded", events[^1].Data.GetProperty("data").GetProperty("state").GetString());
        var phases = events.Where(e => e.Type == "progress").Select(e => e.Data.GetProperty("data").GetProperty("phase").GetString()).ToList();
        Assert.True(phases.IndexOf("discovering") < phases.IndexOf("backing-up"), string.Join(",", phases));
        Assert.True(phases.IndexOf("backing-up") < phases.IndexOf("encrypting"), string.Join(",", phases));
        Assert.Equal("finished", phases[^1]);
        Assert.Contains(events, e => e.Type == "copy" && e.Data.GetProperty("data").GetProperty("transferredBytes").GetInt64() > 0);
        var percents = events.Where(e => e.Type is "progress" or "copy").Select(e => e.Data.GetProperty("data").GetProperty("runPercent").GetInt32()).ToList();
        Assert.Equal(percents.Order(), percents);
        Assert.Equal(100, percents[^1]);
        var copies = events.Where(e => e.Type == "copy").Select(e => e.Data.GetProperty("data").GetProperty("targetId").GetString()).Distinct().Order().ToList();
        Assert.Equal(["offsite", "vault"], copies);

        var resumed = await world.ReadEventsAsync(operationId, lastEventId: events[^3].Id);
        Assert.Equal(events.Skip(events.Count - 2).Select(e => e.Id), resumed.Select(e => e.Id));

        var operation = await world.WaitForOperationAsync(operationId);
        var runId = operation.GetProperty("runId").GetInt64();
        Assert.Equal(3, operation.GetProperty("result").GetProperty("succeeded").GetInt32());

        var run = await world.Admin.JsonAsync($"/api/v1/runs/{runId}");
        Assert.Equal("succeeded", run.GetProperty("outcome").GetString());
        Assert.Equal("manual", run.GetProperty("trigger").GetString());
        var units = run.GetProperty("units").EnumerateArray().ToList();
        Assert.Equal(["@globals", "hr", "sales"], units.Select(u => u.GetProperty("unit").GetString()).Order(StringComparer.Ordinal));
        Assert.All(units, u => Assert.Equal(2, u.GetProperty("copies").GetArrayLength()));
        Assert.All(units, u => Assert.All(u.GetProperty("copies").EnumerateArray(), c => Assert.Equal("committed", c.GetProperty("status").GetString())));

        var list = await world.Admin.JsonAsync("/api/v1/runs?sourceId=erp&state=succeeded");
        Assert.Equal(1, list.GetProperty("total").GetInt32());
        var none = await world.Admin.JsonAsync("/api/v1/runs?state=failed");
        Assert.Equal(0, none.GetProperty("total").GetInt32());

        var audit = await world.Factory.AuditWithAsync("operation.finished");
        Assert.Contains(audit, a => a.Action == "run.started" && a.Actor.Name == "admin" && a.TargetId == "erp");
        Assert.Contains(audit, a => a.Action == "operation.finished" && a.TargetId == operationId && a.Outcome == Laganor.Persistence.Audit.AuditOutcome.Success);
    }

    [Fact]
    public async Task ASecondRunOfTheSameSourceConflictsAndARunCanBeCancelled()
    {
        await using var world = await ApiWorld.CreateAsync();
        await world.CreateKeyAsync();
        await world.CreateTargetAsync();
        await world.CreateSourceAsync("erp");
        var gate = new TaskCompletionSource();
        world.Engine.OnBackup = (_, ct) => gate.Task.WaitAsync(ct);
        using var operatorSession = await SignInOperatorAsync(world);

        var first = await world.StartRunAsync("erp", operatorSession);
        var id = first.GetProperty("id").GetString()!;
        await LaganorFactory.WaitForAsync(() => Task.FromResult(!world.Engine.Requests.IsEmpty));

        using var second = await operatorSession.PostAsync("/api/v1/sources/erp/runs", new { });
        Assert.Equal(HttpStatusCode.Conflict, second.StatusCode);
        Assert.Equal("run.already-running", await second.Code());

        var running = await operatorSession.JsonAsync("/api/v1/operations?kind=backup&state=running");
        Assert.Equal(1, running.GetProperty("total").GetInt32());

        using var cancel = await operatorSession.PostAsync($"/api/v1/operations/{id}/cancel");
        Assert.Equal(HttpStatusCode.Accepted, cancel.StatusCode);
        var finished = await world.WaitForOperationAsync(id);
        Assert.Equal("cancelled", finished.GetProperty("state").GetString());
        Assert.True(finished.GetProperty("cancelRequested").GetBoolean());

        using var again = await operatorSession.PostAsync($"/api/v1/operations/{id}/cancel");
        Assert.Equal(HttpStatusCode.Conflict, again.StatusCode);
        Assert.Equal("operation.already-finished", await again.Code());

        gate.SetResult();
        world.Engine.OnBackup = null;
        var next = await world.StartRunAsync("erp", operatorSession);
        var done = await world.WaitForOperationAsync(next.GetProperty("id").GetString()!);
        Assert.Equal("succeeded", done.GetProperty("state").GetString());
    }

    [Fact]
    public async Task RunsCanBeLimitedToNamedUnitsAndUnknownResourcesAreNotFound()
    {
        await using var world = await ApiWorld.CreateAsync();
        await world.CreateKeyAsync();
        await world.CreateTargetAsync();
        await world.CreateSourceAsync("erp");

        var started = await world.StartRunAsync("erp", body: new { units = (string[])["sales"] });
        var finished = await world.WaitForOperationAsync(started.GetProperty("id").GetString()!);

        Assert.Equal(["sales"], finished.GetProperty("result").GetProperty("units").EnumerateArray().Select(u => u.GetProperty("unit").GetString()));
        using var missing = await world.Admin.PostAsync("/api/v1/sources/missing/runs", new { });
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        using var missingRun = await world.Admin.GetAsync("/api/v1/runs/999");
        Assert.Equal(HttpStatusCode.NotFound, missingRun.StatusCode);
        using var missingOperation = await world.Admin.GetAsync("/api/v1/operations/op-missing");
        Assert.Equal(HttpStatusCode.NotFound, missingOperation.StatusCode);
        using var badFilter = await world.Admin.GetAsync("/api/v1/runs?state=sideways");
        Assert.Equal(HttpStatusCode.BadRequest, badFilter.StatusCode);
        Assert.Equal("state", (await badFilter.Body()).GetProperty("errors")[0].GetProperty("field").GetString());
    }

    [Fact]
    public async Task ARunWithoutAnEncryptionKeyFailsAndIsReportedAsFailed()
    {
        await using var world = await ApiWorld.CreateAsync();
        await world.CreateTargetAsync();
        await world.CreateSourceAsync("erp");

        var started = await world.StartRunAsync("erp");
        var finished = await world.WaitForOperationAsync(started.GetProperty("id").GetString()!);

        Assert.Equal("failed", finished.GetProperty("state").GetString());
        Assert.Equal("core.encryption-no-active-key", finished.GetProperty("errorCode").GetString());
        Assert.False(string.IsNullOrWhiteSpace(finished.GetProperty("errorMessage").GetString()));
        Assert.Equal("failed", finished.GetProperty("result").GetProperty("outcome").GetString());
        Assert.All(
            finished.GetProperty("result").GetProperty("units").EnumerateArray(),
            u => Assert.Equal("core.encryption-no-active-key", u.GetProperty("errorCode").GetString()));
        var run = await world.Admin.JsonAsync($"/api/v1/runs/{finished.GetProperty("runId").GetInt64()}");
        Assert.All(run.GetProperty("units").EnumerateArray(), u =>
        {
            Assert.Equal("encrypting", u.GetProperty("failedPhase").GetString());
            Assert.Equal("core.encryption-no-active-key", u.GetProperty("reason").GetProperty("code").GetString());
            Assert.False(string.IsNullOrWhiteSpace(u.GetProperty("reason").GetProperty("message").GetString()));
        });
        var audit = await world.Factory.AuditWithAsync("operation.finished");
        Assert.Contains(audit, a => a.Action == "operation.finished" && a.Outcome == Laganor.Persistence.Audit.AuditOutcome.Failure);
    }

    [Fact]
    public async Task PreflightAndProbeRunAsOperationsWithSeverityAndText()
    {
        await using var world = await ApiWorld.CreateAsync();
        await world.CreateTargetAsync();
        await world.CreateSourceAsync("erp");

        using var turkish = await world.Factory.SignInAsync("admin", TestPasswords.Admin);
        turkish.Client.DefaultRequestHeaders.AcceptLanguage.ParseAdd("tr");
        using var preflight = await turkish.PostAsync("/api/v1/sources/erp/preflight");
        Assert.Equal(HttpStatusCode.Accepted, preflight.StatusCode);
        var op = await world.WaitForOperationAsync((await preflight.Body()).GetProperty("id").GetString()!);
        var check = op.GetProperty("result").GetProperty("checks")[0];
        Assert.Equal("core.connected", check.GetProperty("finding").GetString());
        Assert.Equal("information", check.GetProperty("severity").GetString());
        Assert.True(op.GetProperty("result").GetProperty("ready").GetBoolean());
        var events = await world.ReadEventsAsync(op.GetProperty("id").GetString()!);
        Assert.Contains(events, e => e.Type == "check");

        using var probe = await world.Admin.PostAsync("/api/v1/storage-targets/vault/probe");
        Assert.Equal(HttpStatusCode.Accepted, probe.StatusCode);
        var probed = await world.WaitForOperationAsync((await probe.Body()).GetProperty("id").GetString()!);
        Assert.Equal("succeeded", probed.GetProperty("state").GetString());
        Assert.True(probed.GetProperty("result").GetProperty("succeeded").GetBoolean());
    }

    internal static async Task<ApiSession> SignInOperatorAsync(ApiWorld world)
    {
        await LaganorFactory.CreateUserAsync(world.Admin, "operator", UserRole.Operator);
        return await world.Factory.SignInAsync("operator", TestPasswords.Other);
    }

    internal static JsonElement Data(ServerSentEvent e) => e.Data.GetProperty("data");
}
