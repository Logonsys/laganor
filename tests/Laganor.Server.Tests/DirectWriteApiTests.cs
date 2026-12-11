using System.Net;
using System.Text.Json;
using Xunit;

namespace Laganor.Server.Tests;

public sealed class DirectWriteApiTests
{
    private static readonly string[] _allTargets = ["vault", "s3", "locked"];
    private static readonly string[] _vaultOnly = ["vault"];
    private static readonly string _endpoint = "https:" + new string('/', 2) + "s3.example.test";

    [Fact]
    public async Task AnAdministratorTurnsDirectWritingOnOnlyAfterAcceptingTheRisksByName()
    {
        await using var world = await ApiWorld.CreateAsync();
        await world.CreateSourceAsync("erp");
        await world.CreateTargetAsync("vault");
        await CreateS3TargetAsync(world, "s3", objectLock: false);
        await CreateS3TargetAsync(world, "locked", objectLock: true);
        using var source = await world.Admin.GetAsync("/api/v1/sources/erp");
        using var withTargets = await world.Admin.PutAsync("/api/v1/sources/erp", new { storageTargets = _allTargets }, source.ETag());
        Assert.Equal(HttpStatusCode.OK, withTargets.StatusCode);
        var etag = withTargets.ETag();
        Assert.True((await world.Admin.JsonAsync("/api/v1/storage-targets/s3")).GetProperty("databaseServerCanWrite").GetBoolean());
        Assert.False((await world.Admin.JsonAsync("/api/v1/storage-targets/locked")).GetProperty("databaseServerCanWrite").GetBoolean());
        Assert.False((await world.Admin.JsonAsync("/api/v1/storage-targets/vault")).GetProperty("databaseServerCanWrite").GetBoolean());

        using var unaccepted = await world.Admin.PutAsync("/api/v1/sources/erp/direct-write", new { targetId = "s3", confirmSourceName = "erp" }, etag);
        Assert.Equal(
            [("acceptRisks", "persistence.value-required"), ("confirmSourceName", "core.direct-write-confirmation-mismatch")],
            await SourceAndTargetApiTests.Fields(unaccepted));
        using var memory = await world.Admin.PutAsync("/api/v1/sources/erp/direct-write", Accepting("vault"), etag);
        Assert.Equal([("targetId", "core.direct-write-target-unsupported")], await SourceAndTargetApiTests.Fields(memory));
        using var locked = await world.Admin.PutAsync("/api/v1/sources/erp/direct-write", Accepting("locked"), etag);
        Assert.Equal([("targetId", "core.direct-write-target-unsupported")], await SourceAndTargetApiTests.Fields(locked));
        using var elsewhere = await world.Admin.PutAsync("/api/v1/sources/erp/direct-write", Accepting("nowhere"), etag);
        Assert.Equal([("targetId", "core.direct-write-target-not-on-source")], await SourceAndTargetApiTests.Fields(elsewhere));

        using var enabled = await world.Admin.PutAsync("/api/v1/sources/erp/direct-write", Accepting("s3", "LaganorBackupCert"), etag);
        var body = await enabled.Body();
        Assert.True(enabled.StatusCode == HttpStatusCode.OK, body.ToString());
        var direct = body.GetProperty("directWrite");
        Assert.Equal("s3", direct.GetProperty("targetId").GetString());
        Assert.Equal("LaganorBackupCert", direct.GetProperty("nativeEncryptionCertificate").GetString());
        Assert.False(string.IsNullOrEmpty(direct.GetProperty("acknowledgedBy").GetString()));
        var audit = Assert.Single(await world.Factory.AuditAsync(), a => a.Action == "source.direct-write-enabled");
        Assert.Equal("erp", audit.TargetId);

        using var dropTarget = await world.Admin.PutAsync("/api/v1/sources/erp", new { storageTargets = _vaultOnly }, enabled.ETag());
        Assert.Contains(("directWrite.targetId", "core.direct-write-target-not-on-source"), await SourceAndTargetApiTests.Fields(dropTarget));

        using var disabled = await world.Admin.DeleteAsync("/api/v1/sources/erp/direct-write", enabled.ETag());
        var after = await disabled.Body();
        Assert.True(disabled.StatusCode == HttpStatusCode.OK, after.ToString());
        Assert.False(after.TryGetProperty("directWrite", out _));
        Assert.Contains(await world.Factory.AuditAsync(), a => a.Action == "source.direct-write-disabled");
    }

    private static object Accepting(string targetId, string? certificate = null)
        => new { targetId, nativeEncryptionCertificate = certificate, acceptRisks = true, confirmSourceName = "Source erp" };

    private static async Task CreateS3TargetAsync(ApiWorld world, string id, bool objectLock)
    {
        var settings = new Dictionary<string, object> { ["bucket"] = "laganor-" + id, ["accessKeyId"] = "AKIATEST", ["endpoint"] = _endpoint };
        if (objectLock)
        {
            settings["objectLockMode"] = "governance";
            settings["objectLockDays"] = 1;
        }

        using var response = await world.Admin.PostAsync("/api/v1/storage-targets", new
        {
            id,
            name = id,
            kind = "s3",
            settings,
            secrets = new Dictionary<string, string> { ["secret-access-key"] = "test-secret-" + id },
        });
        JsonElement body = await response.Body();
        Assert.True(response.StatusCode == HttpStatusCode.Created, body.ToString());
    }
}
