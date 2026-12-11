using System.IO.Compression;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Laganor.Core.Identity;
using Laganor.Core.Tests.Fakes;
using Laganor.Persistence.Audit;
using Laganor.Persistence.History;
using Laganor.Persistence.Transfer;
using Laganor.Server.Api;
using Laganor.Server.Hosting;
using Laganor.Server.Identity;
using Laganor.Server.Support;
using Laganor.Storage.Contract;
using Xunit;

namespace Laganor.Server.Tests;

public sealed class RecoveryTests
{
    private const string Passphrase = "a long escrow passphrase for the drill 42";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static async Task<ApiWorld> InstallationWithABackupAsync()
    {
        var world = await ApiWorld.CreateAsync();
        await world.CreateTargetAsync("vault", new Dictionary<string, string> { [InMemoryStorageProvider.AccessSecretName] = ApiWorld.TargetSecret });
        await world.CreateSourceAsync("erp");
        await world.CreateSourceAsync("crm", password: null);
        await world.CreateKeyAsync();
        var run = await world.StartRunAsync("erp");
        var finished = await world.WaitForOperationAsync(run.GetProperty("id").GetString()!);
        Assert.True(finished.GetProperty("state").GetString() == "succeeded", finished.ToString());
        return world;
    }

    private static async Task<HttpResponseMessage> SendRawAsync(ApiSession session, string path, string json)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
        request.Headers.Add(SessionCookie.CsrfHeader, session.Csrf);
        request.Headers.Add("Cookie", $"{SessionCookie.Name}={session.Cookie}");
        return await session.Client.SendAsync(request, Ct);
    }

    private static async Task<Dictionary<string, string>> ReadZipAsync(HttpResponseMessage response)
    {
        using var zip = new ZipArchive(new MemoryStream(await response.Content.ReadAsByteArrayAsync(Ct)), ZipArchiveMode.Read);
        var files = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var entry in zip.Entries)
        {
            using var reader = new StreamReader(entry.Open(), Encoding.UTF8);
            files[entry.FullName] = await reader.ReadToEndAsync(Ct);
        }

        return files;
    }

    [Fact]
    public async Task ACleanInstallationRecoversFromTheKeyTheConfigurationAndTheStorageAlone()
    {
        await using var lost = await InstallationWithABackupAsync();
        var keyId = (await lost.Admin.JsonAsync("/api/v1/keys"))[0].GetProperty("id").GetString();
        using var escrowResponse = await lost.Admin.PostAsync($"/api/v1/keys/{keyId}/escrow", new { passphrase = Passphrase });
        var escrow = await escrowResponse.Content.ReadAsStringAsync(Ct);
        using var export = await lost.Admin.GetAsync("/api/v1/configuration/export");
        var configuration = await export.Content.ReadAsStringAsync(Ct);
        var backups = (await lost.Admin.JsonAsync("/api/v1/catalog/artifacts")).GetProperty("total").GetInt32();
        var accessSecret = "storage-vault-" + InMemoryStorageProvider.AccessSecretName;

        Assert.True(backups > 0);
        Assert.Equal(7, JsonElement.Parse(configuration).GetProperty("version").GetInt32());
        Assert.Equal(["db-password-erp", accessSecret], JsonElement.Parse(configuration).GetProperty("secretNames").EnumerateArray().Select(s => s.GetString()));
        Assert.DoesNotContain(ApiWorld.TargetSecret, configuration, StringComparison.Ordinal);
        Assert.DoesNotContain(ApiWorld.SourcePassword, configuration, StringComparison.Ordinal);

        await using var clean = await ApiWorld.CreateAsync(lost.Storage);
        var empty = await clean.Admin.JsonAsync("/api/v1/system/recovery");
        Assert.Equal((false, 0, true, 0), (empty.GetProperty("activeKey").GetBoolean(), empty.GetProperty("keys").GetInt32(), empty.GetProperty("configurationEmpty").GetBoolean(), empty.GetProperty("sources").GetInt32()));
        Assert.Equal((0, 0), (empty.GetProperty("secrets").GetArrayLength(), empty.GetProperty("targets").GetArrayLength()));

        using (var history = await clean.Admin.GetAsync("/api/v1/settings/history"))
        {
            using var chosenDuringSetup = await clean.Admin.PutAsync("/api/v1/settings/history", new { retentionDays = 31 }, history.ETag());
            Assert.Equal(HttpStatusCode.OK, chosenDuringSetup.StatusCode);
        }

        Assert.True((await clean.Admin.JsonAsync("/api/v1/system/recovery")).GetProperty("configurationEmpty").GetBoolean());
        using var key = await clean.Admin.PostAsync("/api/v1/keys/import", new { document = escrow, passphrase = Passphrase, activate = true });
        Assert.True(key.IsSuccessStatusCode, (await key.Body()).ToString());
        using var imported = await SendRawAsync(clean.Admin, "/api/v1/configuration/import", configuration);
        var result = await imported.Body();
        Assert.Equal(HttpStatusCode.OK, imported.StatusCode);
        Assert.Equal((2, 1, 0), (result.GetProperty("sources").GetInt32(), result.GetProperty("storageTargets").GetInt32(), result.GetProperty("notificationChannels").GetInt32()));
        Assert.Equal(
            [("source", "erp", "Source erp", FakeEngine.GlobalsId, "password", false), ("storage-target", "vault", "Target vault", InMemoryStorageProvider.ProviderKind, InMemoryStorageProvider.AccessSecretName, false)],
            result.GetProperty("secretsToEnter").EnumerateArray().Select(s => (s.GetProperty("ownerType").GetString(), s.GetProperty("ownerId").GetString(), s.GetProperty("ownerName").GetString(), s.GetProperty("ownerKind").GetString(), s.GetProperty("field").GetString(), s.GetProperty("present").GetBoolean())));

        var afterImport = await clean.Admin.JsonAsync("/api/v1/system/recovery");
        Assert.Equal((true, 1, false, 2), (afterImport.GetProperty("activeKey").GetBoolean(), afterImport.GetProperty("keys").GetInt32(), afterImport.GetProperty("configurationEmpty").GetBoolean(), afterImport.GetProperty("sources").GetInt32()));
        Assert.Equal([("erp", false), ("vault", false)], afterImport.GetProperty("secrets").EnumerateArray().Select(s => (s.GetProperty("ownerId").GetString(), s.GetProperty("present").GetBoolean())));
        Assert.Equal(("vault", "Target vault", 0), (afterImport.GetProperty("targets")[0].GetProperty("id").GetString(), afterImport.GetProperty("targets")[0].GetProperty("name").GetString(), afterImport.GetProperty("targets")[0].GetProperty("copies").GetInt32()));
        Assert.Equal(0, (await clean.Admin.JsonAsync("/api/v1/catalog/artifacts")).GetProperty("total").GetInt32());
        Assert.Equal(400, (await clean.Admin.JsonAsync("/api/v1/settings/history")).GetProperty("retentionDays").GetInt32());

        using (var source = await clean.Admin.GetAsync("/api/v1/sources/erp"))
        {
            using var password = await clean.Admin.PutAsync("/api/v1/sources/erp", new { password = ApiWorld.SourcePassword }, source.ETag());
            Assert.Equal(HttpStatusCode.OK, password.StatusCode);
        }

        using (var target = await clean.Admin.GetAsync("/api/v1/storage-targets/vault"))
        {
            using var secret = await clean.Admin.PutAsync("/api/v1/storage-targets/vault", new { secrets = new Dictionary<string, string> { [InMemoryStorageProvider.AccessSecretName] = ApiWorld.TargetSecret } }, target.ETag());
            Assert.Equal(HttpStatusCode.OK, secret.StatusCode);
        }

        using var started = await clean.Admin.PostAsync("/api/v1/catalog/targets/vault/rebuild");
        var rebuild = await clean.WaitForOperationAsync((await started.Body()).GetProperty("id").GetString()!);
        Assert.True(rebuild.GetProperty("state").GetString() == "succeeded", rebuild.ToString());

        var recovered = await clean.Admin.JsonAsync("/api/v1/system/recovery");
        Assert.Equal([("erp", true), ("vault", true)], recovered.GetProperty("secrets").EnumerateArray().Select(s => (s.GetProperty("ownerId").GetString(), s.GetProperty("present").GetBoolean())));
        Assert.Equal(backups, recovered.GetProperty("targets")[0].GetProperty("copies").GetInt32());
        var catalog = await clean.Admin.JsonAsync("/api/v1/catalog/artifacts?unit=sales");
        Assert.True(catalog.GetProperty("total").GetInt32() > 0);
        using var restore = await clean.Admin.PostAsync("/api/v1/restores", new { artifactId = catalog.GetProperty("items")[0].GetProperty("id").GetString(), sourceId = "erp", newDatabaseName = "sales_recovered" });
        var restored = await clean.WaitForOperationAsync((await restore.Body()).GetProperty("id").GetString()!);
        Assert.True(restored.GetProperty("state").GetString() == "succeeded", restored.ToString());
        Assert.Contains(await clean.Factory.AuditAsync(), a => a.Action == "configuration.imported" && a.Outcome == AuditOutcome.Success && a.Detail!.Contains("\"sources\":2", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AnOlderConfigurationDocumentImportsWithoutAListOfSecretsToEnter()
    {
        await using var world = await ApiWorld.CreateAsync();
        const string older = "{\"format\":\"laganor-configuration\",\"version\":4,\"servers\":[],\"storageTargets\":[{\"id\":\"vault\",\"name\":\"Vault\",\"kind\":\"memory\",\"settings\":{\"bucket\":\"vault\"}}]}";

        using var imported = await SendRawAsync(world.Admin, "/api/v1/configuration/import", older);
        var result = await imported.Body();

        Assert.Equal(HttpStatusCode.OK, imported.StatusCode);
        Assert.Equal(1, result.GetProperty("storageTargets").GetInt32());
        Assert.False(result.TryGetProperty("secretsToEnter", out _));
        using var badName = await SendRawAsync(world.Admin, "/api/v1/configuration/import", "{\"format\":\"laganor-configuration\",\"version\":5,\"secretNames\":[\"Not A Name\"]}");
        Assert.Equal([("secretNames[0]", "persistence.value-invalid-format")], await SourceAndTargetApiTests.Fields(badName));
    }

    [Fact]
    public async Task TheSupportBundleHoldsSystemStateConfigurationRunsAuditAndLogsWithoutSecrets()
    {
        await using var world = await InstallationWithABackupAsync();
        await LaganorFactory.CreateUserAsync(world.Admin, "op", UserRole.Operator);
        using var operatorSession = await world.Factory.SignInAsync("op", TestPasswords.Other);
        using var refused = await operatorSession.PostAsync("/api/v1/system/support-bundle");
        Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);

        using var response = await world.Admin.PostAsync("/api/v1/system/support-bundle");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("application/zip", response.Content.Headers.ContentType?.MediaType);
        Assert.Matches(@"^laganor-support-\d{8}-\d{6}\.zip$", response.Content.Headers.ContentDisposition?.FileNameStar ?? response.Content.Headers.ContentDisposition?.FileName?.Trim('"') ?? "");
        var files = await ReadZipAsync(response);

        Assert.Superset(new HashSet<string> { "manifest.json", "system.json", "configuration.json", "runs.json", "audit.json" }, files.Keys.ToHashSet());
        Assert.Contains(files.Keys, name => name.StartsWith("logs/laganord-", StringComparison.Ordinal));
        var manifest = JsonElement.Parse(files["manifest.json"]);
        Assert.Equal(("laganor-support-bundle", 1, false), (manifest.GetProperty("format").GetString(), manifest.GetProperty("version").GetInt32(), manifest.GetProperty("logsTruncated").GetBoolean()));
        Assert.Equal(files.Keys.Where(k => k != "manifest.json").Order(StringComparer.Ordinal), manifest.GetProperty("files").EnumerateArray().Select(f => f.GetString()!).Order(StringComparer.Ordinal));
        Assert.Equal(Laganor.Core.ProductInfo.Version, JsonElement.Parse(files["system.json"]).GetProperty("version").GetString());
        Assert.Equal(["crm", "erp"], JsonElement.Parse(files["configuration.json"]).GetProperty("servers").EnumerateArray().Select(s => s.GetProperty("id").GetString()));
        Assert.Equal("succeeded", JsonElement.Parse(files["runs.json"])[0].GetProperty("outcome").GetString());
        var audit = JsonElement.Parse(files["audit.json"]);
        Assert.True(audit.GetProperty("intact").GetBoolean());
        Assert.Contains(audit.GetProperty("records").EnumerateArray(), r => r.GetProperty("action").GetString() == "run.started");
        Assert.All(audit.GetProperty("records").EnumerateArray(), r => Assert.False(r.TryGetProperty("actorName", out _) || r.TryGetProperty("sourceAddress", out _)));
        var everything = string.Concat(files.Values);
        foreach (var secret in new[] { ApiWorld.SourcePassword, ApiWorld.TargetSecret, world.Admin.Cookie!, world.Admin.Csrf! })
        {
            Assert.DoesNotContain(secret, everything, StringComparison.Ordinal);
        }

        Assert.Contains(await world.Factory.AuditAsync(), a => a.Action == "support-bundle.created" && a.Outcome == AuditOutcome.Success);
        Assert.Empty(Directory.GetFiles(world.Factory.Service<BootstrapSettings>().Paths.TemporaryDirectory, SupportBundle.FilePrefix + "*"));
    }

    [Fact]
    public async Task TheSupportBundleKeepsTheNewestEndOfTheLogsWithinItsLimit()
    {
        await using var world = await ApiWorld.CreateAsync();
        var logs = world.Factory.Service<BootstrapSettings>().Paths.LogsDirectory;
        Directory.CreateDirectory(logs);
        var old = Path.Combine(logs, "laganord-20200101.log");
        var recent = Path.Combine(logs, "laganord-20200102.log");
        await File.WriteAllTextAsync(old, new string('o', 500), Ct);
        await File.WriteAllTextAsync(recent, new string('a', 300) + "THE-END", Ct);
        File.SetLastWriteTimeUtc(old, new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        File.SetLastWriteTimeUtc(recent, new DateTime(2020, 1, 2, 0, 0, 0, DateTimeKind.Utc));
        foreach (var other in Directory.GetFiles(logs).Where(f => f != old && f != recent))
        {
            File.SetLastWriteTimeUtc(other, new DateTime(2019, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        }

        var bundle = new SupportBundle(
            world.Factory.Service<SystemInfoReader>(),
            world.Factory.Service<IConfigurationTransfer>(),
            world.Factory.Service<IRunHistoryStore>(),
            world.Factory.Service<IAuditLog>(),
            world.Factory.Service<BootstrapSettings>(),
            world.Factory.Time)
        { LogLimit = 100 };
        var file = await bundle.CreateAsync(Ct);
        await using var content = file.Content;
        using var zip = new ZipArchive(content, ZipArchiveMode.Read, leaveOpen: true);
        using var reader = new StreamReader(zip.GetEntry("logs/laganord-20200102.log")!.Open());

        Assert.True(file.LogsTruncated);
        Assert.Equal(new string('a', 93) + "THE-END", await reader.ReadToEndAsync(Ct));
        Assert.Null(zip.GetEntry("logs/laganord-20200101.log"));
    }

    [Fact]
    public void TextInRunsAndAuditDetailsIsRedactedValueByValue()
    {
        var node = JsonNode.Parse("{\"message\":\"Login failed; Password=Sup3r-S3cret-Passw0rd;\",\"nested\":{\"list\":[\"token=lgn_AAAAbbbbCCCCddddEEEEffffGGGGhhhhIIIIjjjjKKK\",7]},\"count\":3}")!;

        SupportBundle.RedactStrings(node);
        var text = node.ToJsonString();

        Assert.DoesNotContain("Sup3r-S3cret-Passw0rd", text, StringComparison.Ordinal);
        Assert.DoesNotContain("lgn_AAAA", text, StringComparison.Ordinal);
        Assert.Equal((3, 7), (node["count"]!.GetValue<int>(), node["nested"]!["list"]![1]!.GetValue<int>()));
    }
}
