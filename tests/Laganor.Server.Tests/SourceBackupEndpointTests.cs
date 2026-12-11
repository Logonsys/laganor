using System.Net;
using System.Text.Json;
using Laganor.Core.Preflight;
using Laganor.Persistence.Audit;
using Laganor.Storage.Contract;
using Xunit;

namespace Laganor.Server.Tests;

public sealed class SourceBackupEndpointTests
{
    private static bool Absent(JsonElement element, string name)
        => !element.TryGetProperty(name, out var value) || value.ValueKind == JsonValueKind.Null;

    private static async Task<JsonElement> RunAsync(ApiWorld world, string sourceId = "erp", object? body = null)
    {
        var started = await world.StartRunAsync(sourceId, body: body);
        return await world.WaitForOperationAsync(started.GetProperty("id").GetString()!);
    }

    [Fact]
    public async Task ARunStoredOnOnlySomeTargetsCompletesWithErrorsAndNamesTheTargetAndTheReason()
    {
        await using var world = await ApiWorld.CreateAsync();
        await world.CreateKeyAsync();
        await world.CreateTargetAsync("vault");
        await world.CreateTargetAsync("offsite");
        await world.CreateSourceAsync("erp");
        world.Storage.Faults("offsite").FailAlways(StorageOperation.Put, _ => StorageFaults.Permanent());

        var finished = await RunAsync(world);

        Assert.Equal("completed-with-errors", finished.GetProperty("state").GetString());
        Assert.Equal("storage.access-denied", finished.GetProperty("errorCode").GetString());
        var result = finished.GetProperty("result");
        Assert.Equal("completed-with-errors", result.GetProperty("outcome").GetString());
        Assert.Equal(3, result.GetProperty("partial").GetInt32());
        Assert.Equal(0, result.GetProperty("failed").GetInt32());
        var run = await world.Admin.JsonAsync($"/api/v1/runs/{finished.GetProperty("runId").GetInt64()}");
        Assert.Equal(3, run.GetProperty("partial").GetInt32());
        Assert.Equal("admin", run.GetProperty("startedBy").GetString());
        Assert.All(run.GetProperty("units").EnumerateArray(), unit =>
        {
            Assert.Equal("partial", unit.GetProperty("status").GetString());
            Assert.Equal("uploading", unit.GetProperty("failedPhase").GetString());
            var failed = unit.GetProperty("copies").EnumerateArray().Single(c => c.GetProperty("targetId").GetString() == "offsite");
            Assert.Equal("failed", failed.GetProperty("status").GetString());
            Assert.Equal("storage.access-denied", failed.GetProperty("reason").GetProperty("code").GetString());
            Assert.Contains("injected permanent failure", failed.GetProperty("reason").GetProperty("detail").GetString(), StringComparison.Ordinal);
        });
        var audit = await world.Factory.AuditWithAsync("operation.finished");
        var record = Assert.Single(audit, a => a.Action == "operation.finished");
        Assert.Equal(AuditOutcome.Failure, record.Outcome);
        Assert.Equal("completed-with-errors", System.Text.Json.Nodes.JsonNode.Parse(record.Detail!)!["state"]!.GetValue<string>());
    }

    [Fact]
    public async Task ARunThatStoresNothingFailsWithTheLocalizedReason()
    {
        await using var world = await ApiWorld.CreateAsync();
        await world.CreateKeyAsync();
        await world.CreateTargetAsync("vault");
        await world.CreateSourceAsync("erp");
        world.Storage.Faults("vault").FailAlways(StorageOperation.Put, _ => StorageFaults.Permanent());

        var finished = await RunAsync(world);

        Assert.Equal("failed", finished.GetProperty("state").GetString());
        Assert.Equal("storage.access-denied", finished.GetProperty("errorCode").GetString());
        using var turkish = await world.Factory.SignInAsync("admin", TestPasswords.Admin);
        turkish.Client.DefaultRequestHeaders.AcceptLanguage.ParseAdd("tr");
        var english = finished.GetProperty("errorMessage").GetString();
        var localized = (await turkish.JsonAsync("/api/v1/operations/" + finished.GetProperty("id").GetString())).GetProperty("errorMessage").GetString();
        Assert.False(string.IsNullOrWhiteSpace(localized));
        Assert.NotEqual(english, localized);
        Assert.Empty(world.Storage.Bucket("vault").Keys);
    }

    [Fact]
    public async Task AnEmptySelectionFailsInsteadOfSucceedingWithNothing()
    {
        await using var world = await ApiWorld.CreateAsync();
        await world.CreateKeyAsync();
        await world.CreateTargetAsync("vault");
        await world.CreateSourceAsync("erp");

        var finished = await RunAsync(world, body: new { units = (string[])["not-there"] });

        Assert.Equal("failed", finished.GetProperty("state").GetString());
        Assert.Equal("core.nothing-selected", finished.GetProperty("errorCode").GetString());
        Assert.Equal("nothing-selected", finished.GetProperty("result").GetProperty("failure").GetString());
    }

    [Fact]
    public async Task ARunningBackupShowsItsProgressOnTheOperationAndACancellationIsAuditedAndLeavesNothingBehind()
    {
        await using var world = await ApiWorld.CreateAsync();
        await world.CreateKeyAsync();
        await world.CreateTargetAsync("vault");
        await world.CreateSourceAsync("erp");
        var gate = new TaskCompletionSource();
        world.Engine.OnBackup = (database, ct) => database == "hr" ? gate.Task.WaitAsync(ct) : Task.CompletedTask;
        using var operatorSession = await RunAndOperationTests.SignInOperatorAsync(world);

        var started = await world.StartRunAsync("erp", operatorSession);
        var id = started.GetProperty("id").GetString()!;
        JsonElement running = default;
        await LaganorFactory.WaitForAsync(async () =>
        {
            running = await operatorSession.JsonAsync("/api/v1/operations/" + id);
            return !Absent(running, "progress")
                   && running.GetProperty("progress").TryGetProperty("unit", out var unit) && unit.ValueKind == System.Text.Json.JsonValueKind.String && unit.GetString() == "hr"
                   && running.GetProperty("progress").GetProperty("phase").GetString() == "backing-up";
        });
        Assert.Equal("running", running.GetProperty("state").GetString());
        Assert.True(running.GetProperty("progress").GetProperty("runPercent").GetInt32() is >= 0 and < 100);
        Assert.True(running.GetProperty("progress").GetProperty("total").GetInt32() >= 2);

        using var cancel = await operatorSession.PostAsync($"/api/v1/operations/{id}/cancel");
        Assert.Equal(HttpStatusCode.Accepted, cancel.StatusCode);
        var finished = await world.WaitForOperationAsync(id);

        Assert.Equal("cancelled", finished.GetProperty("state").GetString());
        Assert.True(Absent(finished, "errorCode"));
        Assert.Equal("cancelled", finished.GetProperty("result").GetProperty("outcome").GetString());
        var audit = await world.Factory.AuditWithAsync("operation.finished");
        Assert.Contains(audit, a => a.Action == "operation.cancel-requested" && a.Actor.Name == "operator" && a.TargetId == id);
        Assert.Contains(audit, a => a.Action == "operation.finished" && a.TargetId == id && System.Text.Json.Nodes.JsonNode.Parse(a.Detail!)!["state"]!.GetValue<string>() == "cancelled");
        var staging = Path.Combine(world.Factory.Home, "staging");
        Assert.Empty(Directory.Exists(staging) ? Directory.GetFiles(staging, "*", SearchOption.AllDirectories) : []);
        var backups = await world.Admin.JsonAsync("/api/v1/sources/erp/backups");
        var group = Assert.Single(backups.GetProperty("items").EnumerateArray());
        Assert.Equal("cancelled", group.GetProperty("outcome").GetString());
        Assert.DoesNotContain(group.GetProperty("items").EnumerateArray(), i => i.GetProperty("unit").GetString() == "hr");
        gate.TrySetResult();
    }

    [Fact]
    public async Task TheProtectionSummaryAnswersFromTheCatalogTheHistoryAndTheTargets()
    {
        await using var world = await ApiWorld.CreateAsync();
        await world.CreateTargetAsync("vault");
        await world.CreateSourceAsync("erp");

        var before = await world.Admin.JsonAsync("/api/v1/sources/erp/protection");
        Assert.True(Absent(before, "latestRestorePointUtc"));
        Assert.True(Absent(before, "lastRun"));
        Assert.True(Absent(before, "activeKeyId"));
        Assert.True(before.GetProperty("allTargets").GetBoolean());
        Assert.True(Assert.Single(before.GetProperty("targets").EnumerateArray()).GetProperty("usable").GetBoolean());

        var key = await world.CreateKeyAsync();
        await world.BackupAsync("erp");
        var after = await world.Admin.JsonAsync("/api/v1/sources/erp/protection");

        Assert.Equal(key, after.GetProperty("activeKeyId").GetString());
        Assert.Equal(3, after.GetProperty("restorePoints").GetInt32());
        Assert.Equal(3, after.GetProperty("units").GetArrayLength());
        Assert.Equal("@globals", after.GetProperty("units")[0].GetProperty("unit").GetString());
        Assert.Equal(3, after.GetProperty("recent").GetArrayLength());
        Assert.Equal("succeeded", after.GetProperty("lastRun").GetProperty("outcome").GetString());
        Assert.Equal("admin", after.GetProperty("lastRun").GetProperty("startedBy").GetString());
        Assert.True(after.GetProperty("storedBytes").GetInt64() > after.GetProperty("plaintextBytes").GetInt64());
        Assert.Equal(JsonValueKind.String, after.GetProperty("latestRestorePointUtc").ValueKind);
        Assert.True(Absent(after, "runningOperationId"));
    }

    [Fact]
    public async Task ASourceTiedToADisabledOrMissingTargetExplainsWhyItCannotBeUsed()
    {
        await using var world = await ApiWorld.CreateAsync();
        var target = await world.CreateTargetAsync("vault");
        await world.CreateSourceAsync("erp");
        using var get = await world.Admin.GetAsync("/api/v1/sources/erp");
        using var tie = await world.Admin.PutAsync("/api/v1/sources/erp", new { storageTargets = (string[])["vault"] }, get.ETag());
        Assert.Equal(HttpStatusCode.OK, tie.StatusCode);
        using var targetGet = await world.Admin.GetAsync("/api/v1/storage-targets/vault");
        using var disable = await world.Admin.PostAsync("/api/v1/storage-targets/vault/disable", null, targetGet.ETag());
        Assert.Equal(HttpStatusCode.OK, disable.StatusCode);

        var protection = await world.Admin.JsonAsync("/api/v1/sources/erp/protection");

        Assert.False(protection.GetProperty("allTargets").GetBoolean());
        var only = Assert.Single(protection.GetProperty("targets").EnumerateArray());
        Assert.False(only.GetProperty("usable").GetBoolean());
        Assert.Equal("storage.target-disabled", only.GetProperty("problem").GetProperty("code").GetString());
        Assert.Equal(target.GetProperty("name").GetString(), only.GetProperty("name").GetString());
    }

    [Fact]
    public async Task ChoosingTargetsIsValidatedAndAudited()
    {
        await using var world = await ApiWorld.CreateAsync();
        await world.CreateTargetAsync("vault");
        await world.CreateTargetAsync("offsite");
        await world.CreateSourceAsync("erp");
        using var get = await world.Admin.GetAsync("/api/v1/sources/erp");

        using var unknown = await world.Admin.PutAsync("/api/v1/sources/erp", new { storageTargets = (string[])["vault", "nowhere", "vault"] }, get.ETag());
        Assert.Equal(HttpStatusCode.BadRequest, unknown.StatusCode);
        var errors = (await unknown.Body()).GetProperty("errors").EnumerateArray().Select(e => (e.GetProperty("field").GetString(), e.GetProperty("code").GetString())).ToList();
        Assert.Equal([("storageTargets[1]", "source.storage-target-unknown"), ("storageTargets[2]", "persistence.value-duplicate")], errors);

        using var tie = await world.Admin.PutAsync("/api/v1/sources/erp", new { storageTargets = (string[])["offsite"] }, get.ETag());
        Assert.Equal(HttpStatusCode.OK, tie.StatusCode);
        Assert.Equal(["offsite"], (await tie.Body()).GetProperty("storageTargets").EnumerateArray().Select(t => t.GetString()));
        var audit = await world.Factory.AuditAsync();
        var updated = audit.Last(a => a.Action == "source.updated");
        Assert.Equal("offsite", System.Text.Json.Nodes.JsonNode.Parse(updated.Detail!)!["storageTargets"]![0]!.GetValue<string>());

        await LaganorFactory.CreateUserAsync(world.Admin, "viewer", Laganor.Core.Identity.UserRole.Viewer);
        using var viewer = await world.Factory.SignInAsync("viewer", TestPasswords.Other);
        using var refused = await viewer.PutAsync("/api/v1/sources/erp", new { storageTargets = Array.Empty<string>() }, tie.ETag());
        Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
    }

    [Fact]
    public async Task BackupsAreGroupedByRunNewestFirstWithCopiesAndRetention()
    {
        await using var world = await ApiWorld.CreateAsync();
        await world.CreateKeyAsync();
        await world.CreateTargetAsync("vault");
        await world.CreateTargetAsync("offsite");
        await world.CreateSourceAsync("erp");
        var first = await world.BackupAsync("erp");
        world.Factory.Time.Advance(TimeSpan.FromMinutes(1));
        world.Storage.Faults("offsite").FailAlways(StorageOperation.Put, _ => StorageFaults.Permanent());
        var second = await RunAsync(world);

        var page = await world.Admin.JsonAsync("/api/v1/sources/erp/backups?limit=1");
        Assert.Equal(2, page.GetProperty("total").GetInt32());
        var newest = Assert.Single(page.GetProperty("items").EnumerateArray());
        Assert.Equal(second.GetProperty("runId").GetInt64(), newest.GetProperty("runId").GetInt64());
        Assert.Equal("completed-with-errors", newest.GetProperty("outcome").GetString());
        var sales = newest.GetProperty("items").EnumerateArray().Single(i => i.GetProperty("unit").GetString() == "sales");
        Assert.Equal("partial", sales.GetProperty("status").GetString());
        Assert.True(sales.GetProperty("encrypted").GetBoolean());
        var copies = sales.GetProperty("copies").EnumerateArray().ToDictionary(c => c.GetProperty("targetId").GetString()!);
        Assert.Equal("committed", copies["vault"].GetProperty("state").GetString());
        Assert.Equal("Target vault", copies["vault"].GetProperty("targetName").GetString());
        Assert.True(copies["vault"].GetProperty("retention").GetProperty("newest").GetBoolean());
        Assert.NotEqual(0, copies["vault"].GetProperty("retention").GetProperty("rules").GetArrayLength());
        Assert.Equal("failed", copies["offsite"].GetProperty("state").GetString());
        Assert.Equal("storage.access-denied", copies["offsite"].GetProperty("reason").GetProperty("code").GetString());

        var older = (await world.Admin.JsonAsync("/api/v1/sources/erp/backups?offset=1&limit=1")).GetProperty("items")[0];
        Assert.Equal(first.GetProperty("runId").GetInt64(), older.GetProperty("runId").GetInt64());
        var detail = await world.Admin.JsonAsync($"/api/v1/sources/erp/runs/{older.GetProperty("runId").GetInt64()}");
        Assert.Equal("succeeded", detail.GetProperty("outcome").GetString());
        Assert.Equal(3, detail.GetProperty("items").GetArrayLength());
        using var elsewhere = await world.Admin.GetAsync($"/api/v1/sources/crm/runs/{older.GetProperty("runId").GetInt64()}");
        Assert.Equal(HttpStatusCode.NotFound, elsewhere.StatusCode);
        using var badPage = await world.Admin.GetAsync("/api/v1/sources/erp/backups?limit=0");
        Assert.Equal(HttpStatusCode.BadRequest, badPage.StatusCode);
    }

    [Fact]
    public async Task APermanentWarningCannotBeAcknowledgedAndStaysUnacknowledged()
    {
        await using var world = await ApiWorld.CreateAsync();
        await world.CreateTargetAsync("vault");
        await world.CreateSourceAsync("erp");
        world.Engine.PreflightChecks.Add(new PreflightCheck("fake.direct-write", CheckStatus.Warning, "fake.direct-write-unencrypted") { Permanent = true });

        using var preflight = await world.Admin.PostAsync("/api/v1/sources/erp/preflight");
        await world.WaitForOperationAsync((await preflight.Body()).GetProperty("id").GetString()!);
        var checks = await world.Admin.JsonAsync("/api/v1/sources/erp/checks");
        var permanent = checks.GetProperty("result").GetProperty("checks").EnumerateArray().Single(c => c.GetProperty("finding").GetString() == "fake.direct-write-unencrypted");

        Assert.False(permanent.GetProperty("acknowledgeable").GetBoolean());
        using var refused = await world.Admin.PostAsync("/api/v1/sources/erp/checks/acknowledgements", new { kind = "fake.direct-write", finding = "fake.direct-write-unencrypted" });
        Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
        Assert.Equal("source.check-not-acknowledgeable", await refused.Code());
        Assert.Equal(1, (await world.Admin.JsonAsync("/api/v1/sources/erp/checks")).GetProperty("summary").GetProperty("unacknowledged").GetInt32());
    }

    [Fact]
    public async Task ChecksOfASavedSourceAreKeptAndWarningsCanBeAcknowledged()
    {
        await using var world = await ApiWorld.CreateAsync();
        await world.CreateTargetAsync("vault");
        await world.CreateSourceAsync("erp");
        world.Engine.PreflightChecks.Add(new PreflightCheck(PreflightCheckKinds.DiskSpace, CheckStatus.Warning, PreflightFindings.DiskSpaceLowForRetention));

        var empty = await world.Admin.JsonAsync("/api/v1/sources/erp/checks");
        Assert.True(Absent(empty, "runUtc"));

        using var preflight = await world.Admin.PostAsync("/api/v1/sources/erp/preflight");
        await world.WaitForOperationAsync((await preflight.Body()).GetProperty("id").GetString()!);
        var checks = await world.Admin.JsonAsync("/api/v1/sources/erp/checks");
        Assert.Equal("admin", checks.GetProperty("startedBy").GetString());
        Assert.Equal(1, checks.GetProperty("summary").GetProperty("unacknowledged").GetInt32());
        Assert.Contains(checks.GetProperty("result").GetProperty("checks").EnumerateArray(), c => c.GetProperty("finding").GetString() == PreflightFindings.DiskSpaceLowForRetention);

        using var refused = await world.Admin.PostAsync("/api/v1/sources/erp/checks/acknowledgements", new { kind = PreflightCheckKinds.Connection, finding = PreflightFindings.Connected });
        Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
        Assert.Equal("source.check-not-acknowledgeable", await refused.Code());
        using var acknowledged = await world.Admin.PostAsync("/api/v1/sources/erp/checks/acknowledgements", new { kind = PreflightCheckKinds.DiskSpace, finding = PreflightFindings.DiskSpaceLowForRetention });
        Assert.Equal(HttpStatusCode.OK, acknowledged.StatusCode);
        var body = await acknowledged.Body();
        Assert.Equal(0, body.GetProperty("summary").GetProperty("unacknowledged").GetInt32());
        Assert.Equal("admin", Assert.Single(body.GetProperty("acknowledgements").EnumerateArray()).GetProperty("acknowledgedBy").GetString());
        var audit = await world.Factory.AuditAsync();
        Assert.Contains(audit, a => a.Action == "source.check-acknowledged" && a.Outcome == AuditOutcome.Success && a.TargetId == "erp");
        Assert.Contains(audit, a => a.Action == "source.check-acknowledged" && a.Outcome == AuditOutcome.Failure);
        var protection = await world.Admin.JsonAsync("/api/v1/sources/erp/protection");
        Assert.Equal(0, protection.GetProperty("checks").GetProperty("unacknowledged").GetInt32());
    }
}
