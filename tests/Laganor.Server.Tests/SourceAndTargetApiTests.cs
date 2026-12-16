using System.Net;
using System.Text.Json;
using Laganor.Core.Secrets;
using Laganor.Core.Tests.Fakes;
using Laganor.Storage.Contract;
using Xunit;

namespace Laganor.Server.Tests;

public sealed class SourceAndTargetApiTests
{
    [Fact]
    public async Task EnginesAndStorageKindsDescribeThemselves()
    {
        await using var world = await ApiWorld.CreateAsync();

        var engines = await world.Admin.JsonAsync("/api/v1/engines");
        var kinds = await world.Admin.JsonAsync("/api/v1/storage-kinds");

        var sqlServer = engines.EnumerateArray().Single(e => e.GetProperty("id").GetString() == "sqlserver");
        Assert.True(sqlServer.GetProperty("supportsProvisioning").GetBoolean());
        Assert.Contains(sqlServer.GetProperty("settings").EnumerateArray(), s => s.GetProperty("name").GetString() == "TrustServerCertificate" && s.GetProperty("type").GetString() == "boolean");
        var postgres = engines.EnumerateArray().Single(e => e.GetProperty("id").GetString() == "postgresql");
        Assert.True(postgres.GetProperty("supportsGlobalsRestore").GetBoolean());
        Assert.Contains(postgres.GetProperty("settings").EnumerateArray(), s => s.GetProperty("name").GetString() == "RestoreJobs" && s.GetProperty("restoreOption").GetBoolean());
        Assert.Contains(engines.EnumerateArray(), e => e.GetProperty("id").GetString() == FakeEngine.GlobalsId);
        var s3 = kinds.EnumerateArray().Single(k => k.GetProperty("kind").GetString() == "s3");
        Assert.Equal(["secret-access-key", "session-token"], s3.GetProperty("secretNames").EnumerateArray().Select(n => n.GetString()));
        var lockMode = s3.GetProperty("settings").EnumerateArray().Single(s => s.GetProperty("name").GetString() == "objectLockMode");
        Assert.Equal("choice", lockMode.GetProperty("type").GetString());
        Assert.Contains("compliance", lockMode.GetProperty("allowedValues").EnumerateArray().Select(v => v.GetString()));
        Assert.Contains(kinds.EnumerateArray(), k => k.GetProperty("kind").GetString() == "filesystem");
    }

    [Fact]
    public async Task SourcesSupportTheFullLifecycleWithConcurrencyAndWriteOnlyPasswords()
    {
        await using var world = await ApiWorld.CreateAsync();
        var created = await world.CreateSourceAsync("erp");

        Assert.Equal("erp", created.GetProperty("id").GetString());
        using (var withSettings = await world.Admin.PutAsync("/api/v1/sources/erp", new { engineSettings = new Dictionary<string, string> { ["IntegratedSecurity"] = "false" } }, "\"1\""))
        {
            Assert.Equal("false", (await withSettings.Body()).GetProperty("engineSettings").GetProperty("IntegratedSecurity").GetString());
        }

        Assert.Equal("password", created.GetProperty("secrets")[0].GetProperty("name").GetString());
        Assert.True(created.GetProperty("secrets")[0].GetProperty("set").GetBoolean());
        Assert.DoesNotContain(ApiWorld.SourcePassword, created.ToString(), StringComparison.Ordinal);
        Assert.Equal(ApiWorld.SourcePassword, world.Factory.Service<ISecretStore>().GetString("db-password-erp"));

        using var get = await world.Admin.GetAsync("/api/v1/sources/erp");
        var etag = get.ETag();
        Assert.Equal("\"2\"", etag);

        using var noIfMatch = await world.Admin.PutAsync("/api/v1/sources/erp", new { name = "ERP" }, null);
        Assert.Equal(HttpStatusCode.PreconditionRequired, noIfMatch.StatusCode);
        using (var withCron = await world.Admin.PutAsync("/api/v1/sources/erp", new { name = "ERP", cron = "0 0 3 * * ?" }, etag))
        {
            Assert.Equal(HttpStatusCode.BadRequest, withCron.StatusCode);
            Assert.Contains("\"cron\"", (await withCron.Body()).ToString(), StringComparison.Ordinal);
        }

        using var updated = await world.Admin.PutAsync("/api/v1/sources/erp", new { name = "ERP" }, etag);
        Assert.Equal(HttpStatusCode.OK, updated.StatusCode);
        Assert.Equal("ERP", (await updated.Body()).GetProperty("name").GetString());
        using var stale = await world.Admin.PutAsync("/api/v1/sources/erp", new { name = "Stale" }, etag);
        Assert.Equal(HttpStatusCode.PreconditionFailed, stale.StatusCode);
        Assert.Equal("api.precondition-failed", await stale.Code());

        using var disabled = await world.Admin.PostAsync("/api/v1/sources/erp/disable", null, updated.ETag());
        Assert.False((await disabled.Body()).GetProperty("enabled").GetBoolean());
        using var enabled = await world.Admin.PostAsync("/api/v1/sources/erp/enable", null, disabled.ETag());
        Assert.True((await enabled.Body()).GetProperty("enabled").GetBoolean());

        using var clearPassword = await world.Admin.PutAsync("/api/v1/sources/erp", new { password = "" }, enabled.ETag());
        Assert.False((await clearPassword.Body()).GetProperty("secrets")[0].GetProperty("set").GetBoolean());

        using var duplicate = await world.Admin.PostAsync("/api/v1/sources", new { id = "erp", name = "Other", engine = FakeEngine.GlobalsId });
        Assert.Equal(HttpStatusCode.Conflict, duplicate.StatusCode);
        Assert.Equal("persistence.already-exists", await duplicate.Code());

        using var deleted = await world.Admin.DeleteAsync("/api/v1/sources/erp", clearPassword.ETag());
        Assert.Equal(HttpStatusCode.NoContent, deleted.StatusCode);
        using var gone = await world.Admin.GetAsync("/api/v1/sources/erp");
        Assert.Equal(HttpStatusCode.NotFound, gone.StatusCode);
        Assert.Equal("api.not-found", await gone.Code());

        var audit = await world.Factory.AuditAsync();
        foreach (var action in new[] { "source.created", "source.updated", "source.disabled", "source.enabled", "source.deleted" })
        {
            Assert.Contains(audit, a => a.Action == action && a.Actor.Name == "admin" && a.TargetId == "erp");
        }
    }

    [Fact]
    public async Task SourceValidationReportsFieldPaths()
    {
        await using var world = await ApiWorld.CreateAsync();

        using var unknownEngine = await world.Admin.PostAsync("/api/v1/sources", new { name = "x", engine = "nosuch" });
        using var badSettings = await world.Admin.PostAsync("/api/v1/sources", new
        {
            name = "pg",
            engine = "postgresql",
            engineSettings = new Dictionary<string, string> { ["SslMode"] = "sometimes", ["RestoreJobs"] = "999", ["Bogus"] = "1" },
        });
        using var badCron = await world.Admin.PostAsync("/api/v1/sources", new { name = "y", engine = FakeEngine.GlobalsId, cron = "never" });
        using var unknownProperty = await world.Admin.PostAsync("/api/v1/sources", new { name = "z", engine = FakeEngine.GlobalsId, color = "red" });

        Assert.Equal([("engine", "core.unknown-engine")], await Fields(unknownEngine));
        Assert.Equal(
            [("engineSettings.Bogus", "api.value-not-allowed"), ("engineSettings.RestoreJobs", "persistence.value-out-of-range"), ("engineSettings.SslMode", "persistence.value-invalid-format")],
            (await Fields(badSettings)).Order());
        Assert.Equal([("cron", "persistence.value-invalid-format")], await Fields(badCron));
        Assert.Equal("api.request-body-invalid", await unknownProperty.Code());
    }

    [Fact]
    public async Task AnUnsavedTestUsesTheStoredPasswordOnlyForTheSavedServer()
    {
        await using var world = await ApiWorld.CreateAsync();
        await world.CreateSourceAsync("erp");

        await PostJsonAsync(world.Admin, "/api/v1/sources/test-connection", new { id = "erp", name = "x", engine = FakeEngine.GlobalsId, connection = new { host = "attacker.example", port = 5000, userName = "backup" } });
        var elsewhere = world.Engine.Tested.Last();
        await PostJsonAsync(world.Admin, "/api/v1/sources/test-connection", new { id = "erp", name = "x", engine = FakeEngine.GlobalsId, connection = new { host = "db.example", port = 5000, userName = "other" } });
        var otherUser = world.Engine.Tested.Last();
        await PostJsonAsync(world.Admin, "/api/v1/sources/test-connection", new { id = "erp", name = "x", engine = FakeEngine.GlobalsId, connection = new { host = "DB.example", port = 5000, userName = "backup" } });
        var same = world.Engine.Tested.Last();

        Assert.Equal("-unsaved-", elsewhere.Id);
        Assert.Equal("-unsaved-", otherUser.Id);
        Assert.Equal("erp", same.Id);
    }

    [Fact]
    public async Task ConnectionTestsUnitsAndProvisioningWork()
    {
        await using var world = await ApiWorld.CreateAsync();
        await world.CreateSourceAsync("erp");

        var saved = await PostJsonAsync(world.Admin, "/api/v1/sources/erp/test-connection", null);
        var unsaved = await PostJsonAsync(world.Admin, "/api/v1/sources/test-connection", new { name = "draft", engine = FakeEngine.GlobalsId, connection = new { host = "h", userName = "u" }, password = "transient-password-9" });
        var units = await world.Admin.JsonAsync("/api/v1/sources/erp/units");

        Assert.True(saved.GetProperty("success").GetBoolean());
        Assert.True(unsaved.GetProperty("success").GetBoolean());
        Assert.Equal("1.0", units.GetProperty("environment").GetProperty("productVersion").GetString());
        var names = units.GetProperty("units").EnumerateArray().Select(u => (u.GetProperty("name").GetString(), u.GetProperty("kind").GetString(), u.GetProperty("selected").GetBoolean())).ToList();
        Assert.Contains(("sales", "database", true), names);
        Assert.Contains(("@globals", "globals", true), names);

        using var unsupported = await world.Admin.PostAsync("/api/v1/sources/erp/provision", new { adminUserName = "sa", adminPassword = "admin-secret-for-provisioning" });
        Assert.Equal(HttpStatusCode.Conflict, unsupported.StatusCode);
        Assert.Equal("core.capability-not-supported", await unsupported.Code());
        using var missingAdmin = await world.Admin.PostAsync("/api/v1/sources/erp/provision", new { });
        Assert.Equal([("adminUserName", "persistence.value-required")], await Fields(missingAdmin));
    }

    [Fact]
    public async Task StorageTargetsSupportTheLifecycleWithWriteOnlySecretsAndValidation()
    {
        await using var world = await ApiWorld.CreateAsync();

        var created = await world.CreateTargetAsync("vault", new Dictionary<string, string> { [InMemoryStorageProvider.AccessSecretName] = ApiWorld.TargetSecret });
        Assert.DoesNotContain(ApiWorld.TargetSecret, created.ToString(), StringComparison.Ordinal);
        Assert.True(created.GetProperty("secrets")[0].GetProperty("set").GetBoolean());
        Assert.Equal("vault", created.GetProperty("settings").GetProperty("bucket").GetString());

        using var unknownSecret = await world.Admin.PostAsync("/api/v1/storage-targets", new { id = "x", name = "x", kind = "memory", settings = new { bucket = "x" }, secrets = new { password = "p" } });
        Assert.Equal([("secrets.password", "api.secret-unknown")], await Fields(unknownSecret));
        using var secretInSettings = await world.Admin.PostAsync("/api/v1/storage-targets", new { id = "y", name = "y", kind = "memory", settings = new { bucket = "y", password = "p" } });
        Assert.Contains(("settings.password", "storage.secret-value-not-allowed"), await Fields(secretInSettings));

        var validation = await PostJsonAsync(world.Admin, "/api/v1/storage-targets/validate", new { name = "draft", kind = "memory", settings = new { color = "red" } });
        Assert.False(validation.GetProperty("valid").GetBoolean());
        Assert.Contains(validation.GetProperty("diagnostics").EnumerateArray(), d => d.GetProperty("code").GetString() == "memory.bucket-required" && d.GetProperty("severity").GetString() == "error");
        var s3Warning = await PostJsonAsync(world.Admin, "/api/v1/storage-targets/validate", new
        {
            name = "s3",
            kind = "s3",
            settings = new Dictionary<string, object> { ["bucket"] = "backups", ["accessKeyId"] = "AKIA", ["verifyTls"] = false, ["endpoint"] = "https:" + "/" + "/minio.lan" },
        });
        Assert.True(s3Warning.GetProperty("valid").GetBoolean(), s3Warning.ToString());
        Assert.Contains(s3Warning.GetProperty("diagnostics").EnumerateArray(), d => d.GetProperty("code").GetString() == "s3.tls-verification-disabled" && d.GetProperty("severity").GetString() == "warning");

        using var get = await world.Admin.GetAsync("/api/v1/storage-targets/vault");
        using var updated = await world.Admin.PutAsync("/api/v1/storage-targets/vault", new { name = "Vault 2", secrets = new Dictionary<string, string?> { [InMemoryStorageProvider.AccessSecretName] = "" } }, get.ETag());
        var body = await updated.Body();
        Assert.Equal("Vault 2", body.GetProperty("name").GetString());
        Assert.False(body.GetProperty("secrets")[0].GetProperty("set").GetBoolean());
        using var stale = await world.Admin.PutAsync("/api/v1/storage-targets/vault", new { name = "Vault 3" }, get.ETag());
        Assert.Equal(HttpStatusCode.PreconditionFailed, stale.StatusCode);
        using var disabled = await world.Admin.PostAsync("/api/v1/storage-targets/vault/disable", null, updated.ETag());
        Assert.False((await disabled.Body()).GetProperty("enabled").GetBoolean());
        using var deleted = await world.Admin.DeleteAsync("/api/v1/storage-targets/vault", disabled.ETag());
        Assert.Equal(HttpStatusCode.NoContent, deleted.StatusCode);
        using var gone = await world.Admin.GetAsync("/api/v1/storage-targets/vault");
        Assert.Equal(HttpStatusCode.NotFound, gone.StatusCode);
    }

    [Fact]
    public async Task SettingsSectionsAreReadValidatedAndUpdatedWithConcurrency()
    {
        await using var world = await ApiWorld.CreateAsync();

        var sections = await world.Admin.JsonAsync("/api/v1/settings");
        Assert.Contains(sections.EnumerateArray(), s => s.GetProperty("name").GetString() == "schedule");
        using var schedule = await world.Admin.GetAsync("/api/v1/settings/schedule");
        Assert.Equal("\"0\"", schedule.ETag());
        var value = await schedule.Body();

        using var invalid = await world.Admin.PutAsync("/api/v1/settings/schedule", new { enabled = true, cron = "nope", timeZone = "Mars/Base" }, schedule.ETag());
        Assert.Equal([("schedule.cron", "persistence.value-invalid-format"), ("schedule.timeZone", "persistence.value-invalid-format")], await Fields(invalid));
        using var updated = await world.Admin.PutAsync("/api/v1/settings/schedule", new { enabled = false, cron = value.GetProperty("cron").GetString(), timeZone = "UTC" }, schedule.ETag());
        Assert.Equal(HttpStatusCode.OK, updated.StatusCode);
        Assert.Equal("\"1\"", updated.ETag());
        using var stale = await world.Admin.PutAsync("/api/v1/settings/schedule", new { enabled = true, cron = value.GetProperty("cron").GetString(), timeZone = "UTC" }, schedule.ETag());
        Assert.Equal(HttpStatusCode.PreconditionFailed, stale.StatusCode);
        using var retention = await world.Admin.PutAsync("/api/v1/settings/retention", new { localDays = -1, remoteDays = 14, keepLastPerDatabase = 7 }, "\"0\"");
        Assert.Equal([("retention.localDays", "persistence.value-out-of-range")], await Fields(retention));
        Assert.Contains(await world.Factory.AuditAsync(), a => a.Action == "settings.updated" && a.TargetId == "schedule");
    }

    internal static async Task<List<(string Field, string Code)>> Fields(HttpResponseMessage response)
    {
        var body = await response.Body();
        Assert.True(response.StatusCode == HttpStatusCode.BadRequest, body.ToString());
        Assert.Equal("api.validation-failed", body.GetProperty("code").GetString());
        return [.. body.GetProperty("errors").EnumerateArray().Select(e => (e.GetProperty("field").GetString()!, e.GetProperty("code").GetString()!))];
    }

    internal static async Task<JsonElement> PostJsonAsync(ApiSession session, string path, object? body)
    {
        using var response = await session.PostAsync(path, body);
        var json = await response.Body();
        Assert.True(response.IsSuccessStatusCode, $"POST {path}: {(int)response.StatusCode} {json}");
        return json;
    }
}
