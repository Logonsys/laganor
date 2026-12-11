using System.Net;
using System.Text.Json;
using Laganor.Core.Identity;
using Laganor.Core.Tests.Fakes;
using Laganor.Storage.Contract;
using Xunit;

namespace Laganor.Server.Tests;

public sealed class AdministrationApiTests
{
    private const string Passphrase = "escrow-passphrase-for-tests";

    [Fact]
    public async Task KeysAreCreatedRotatedEscrowedConfirmedAndImported()
    {
        await using var world = await ApiWorld.CreateAsync();
        Assert.Equal(0, (await world.Admin.JsonAsync("/api/v1/keys")).GetArrayLength());

        var first = await world.CreateKeyAsync();
        await world.CreateTargetAsync();
        await world.CreateSourceAsync("erp");
        await world.BackupAsync("erp");
        var second = await world.CreateKeyAsync();
        var keys = await world.Admin.JsonAsync("/api/v1/keys");
        Assert.Equal([(second, "active", 0), (first, "retired", 3)], keys.EnumerateArray().Select(k => (k.GetProperty("id").GetString(), k.GetProperty("state").GetString(), k.GetProperty("artifacts").GetInt32())));

        using var tooShort = await world.Admin.PostAsync($"/api/v1/keys/{first}/escrow", new { passphrase = "short" });
        Assert.Equal(HttpStatusCode.BadRequest, tooShort.StatusCode);
        Assert.Equal("core.key-escrow-passphrase-too-short", await tooShort.Code());
        var token = await AuthenticationTests.CreateTokenAsync(world.Admin, "keys");
        using var byToken = ApiSession.WithToken(world.Factory.RawClient(), token);
        using var tokenExport = await byToken.PostAsync($"/api/v1/keys/{first}/escrow", new { passphrase = Passphrase });
        Assert.Equal(HttpStatusCode.Forbidden, tokenExport.StatusCode);

        using var export = await world.Admin.PostAsync($"/api/v1/keys/{first}/escrow", new { passphrase = Passphrase });
        Assert.Equal(HttpStatusCode.OK, export.StatusCode);
        Assert.Equal("attachment", export.Content.Headers.ContentDisposition?.DispositionType);
        Assert.Equal("no-store", export.Headers.CacheControl?.ToString());
        var document = await export.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        Assert.Contains("laganor-key-escrow", document, StringComparison.Ordinal);
        using var otherExport = await world.Admin.PostAsync($"/api/v1/keys/{second}/escrow", new { passphrase = Passphrase });
        var otherDocument = await otherExport.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);

        using var wrongPassphrase = await world.Admin.PostAsync($"/api/v1/keys/{first}/escrow/confirm", new { document, passphrase = "not-the-passphrase" });
        Assert.Equal("core.key-escrow-wrong-passphrase", await wrongPassphrase.Code());
        using var wrongKey = await world.Admin.PostAsync($"/api/v1/keys/{first}/escrow/confirm", new { document = otherDocument, passphrase = Passphrase });
        Assert.Equal("core.key-escrow-key-id-mismatch", await wrongKey.Code());
        using var confirmed = await world.Admin.PostAsync($"/api/v1/keys/{first}/escrow/confirm", new { document, passphrase = Passphrase });
        var escrow = (await confirmed.Body()).GetProperty("escrow");
        Assert.Equal("admin", escrow.GetProperty("confirmedBy").GetString());
        Assert.Equal("admin", escrow.GetProperty("exportedBy").GetString());
        using var missingFields = await world.Admin.PostAsync($"/api/v1/keys/{first}/escrow/confirm", new { });
        Assert.Equal([("document", "persistence.value-required"), ("passphrase", "persistence.value-required")], await SourceAndTargetApiTests.Fields(missingFields));

        using var duplicate = await world.Admin.PostAsync("/api/v1/keys/import", new { document, passphrase = Passphrase });
        Assert.Equal(HttpStatusCode.Conflict, duplicate.StatusCode);
        Assert.Equal("core.keyring-key-exists", await duplicate.Code());
        using var missingKey = await world.Admin.PostAsync("/api/v1/keys/0000-0000-0000-0000-0000-0000-0000-0000/escrow/confirm", new { document, passphrase = Passphrase });
        Assert.Equal(HttpStatusCode.NotFound, missingKey.StatusCode);

        var audit = await world.Factory.AuditAsync();
        Assert.Contains(audit, a => a.Action == "key.created" && a.Actor.Name == "admin");
        Assert.Contains(audit, a => a.Action == "key.rotated");
        Assert.Contains(audit, a => a.Action == "key.escrow-exported" && a.TargetId == first);
        Assert.Contains(audit, a => a.Action == "key.escrow-confirmed" && a.TargetId == first && a.Outcome == Laganor.Persistence.Audit.AuditOutcome.Success);
        Assert.DoesNotContain(audit, a => (a.Detail ?? "").Contains(Passphrase, StringComparison.Ordinal));
    }

    [Fact]
    public async Task KeysCanBeImportedIntoAnotherInstallation()
    {
        await using var source = await ApiWorld.CreateAsync();
        var id = await source.CreateKeyAsync();
        using var export = await source.Admin.PostAsync($"/api/v1/keys/{id}/escrow", new { passphrase = Passphrase });
        var document = await export.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        await using var target = await ApiWorld.CreateAsync();

        using var imported = await target.Admin.PostAsync("/api/v1/keys/import", new { document, passphrase = Passphrase, activate = true });

        Assert.Equal(HttpStatusCode.Created, imported.StatusCode);
        var body = await imported.Body();
        Assert.Equal(id, body.GetProperty("id").GetString());
        Assert.Equal("active", body.GetProperty("state").GetString());
    }

    [Fact]
    public async Task TheAuditLogIsFilteredAndOperatorsSeeOnlyTheirOwnActions()
    {
        await using var world = await ApiWorld.CreateAsync();
        await world.CreateKeyAsync();
        await world.CreateTargetAsync();
        await world.CreateSourceAsync("erp");
        using var operatorSession = await RunAndOperationTests.SignInOperatorAsync(world);
        var run = await world.StartRunAsync("erp", operatorSession);
        await world.WaitForOperationAsync(run.GetProperty("id").GetString()!);

        var sources = await world.Admin.JsonAsync("/api/v1/audit?action=source.");
        var byTarget = await world.Admin.JsonAsync("/api/v1/audit?targetType=source&targetId=erp");
        var byActor = await world.Admin.JsonAsync("/api/v1/audit?actor=operator");
        var own = await operatorSession.JsonAsync("/api/v1/audit");
        var verification = await world.Admin.JsonAsync("/api/v1/audit/verification");
        var succeeded = await world.Admin.JsonAsync("/api/v1/audit?outcome=success");
        using var refusedSignIn = await world.Admin.PostAsync("/api/v1/auth/sign-in", new { userName = "admin", password = "not-the-password-0" });
        var failed = await world.Admin.JsonAsync("/api/v1/audit?outcome=failure");

        Assert.All(sources.GetProperty("items").EnumerateArray(), r => Assert.StartsWith("source.", r.GetProperty("action").GetString(), StringComparison.Ordinal));
        Assert.Contains(byTarget.GetProperty("items").EnumerateArray(), r => r.GetProperty("action").GetString() == "run.started");
        Assert.All(byActor.GetProperty("items").EnumerateArray(), r => Assert.Equal("operator", r.GetProperty("actorName").GetString()));
        Assert.True(own.GetProperty("total").GetInt32() > 0);
        Assert.All(own.GetProperty("items").EnumerateArray(), r => Assert.Equal("operator", r.GetProperty("actorName").GetString()));
        Assert.True(verification.GetProperty("intact").GetBoolean());
        Assert.True(succeeded.GetProperty("total").GetInt32() > 0);
        Assert.All(succeeded.GetProperty("items").EnumerateArray(), r => Assert.Equal("success", r.GetProperty("outcome").GetString()));
        Assert.True(failed.GetProperty("total").GetInt32() > 0);
        Assert.All(failed.GetProperty("items").EnumerateArray(), r => Assert.Equal("failure", r.GetProperty("outcome").GetString()));
        using var badOutcome = await world.Admin.GetAsync("/api/v1/audit?outcome=maybe");
        Assert.Equal([("outcome", "persistence.value-invalid-format")], await SourceAndTargetApiTests.Fields(badOutcome));
        using var badAction = await world.Admin.GetAsync("/api/v1/audit?action=BAD!");
        Assert.Equal([("action", "persistence.value-invalid-format")], await SourceAndTargetApiTests.Fields(badAction));
        using var operatorVerification = await operatorSession.GetAsync("/api/v1/audit/verification");
        Assert.Equal(HttpStatusCode.Forbidden, operatorVerification.StatusCode);
    }

    [Fact]
    public async Task TheConfigurationIsExportedWithoutSecretsAndImportedOnlyIntoAnEmptyInstallation()
    {
        await using var source = await ApiWorld.CreateAsync();
        await source.CreateTargetAsync("vault", new Dictionary<string, string> { [InMemoryStorageProvider.AccessSecretName] = ApiWorld.TargetSecret });
        await source.CreateSourceAsync("erp");
        using var export = await source.Admin.GetAsync("/api/v1/configuration/export");
        var document = await export.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, export.StatusCode);
        Assert.DoesNotContain(ApiWorld.TargetSecret, document, StringComparison.Ordinal);
        Assert.DoesNotContain(ApiWorld.SourcePassword, document, StringComparison.Ordinal);

        await using var target = await ApiWorld.CreateAsync();
        using var imported = await SendRawAsync(target.Admin, "/api/v1/configuration/import", document);
        Assert.Equal(HttpStatusCode.OK, imported.StatusCode);
        Assert.Equal("erp", (await target.Admin.JsonAsync("/api/v1/sources"))[0].GetProperty("id").GetString());
        using var again = await SendRawAsync(target.Admin, "/api/v1/configuration/import", document);
        Assert.Equal(HttpStatusCode.Conflict, again.StatusCode);
        Assert.Equal("persistence.import-target-not-empty", await again.Code());
        using var invalid = await SendRawAsync(target.Admin, "/api/v1/configuration/import", "{\"nonsense\":");
        Assert.Equal("persistence.import-document-invalid", await invalid.Code());
        Assert.Contains(await target.Factory.AuditAsync(), a => a.Action == "configuration.imported" && a.Outcome == Laganor.Persistence.Audit.AuditOutcome.Success);
    }

    [Fact]
    public async Task TheOverviewStatisticsAreComputedFromRunsTheCatalogAndRestores()
    {
        await using var world = await ApiWorld.CreateAsync();
        var none = await world.Admin.JsonAsync("/api/v1/overview/statistics");
        Assert.Equal(0, none.GetProperty("runs").GetInt32());
        Assert.Equal(14, none.GetProperty("days").GetArrayLength());
        Assert.False(none.TryGetProperty("growthBytesPerDay", out _));
        Assert.False(none.TryGetProperty("longestRestore", out _));
        Assert.False(none.TryGetProperty("throughputBytesPerSecond", out _));

        await world.CreateKeyAsync();
        await world.CreateTargetAsync();
        await world.CreateSourceAsync("erp");
        await world.BackupAsync("erp");
        var first = await world.Admin.JsonAsync("/api/v1/overview/statistics");
        world.Factory.Time.Advance(TimeSpan.FromDays(2));
        using var later = await world.Factory.SignInAsync("admin", TestPasswords.Admin);
        var run = await world.StartRunAsync("erp", later);
        await world.WaitForOperationAsync(run.GetProperty("id").GetString()!, later);
        var second = await later.JsonAsync("/api/v1/overview/statistics");

        Assert.Equal(1, first.GetProperty("runs").GetInt32());
        Assert.Equal(1, first.GetProperty("succeededRuns").GetInt32());
        Assert.Equal(3, first.GetProperty("protectedUnits").GetInt32());
        Assert.Equal(0, first.GetProperty("growthUnits").GetInt32());
        Assert.False(first.TryGetProperty("growthBytesPerDay", out _));
        Assert.True(first.GetProperty("storedBytes").GetInt64() > 0);
        Assert.Equal(first.GetProperty("artifacts").GetInt32(), first.GetProperty("encryptedArtifacts").GetInt32());
        Assert.Equal(1, first.GetProperty("days")[13].GetProperty("runs").GetInt32());

        Assert.Equal(2, second.GetProperty("runs").GetInt32());
        Assert.Equal(3, second.GetProperty("protectedUnits").GetInt32());
        Assert.Equal(3, second.GetProperty("growthUnits").GetInt32());
        Assert.True(second.GetProperty("growthIsEstimate").GetBoolean());
        Assert.True(second.TryGetProperty("growthBytesPerDay", out _));
        Assert.Equal(1, second.GetProperty("days")[11].GetProperty("runs").GetInt32());
        Assert.Equal(1, second.GetProperty("days")[13].GetProperty("runs").GetInt32());
        Assert.Equal(0, second.GetProperty("days")[13].GetProperty("failed").GetInt32());
        var erp = Assert.Single(second.GetProperty("sources").EnumerateArray());
        Assert.Equal(2, erp.GetProperty("succeeded").GetInt32());
        var target = Assert.Single(second.GetProperty("targets").EnumerateArray());
        Assert.True(target.GetProperty("addedBytes").GetInt64() > 0);
        Assert.Equal(0, second.GetProperty("drills").GetInt32());
        Assert.Empty(second.GetProperty("readiness").EnumerateArray());
    }

    [Fact]
    public async Task TheOverviewSummarisesSourcesTargetsKeysAndWarnings()
    {
        await using var world = await ApiWorld.CreateAsync();
        var empty = await world.Admin.JsonAsync("/api/v1/overview");
        Assert.Contains(empty.GetProperty("warnings").EnumerateArray(), w => w.GetProperty("code").GetString() == "overview.no-storage-target");
        Assert.Contains(empty.GetProperty("warnings").EnumerateArray(), w => w.GetProperty("code").GetString() == "overview.no-active-key");

        var key = await world.CreateKeyAsync();
        await world.CreateTargetAsync();
        await world.CreateSourceAsync("erp");
        await world.CreateSourceAsync("crm");
        await world.BackupAsync("erp");
        world.Factory.Time.Advance(TimeSpan.FromMinutes(5));

        var overview = await world.Admin.JsonAsync("/api/v1/overview");

        var erp = overview.GetProperty("sources").EnumerateArray().Single(s => s.GetProperty("id").GetString() == "erp");
        var full = erp.GetProperty("backupKinds")[0];
        Assert.Equal("full", full.GetProperty("backupKind").GetString());
        Assert.True(full.GetProperty("lastSuccessRunId").GetInt64() > 0);
        Assert.Equal(300, erp.GetProperty("exposureSeconds").GetInt64());
        Assert.Equal(3, erp.GetProperty("artifacts").GetInt32());
        Assert.True(erp.GetProperty("storedPlaintextBytes").GetInt64() > 0);
        Assert.True(erp.TryGetProperty("nextRunUtc", out _));
        var crm = overview.GetProperty("sources").EnumerateArray().Single(s => s.GetProperty("id").GetString() == "crm");
        Assert.False(crm.TryGetProperty("exposureSeconds", out _));
        Assert.Contains(crm.GetProperty("untracked").EnumerateArray(), u => u.GetProperty("field").GetString() == "exposureSeconds" && u.GetProperty("reason").GetString() == "overview.never-succeeded");
        var target = overview.GetProperty("targets")[0];
        Assert.Equal(3, target.GetProperty("committedCopies").GetInt32());
        Assert.Equal(key, overview.GetProperty("keys").GetProperty("activeKeyId").GetString());
        Assert.Equal([key], overview.GetProperty("keys").GetProperty("unconfirmedEscrow").EnumerateArray().Select(k => k.GetString()));
        var warnings = overview.GetProperty("warnings").EnumerateArray().Select(w => (w.GetProperty("code").GetString(), w.TryGetProperty("subject", out var s) ? s.GetString() : null)).ToList();
        Assert.Contains(("overview.escrow-unconfirmed", key), warnings);
        Assert.Contains(("overview.source-never-succeeded", "crm"), warnings);
        Assert.DoesNotContain(warnings, w => w.Item1 == "overview.no-active-key");
    }

    [Fact]
    public async Task NoEndpointReturnsOrLogsASecretValue()
    {
        await using var world = await ApiWorld.CreateAsync();
        const string transient = "transient-connection-password-3";
        const string provisioning = "provisioning-admin-password-4";
        await world.CreateKeyAsync();
        await world.CreateTargetAsync("vault", new Dictionary<string, string> { [InMemoryStorageProvider.AccessSecretName] = ApiWorld.TargetSecret });
        await world.CreateSourceAsync("erp");
        var bodies = new List<string>();
        using (var test = await world.Admin.PostAsync("/api/v1/sources/test-connection", new { name = "d", engine = FakeEngine.GlobalsId, connection = new { host = "h", userName = "u" }, password = transient }))
        {
            bodies.Add(await test.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        }

        using (var provision = await world.Admin.PostAsync("/api/v1/sources/erp/provision", new { adminUserName = "sa", adminPassword = provisioning, newLoginPassword = provisioning }))
        {
            bodies.Add(await provision.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        }

        using (var update = await world.Admin.PutAsync("/api/v1/storage-targets/vault", new { secrets = new Dictionary<string, string> { [InMemoryStorageProvider.AccessSecretName] = ApiWorld.TargetSecret } }, "\"1\""))
        {
            bodies.Add(await update.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        }

        var keyId = (await world.Admin.JsonAsync("/api/v1/keys"))[0].GetProperty("id").GetString();
        using (var confirm = await world.Admin.PostAsync($"/api/v1/keys/{keyId}/escrow/confirm", new { document = "{}", passphrase = Passphrase }))
        {
            bodies.Add(await confirm.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        }

        await world.BackupAsync("erp");
        foreach (var path in new[]
                 {
                     "/api/v1/sources", "/api/v1/sources/erp", "/api/v1/storage-targets", "/api/v1/storage-targets/vault", "/api/v1/operations",
                     "/api/v1/runs", "/api/v1/catalog/artifacts", "/api/v1/keys", "/api/v1/audit?limit=500", "/api/v1/overview",
                     "/api/v1/configuration/export", "/api/v1/notification-channels", "/api/v1/notification-deliveries", "/api/v1/system/info",
                 })
        {
            using var response = await world.Admin.GetAsync(path);
            Assert.True(response.IsSuccessStatusCode, path);
            bodies.Add(await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        }

        var everything = string.Join("\n", bodies) + world.Factory.Logs.Everything()
                         + string.Join("\n", (await world.Factory.AuditAsync()).Select(a => a.Detail));
        foreach (var secret in new[] { ApiWorld.SourcePassword, ApiWorld.TargetSecret, transient, provisioning, Passphrase })
        {
            Assert.DoesNotContain(secret, everything, StringComparison.Ordinal);
        }
    }

    private static async Task<HttpResponseMessage> SendRawAsync(ApiSession session, string path, string json)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json") };
        request.Headers.Add(Laganor.Server.Identity.SessionCookie.CsrfHeader, session.Csrf);
        request.Headers.Add("Cookie", $"{Laganor.Server.Identity.SessionCookie.Name}={session.Cookie}");
        return await session.Client.SendAsync(request, TestContext.Current.CancellationToken);
    }
}
