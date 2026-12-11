using System.Net;
using System.Text.Json;
using Laganor.Core.Catalog;
using Xunit;

namespace Laganor.Server.Tests;

public sealed class CatalogAndRestoreApiTests
{
    [Fact]
    public async Task TheCatalogIsListedFilteredAndShownWithCopiesAndMetadata()
    {
        await using var world = await BackedUpWorldAsync();

        var all = await world.Admin.JsonAsync("/api/v1/catalog/artifacts");
        var sales = await world.Admin.JsonAsync("/api/v1/catalog/artifacts?sourceId=erp&unit=sales&limit=1");
        var globals = await world.Admin.JsonAsync("/api/v1/catalog/artifacts?unitKind=globals");
        var onVault = await world.Admin.JsonAsync("/api/v1/catalog/artifacts?targetId=vault&state=committed&backupKind=full");
        var keyId = sales.GetProperty("items")[0].GetProperty("keyId").GetString();
        var byKey = await world.Admin.JsonAsync("/api/v1/catalog/artifacts?keyId=" + keyId);
        var none = await world.Admin.JsonAsync("/api/v1/catalog/artifacts?from=2000-01-01T00:00:00Z&to=2000-01-02T00:00:00Z");

        Assert.Equal(6, all.GetProperty("total").GetInt32());
        Assert.Equal(2, sales.GetProperty("total").GetInt32());
        Assert.Single(sales.GetProperty("items").EnumerateArray());
        Assert.Equal(2, globals.GetProperty("total").GetInt32());
        Assert.Equal(6, onVault.GetProperty("total").GetInt32());
        Assert.Equal(6, byKey.GetProperty("total").GetInt32());
        Assert.Equal(0, none.GetProperty("total").GetInt32());
        var starts = all.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("startedUtc").GetDateTimeOffset()).ToList();
        Assert.Equal(starts.OrderDescending(), starts);

        var id = sales.GetProperty("items")[0].GetProperty("id").GetString()!;
        var artifact = await world.Admin.JsonAsync("/api/v1/catalog/artifacts/" + id);
        Assert.Equal(2, artifact.GetProperty("copies").GetArrayLength());
        Assert.Equal(JsonValueKind.Object, artifact.GetProperty("engineMetadata").ValueKind);
        using var missing = await world.Admin.GetAsync("/api/v1/catalog/artifacts/missing");
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        using var badState = await world.Admin.GetAsync("/api/v1/catalog/artifacts?state=lost");
        Assert.Equal(HttpStatusCode.BadRequest, badState.StatusCode);
        using var badRange = await world.Admin.GetAsync("/api/v1/catalog/artifacts?from=2001-01-01T00:00:00Z&to=2000-01-01T00:00:00Z");
        Assert.Equal(HttpStatusCode.BadRequest, badRange.StatusCode);
    }

    [Fact]
    public async Task TheContextOfABackupNamesItsRunAndWhyItIsKept()
    {
        await using var world = await BackedUpWorldAsync();
        var sales = (await world.Admin.JsonAsync("/api/v1/catalog/artifacts?unit=sales")).GetProperty("items").EnumerateArray().ToList();
        var newest = sales[0].GetProperty("id").GetString()!;

        var context = await world.Admin.JsonAsync($"/api/v1/catalog/artifacts/{newest}/context");

        Assert.True(context.GetProperty("runId").GetInt64() > 0);
        Assert.Equal("admin", context.GetProperty("startedBy").GetString());
        Assert.False(context.TryGetProperty("parentArtifactId", out _));
        Assert.Empty(context.GetProperty("dependents").EnumerateArray());
        var kept = context.GetProperty("retention").EnumerateArray().ToList();
        Assert.Equal(2, kept.Count);
        Assert.All(kept, k => Assert.True(k.GetProperty("retention").GetProperty("newest").GetBoolean()));
        using var missing = await world.Admin.GetAsync("/api/v1/catalog/artifacts/missing/context");
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
    }

    [Fact]
    public async Task ADecryptedBackupIsPreparedAndDownloadedOnceByTheAdministratorWhoAskedForIt()
    {
        await using var world = await BackedUpWorldAsync();
        var sales = (await world.Admin.JsonAsync("/api/v1/catalog/artifacts?unit=sales")).GetProperty("items").EnumerateArray().ToList();
        var id = sales[0].GetProperty("id").GetString()!;
        var size = sales[0].GetProperty("plaintextSize").GetInt64();
        Assert.Equal("zstd", sales[0].GetProperty("compression").GetString());
        Assert.True(sales[0].GetProperty("decodedSize").GetInt64() > 0);

        var prepared = await StartAsync(world, $"/api/v1/catalog/artifacts/{id}/download", null);
        Assert.Equal("succeeded", prepared.GetProperty("state").GetString());
        var result = prepared.GetProperty("result");
        Assert.Equal(size, result.GetProperty("size").GetInt64());
        var downloadId = result.GetProperty("downloadId").GetString()!;

        await world.Admin.PostAsync("/api/v1/users", new { userName = "second", password = "second-admin-password-1", role = "administrator" });
        using var other = await world.Factory.SignInAsync("second", "second-admin-password-1");
        using var notTheirs = await other.GetAsync("/api/v1/catalog/downloads/" + downloadId);
        Assert.Equal(HttpStatusCode.NotFound, notTheirs.StatusCode);

        using var download = await world.Admin.GetAsync("/api/v1/catalog/downloads/" + downloadId);
        Assert.Equal(HttpStatusCode.OK, download.StatusCode);
        var bytes = await download.Content.ReadAsByteArrayAsync(TestContext.Current.CancellationToken);
        Assert.Equal(size, bytes.LongLength);
        Assert.Equal(sales[0].GetProperty("plaintextSha256").GetString(), Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes)), ignoreCase: true);
        Assert.Equal("no-store", download.Headers.CacheControl?.ToString());

        using var again = await world.Admin.GetAsync("/api/v1/catalog/downloads/" + downloadId);
        Assert.Equal(HttpStatusCode.NotFound, again.StatusCode);
        var leftovers = Directory.Exists(world.Factory.Service<Laganor.Core.AppPaths>().TemporaryDirectory) ? Directory.GetFiles(world.Factory.Service<Laganor.Core.AppPaths>().TemporaryDirectory, "download-*") : [];
        Assert.Empty(leftovers);

        var audit = await world.Factory.AuditAsync();
        Assert.Contains(audit, a => a.Action == "catalog.download-prepared" && a.TargetId == id && a.Actor.Name == "admin");
        Assert.Contains(audit, a => a.Action == "catalog.artifact-downloaded" && a.TargetId == id);
    }

    [Fact]
    public async Task ABackupIsCopiedToAnotherTargetAndTheNewCopyVerifies()
    {
        await using var world = await BackedUpWorldAsync();
        await world.CreateTargetAsync("archive");
        var id = (await world.Admin.JsonAsync("/api/v1/catalog/artifacts?unit=sales")).GetProperty("items")[0].GetProperty("id").GetString()!;

        using var unknown = await world.Admin.PostAsync($"/api/v1/catalog/artifacts/{id}/copies/nowhere", null);
        Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
        using var sameTarget = await world.Admin.PostAsync($"/api/v1/catalog/artifacts/{id}/copies/offsite", new { fromTargetId = "offsite" });
        Assert.Equal(HttpStatusCode.Conflict, sameTarget.StatusCode);
        Assert.Equal("core.copy-same-target", (await sameTarget.Body()).GetProperty("code").GetString());
        using var notASource = await world.Admin.PostAsync($"/api/v1/catalog/artifacts/{id}/copies/archive", new { fromTargetId = "archive" });
        Assert.Equal(HttpStatusCode.BadRequest, notASource.StatusCode);
        using var alreadyThere = await world.Admin.PostAsync($"/api/v1/catalog/artifacts/{id}/copies/offsite", null);
        Assert.Equal(HttpStatusCode.Conflict, alreadyThere.StatusCode);
        Assert.Equal("core.copy-already-there", (await alreadyThere.Body()).GetProperty("code").GetString());

        var copied = await StartAsync(world, $"/api/v1/catalog/artifacts/{id}/copies/archive", new { fromTargetId = "offsite" });
        Assert.Equal("copy", copied.GetProperty("kind").GetString());
        Assert.Equal("offsite", copied.GetProperty("result").GetProperty("fromTargetId").GetString());
        Assert.Equal("archive", copied.GetProperty("result").GetProperty("toTargetId").GetString());

        var artifact = await world.Admin.JsonAsync("/api/v1/catalog/artifacts/" + id);
        var copy = artifact.GetProperty("copies").EnumerateArray().Single(c => c.GetProperty("targetId").GetString() == "archive");
        Assert.Equal("committed", copy.GetProperty("state").GetString());
        Assert.Equal(copied.GetProperty("result").GetProperty("size").GetInt64(), copy.GetProperty("ciphertextSize").GetInt64());
        Assert.False(copy.TryGetProperty("verifiedUtc", out _));

        var verify = await StartAsync(world, $"/api/v1/catalog/artifacts/{id}/copies/archive/verify", null);
        Assert.True(verify.GetProperty("result").GetProperty("passed").GetBoolean(), verify.ToString());
        Assert.Equal("archive", verify.GetProperty("result").GetProperty("usedTargetId").GetString());
        var verified = (await world.Admin.JsonAsync("/api/v1/catalog/artifacts/" + id)).GetProperty("copies").EnumerateArray().ToList();
        Assert.True(verified.Single(c => c.GetProperty("targetId").GetString() == "archive").TryGetProperty("verifiedUtc", out _));
        Assert.False(verified.Single(c => c.GetProperty("targetId").GetString() == "offsite").TryGetProperty("verifiedUtc", out _));

        using var again = await world.Admin.PostAsync($"/api/v1/catalog/artifacts/{id}/copies/archive", null);
        Assert.Equal(HttpStatusCode.Conflict, again.StatusCode);
        var temporary = world.Factory.Service<Laganor.Core.AppPaths>().TemporaryDirectory;
        Assert.Empty(Directory.Exists(temporary) ? Directory.GetFiles(temporary, "copy-*") : []);
        Assert.Contains(await world.Factory.AuditAsync(), a => a.Action == "catalog.copy-started" && a.TargetId == id && a.Actor.Name == "admin");
    }

    [Fact]
    public async Task ACopyToATargetThatIsSwitchedOffIsRefused()
    {
        await using var world = await BackedUpWorldAsync();
        await world.CreateTargetAsync("archive");
        using var target = await world.Admin.GetAsync("/api/v1/storage-targets/archive");
        using var disabled = await world.Admin.PostAsync("/api/v1/storage-targets/archive/disable", null, target.ETag());
        Assert.True(disabled.IsSuccessStatusCode, (await disabled.Body()).ToString());
        var id = (await world.Admin.JsonAsync("/api/v1/catalog/artifacts?unit=sales")).GetProperty("items")[0].GetProperty("id").GetString()!;

        using var refused = await world.Admin.PostAsync($"/api/v1/catalog/artifacts/{id}/copies/archive", null);

        Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
        Assert.Equal("storage.target-disabled", (await refused.Body()).GetProperty("code").GetString());
    }

    [Fact]
    public async Task DecryptedLeftoversInThePrivateTemporaryFolderAreRemovedAtStartUp()
    {
        using var home = new TempHome();
        await using (var first = new LaganorFactory(home))
        {
            (await first.CompleteSetupAsync()).Dispose();
        }

        var temporary = Path.Combine(home.Private, "tmp");
        Directory.CreateDirectory(temporary);
        var download = Path.Combine(temporary, "download-0123456789abcdef");
        var copy = Path.Combine(temporary, "copy-0123456789abcdef");
        var unrelated = Path.Combine(temporary, "unrelated");
        foreach (var path in new[] { download, copy, unrelated })
        {
            await File.WriteAllTextAsync(path, "left behind", TestContext.Current.CancellationToken);
        }

        await using var second = new LaganorFactory(home);
        using var started = await second.Anonymous().GetAsync("/healthz");

        Assert.False(File.Exists(download));
        Assert.False(File.Exists(copy));
        Assert.True(File.Exists(unrelated));
    }

    [Fact]
    public async Task AHeldBackupCannotBeDeletedUntilItIsReleased()
    {
        await using var world = await BackedUpWorldAsync();
        var sales = (await world.Admin.JsonAsync("/api/v1/catalog/artifacts?unit=sales")).GetProperty("items").EnumerateArray().ToList();
        var older = sales[1].GetProperty("id").GetString()!;
        Assert.False(sales[1].TryGetProperty("heldUtc", out _));

        using var hold = await world.Admin.PutAsync($"/api/v1/catalog/artifacts/{older}/hold", new { }, null);
        var held = await hold.Body();
        Assert.Equal(HttpStatusCode.OK, hold.StatusCode);
        Assert.Equal("admin", held.GetProperty("heldBy").GetString());
        Assert.True(held.TryGetProperty("heldUtc", out _));

        using var refused = await world.Admin.DeleteAsync("/api/v1/catalog/artifacts/" + older);
        Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
        Assert.Equal("catalog.artifact-held", await refused.Code());
        using var refusedCopy = await world.Admin.DeleteAsync($"/api/v1/catalog/artifacts/{older}/copies/offsite");
        Assert.Equal("catalog.artifact-held", await refusedCopy.Code());

        using var release = await world.Admin.DeleteAsync($"/api/v1/catalog/artifacts/{older}/hold");
        Assert.False((await release.Body()).TryGetProperty("heldUtc", out _));
        using var deleted = await world.Admin.DeleteAsync("/api/v1/catalog/artifacts/" + older);
        Assert.Equal(HttpStatusCode.OK, deleted.StatusCode);
        using var missing = await world.Admin.PutAsync("/api/v1/catalog/artifacts/missing/hold", new { }, null);
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);

        var audit = await world.Factory.AuditAsync();
        Assert.Contains(audit, a => a.Action == "catalog.hold-set" && a.TargetId == older && a.Actor.Name == "admin");
        Assert.Contains(audit, a => a.Action == "catalog.hold-released" && a.TargetId == older);
        Assert.Contains(audit, a => a.Action == "catalog.delete-refused" && a.TargetId == older);
    }

    [Fact]
    public async Task EarlyDeletionProtectsTheNewestBackupAndImmutableCopies()
    {
        await using var world = await BackedUpWorldAsync();
        var sales = (await world.Admin.JsonAsync("/api/v1/catalog/artifacts?unit=sales")).GetProperty("items").EnumerateArray().ToList();
        var newest = sales[0].GetProperty("id").GetString()!;
        var older = sales[1].GetProperty("id").GetString()!;

        using var protectedNewest = await world.Admin.DeleteAsync("/api/v1/catalog/artifacts/" + newest);
        Assert.Equal(HttpStatusCode.Conflict, protectedNewest.StatusCode);
        Assert.Equal("catalog.newest-artifact-protected", await protectedNewest.Code());
        using var oneCopyOfNewest = await world.Admin.DeleteAsync($"/api/v1/catalog/artifacts/{newest}/copies/offsite");
        Assert.Equal(HttpStatusCode.OK, oneCopyOfNewest.StatusCode);
        using var lastCopyOfNewest = await world.Admin.DeleteAsync($"/api/v1/catalog/artifacts/{newest}/copies/vault");
        Assert.Equal("catalog.newest-artifact-protected", await lastCopyOfNewest.Code());

        var catalog = world.Factory.Service<IBackupCatalog>();
        var lockedUntil = world.Factory.Time.GetUtcNow().AddDays(30);
        var copy = (await catalog.GetCopiesAsync(older, TestContext.Current.CancellationToken)).Single(c => c.TargetId == "vault");
        await catalog.UpsertCopyAsync(copy with { RetainUntilUtc = lockedUntil }, TestContext.Current.CancellationToken);
        using var immutable = await world.Admin.DeleteAsync($"/api/v1/catalog/artifacts/{older}/copies/vault");
        Assert.Equal(HttpStatusCode.Conflict, immutable.StatusCode);
        var problem = await immutable.Body();
        Assert.Equal("catalog.copy-immutable", problem.GetProperty("code").GetString());
        Assert.Equal(lockedUntil, problem.GetProperty("retainUntilUtc").GetDateTimeOffset());

        using var deleted = await world.Admin.DeleteAsync($"/api/v1/catalog/artifacts/{older}/copies/offsite");
        Assert.Equal(["offsite"], (await deleted.Body()).GetProperty("deletedTargets").EnumerateArray().Select(t => t.GetString()));
        var after = await world.Admin.JsonAsync("/api/v1/catalog/artifacts/" + older);
        Assert.Equal("deleted", after.GetProperty("copies").EnumerateArray().Single(c => c.GetProperty("targetId").GetString() == "offsite").GetProperty("state").GetString());
        using var missing = await world.Admin.DeleteAsync("/api/v1/catalog/artifacts/missing");
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);

        var audit = await world.Factory.AuditAsync();
        Assert.Contains(audit, a => a.Action == "catalog.copy-deleted" && a.TargetId == older + "@offsite" && a.Actor.Name == "admin");
        Assert.Contains(audit, a => a.Action == "catalog.delete-refused" && a.TargetId == newest);
    }

    [Fact]
    public async Task VerificationRetentionSweepAndRebuildRunAsOperations()
    {
        await using var world = await BackedUpWorldAsync();
        var id = (await world.Admin.JsonAsync("/api/v1/catalog/artifacts?unit=sales")).GetProperty("items")[0].GetProperty("id").GetString()!;

        var verify = await StartAsync(world, $"/api/v1/catalog/artifacts/{id}/copies/offsite/verify", null);
        Assert.True(verify.GetProperty("result").GetProperty("passed").GetBoolean(), verify.ToString());
        Assert.Equal("offsite", verify.GetProperty("result").GetProperty("usedTargetId").GetString());
        var retention = await StartAsync(world, "/api/v1/catalog/targets/vault/retention", null);
        Assert.Equal(0, retention.GetProperty("result").GetProperty("deleted").GetInt32());
        var sweep = await StartAsync(world, "/api/v1/catalog/targets/vault/sweep", new { gracePeriodHours = 0 });
        Assert.Equal(0, sweep.GetProperty("result").GetProperty("missingCopies").GetInt32());
        var rebuild = await StartAsync(world, "/api/v1/catalog/targets/vault/rebuild", null);
        Assert.Equal(6, rebuild.GetProperty("result").GetProperty("manifestsRead").GetInt32());

        using var operatorSession = await RunAndOperationTests.SignInOperatorAsync(world);
        using var deleteOrphans = await operatorSession.PostAsync("/api/v1/catalog/targets/vault/sweep", new { deleteOrphans = true });
        Assert.Equal(HttpStatusCode.Forbidden, deleteOrphans.StatusCode);
        using var missingTarget = await world.Admin.PostAsync("/api/v1/catalog/targets/missing/rebuild");
        Assert.Equal(HttpStatusCode.NotFound, missingTarget.StatusCode);
    }

    [Fact]
    public async Task DeletingATargetWithCopiesIsRefusedUnlessForcedAndThenMarksTheCopies()
    {
        await using var world = await BackedUpWorldAsync();
        using var get = await world.Admin.GetAsync("/api/v1/storage-targets/offsite");

        using var refused = await world.Admin.DeleteAsync("/api/v1/storage-targets/offsite", get.ETag());
        Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
        Assert.Equal("storage-target.has-copies", await refused.Code());
        using var forced = await world.Admin.DeleteAsync("/api/v1/storage-targets/offsite?force=true", get.ETag());
        Assert.Equal(HttpStatusCode.NoContent, forced.StatusCode);

        var missing = await world.Admin.JsonAsync("/api/v1/catalog/artifacts?targetId=offsite&state=missing");
        Assert.Equal(6, missing.GetProperty("total").GetInt32());
        var copy = missing.GetProperty("items")[0].GetProperty("copies").EnumerateArray().Single(c => c.GetProperty("targetId").GetString() == "offsite");
        Assert.Equal("storage.target-deleted", copy.GetProperty("errorCode").GetString());
        Assert.Contains(await world.Factory.AuditAsync(), a => a.Action == "catalog.copies-marked" && a.TargetId == "offsite" && a.Actor.Name == "admin");
    }

    [Fact]
    public async Task ArtifactsAreRestoredAsNewDatabasesAndGlobalsNeedTheirOwnConfirmedEndpoint()
    {
        await using var world = await BackedUpWorldAsync();
        var sales = (await world.Admin.JsonAsync("/api/v1/catalog/artifacts?unit=sales")).GetProperty("items")[0].GetProperty("id").GetString()!;
        var globals = (await world.Admin.JsonAsync("/api/v1/catalog/artifacts?unitKind=globals")).GetProperty("items")[0].GetProperty("id").GetString()!;
        using var operatorSession = await RunAndOperationTests.SignInOperatorAsync(world);

        using var started = await operatorSession.PostAsync("/api/v1/restores", new { artifactId = sales, sourceId = "erp", newDatabaseName = "sales_copy", preferredTargetId = "offsite" });
        Assert.Equal(HttpStatusCode.Accepted, started.StatusCode);
        var operation = await world.WaitForOperationAsync((await started.Body()).GetProperty("id").GetString()!);
        Assert.True(operation.GetProperty("state").GetString() == "succeeded", operation.ToString());
        Assert.Equal("sales_copy", operation.GetProperty("result").GetProperty("restoredDatabase").GetString());
        Assert.Equal("passed", operation.GetProperty("result").GetProperty("verification").GetString());
        Assert.Contains(world.Engine.Restored, r => r.Database == "sales_copy");
        var events = await world.ReadEventsAsync(operation.GetProperty("id").GetString()!);
        Assert.Contains(events, e => e.Type == "progress" && RunAndOperationTests.Data(e).GetProperty("phase").GetString() == "downloading");

        using var invalid = await operatorSession.PostAsync("/api/v1/restores", new { artifactId = sales });
        Assert.Equal(
            [("sourceId", "persistence.value-required"), ("newDatabaseName", "persistence.value-required")],
            await SourceAndTargetApiTests.Fields(invalid));
        using var globalsAsDatabase = await operatorSession.PostAsync("/api/v1/restores", new { artifactId = globals, sourceId = "erp", newDatabaseName = "g" });
        Assert.Equal("restore.artifact-not-restorable", await globalsAsDatabase.Code());
        using var operatorGlobals = await operatorSession.PostAsync("/api/v1/restores/globals", new { artifactId = globals, sourceId = "erp", confirmation = "erp" });
        Assert.Equal(HttpStatusCode.Forbidden, operatorGlobals.StatusCode);
        using var unconfirmed = await world.Admin.PostAsync("/api/v1/restores/globals", new { artifactId = globals, sourceId = "erp", confirmation = "yes" });
        Assert.Equal([("confirmation", "api.confirmation-required")], await SourceAndTargetApiTests.Fields(unconfirmed));
        using var unsupported = await world.Admin.PostAsync("/api/v1/restores/globals", new { artifactId = globals, sourceId = "erp", confirmation = "erp" });
        Assert.Equal(HttpStatusCode.Conflict, unsupported.StatusCode);
        Assert.Equal("restore.globals-unsupported", await unsupported.Code());
        using var missing = await operatorSession.PostAsync("/api/v1/restores", new { artifactId = "missing", sourceId = "erp", newDatabaseName = "x" });
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
    }

    [Fact]
    public void RestoreOptionsAreLimitedToTheEngineRestoreSettings()
    {
        var descriptors = Laganor.Engines.PostgreSql.PostgreSqlSettings.Descriptors;

        var errors = Laganor.Server.Api.EngineSettingRules.Validate(
                descriptors,
                new Dictionary<string, string> { ["RestoreJobs"] = "4", ["SslMode"] = "require", ["RestoreNoOwner"] = "maybe" },
                "options",
                restoreOnly: true)
            .ToList();

        Assert.Equal([("options.SslMode", "api.value-not-allowed"), ("options.RestoreNoOwner", "persistence.value-invalid-format")], errors);
    }

    internal static async Task<ApiWorld> BackedUpWorldAsync()
    {
        var world = await ApiWorld.CreateAsync();
        await world.CreateKeyAsync();
        await world.CreateTargetAsync("vault");
        await world.CreateTargetAsync("offsite");
        await world.CreateSourceAsync("erp");
        await world.BackupAsync("erp");
        world.Factory.Time.Advance(TimeSpan.FromMinutes(20));
        await world.BackupAsync("erp");
        return world;
    }

    private static async Task<JsonElement> StartAsync(ApiWorld world, string path, object? body)
    {
        using var response = await world.Admin.PostAsync(path, body);
        var json = await response.Body();
        Assert.True(response.StatusCode == HttpStatusCode.Accepted, json.ToString());
        var finished = await world.WaitForOperationAsync(json.GetProperty("id").GetString()!);
        Assert.True(finished.GetProperty("state").GetString() == "succeeded", finished.ToString());
        return finished;
    }
}
