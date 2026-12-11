using System.Net;
using System.Text.Json;
using Laganor.Core.Secrets;
using Laganor.Core.Storage;
using Laganor.Server.Targets;
using Laganor.Storage.Contract;
using Xunit;

namespace Laganor.Server.Tests;

public sealed class TargetEditTests
{
    private const string AccessValue = "the-stored-access-secret-3";

    private static object Definition(string bucket, string name = "Vault") => new
    {
        kind = InMemoryStorageProvider.ProviderKind,
        name,
        settings = new Dictionary<string, object> { [InMemoryStorageProvider.BucketSetting] = bucket, [InMemoryStorageProvider.RequireSecretSetting] = true },
        retry = new { maxAttempts = 1, initialDelaySeconds = 0, maxDelaySeconds = 0 },
    };

    private static async Task<ApiWorld> WorldWithBackupsAsync()
    {
        var world = await ApiWorld.CreateAsync();
        using (var created = await world.Admin.PostAsync("/api/v1/storage-targets", new
        {
            id = "vault",
            name = "Vault",
            kind = InMemoryStorageProvider.ProviderKind,
            settings = new Dictionary<string, object> { [InMemoryStorageProvider.BucketSetting] = "vault", [InMemoryStorageProvider.RequireSecretSetting] = true },
            retry = new { maxAttempts = 1, initialDelaySeconds = 0, maxDelaySeconds = 0 },
            secrets = new Dictionary<string, string> { [InMemoryStorageProvider.AccessSecretName] = AccessValue },
        }))
        {
            Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        }

        await world.CreateSourceAsync("erp");
        await world.CreateKeyAsync();
        var run = await world.StartRunAsync("erp");
        Assert.Equal("succeeded", (await world.WaitForOperationAsync(run.GetProperty("id").GetString()!)).GetProperty("state").GetString());
        return world;
    }

    private static async Task<JsonElement> ChecksAsync(ApiWorld world, string draftId)
    {
        using var started = await world.Admin.PostAsync($"/api/v1/storage-target-drafts/{draftId}/preflight");
        Assert.Equal(HttpStatusCode.Accepted, started.StatusCode);
        var finished = await world.WaitForOperationAsync((await started.Body()).GetProperty("id").GetString()!);
        Assert.Equal("succeeded", finished.GetProperty("state").GetString());
        return finished.GetProperty("result");
    }

    private static JsonElement ExistingCopies(JsonElement result)
        => result.GetProperty("checks").EnumerateArray().Single(c => c.GetProperty("kind").GetString() == StorageCheckKinds.ExistingCopies);

    [Fact]
    public async Task ASavedTargetIsEditedWithItsStoredSecretAndCannotBeMovedAwayFromItsBackups()
    {
        await using var world = await WorldWithBackupsAsync();
        var secrets = world.Factory.Service<ISecretStore>();
        using var missing = await world.Admin.PostAsync("/api/v1/storage-target-drafts", new { fromTargetId = "nothing-here" });
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);

        using var opened = await world.Admin.PostAsync("/api/v1/storage-target-drafts", new { fromTargetId = "vault" });
        var draft = await opened.Body();
        var id = draft.GetProperty("id").GetString()!;
        Assert.Equal(HttpStatusCode.Created, opened.StatusCode);
        Assert.Equal(("vault", "vault", true), (draft.GetProperty("editsTargetId").GetString(), draft.GetProperty("effectiveId").GetString(), draft.GetProperty("targetEnabled").GetBoolean()));
        Assert.Equal([InMemoryStorageProvider.AccessSecretName], draft.GetProperty("storedSecrets").EnumerateArray().Select(s => s.GetString()));
        Assert.True(draft.GetProperty("committedCopies").GetInt32() > 0);
        Assert.All(draft.GetProperty("secrets").EnumerateArray(), s => Assert.False(s.GetProperty("set").GetBoolean()));

        var same = ExistingCopies(await ChecksAsync(world, id));
        Assert.Equal(("ok", StorageFindings.ExistingCopiesFound), (same.GetProperty("status").GetString(), same.GetProperty("finding").GetString()));

        using var otherKind = await world.Admin.PutAsync($"/api/v1/storage-target-drafts/{id}", new { kind = "filesystem", name = "x", settings = new { root = "c" } }, null);
        Assert.Equal([("kind", "persistence.value-immutable")], await SourceAndTargetApiTests.Fields(otherKind));
        using var otherId = await world.Admin.PutAsync($"/api/v1/storage-target-drafts/{id}", new { kind = InMemoryStorageProvider.ProviderKind, id = "renamed", name = "x", settings = new { bucket = "vault" } }, null);
        Assert.Equal([("id", "persistence.value-immutable")], await SourceAndTargetApiTests.Fields(otherId));

        using (var moved = await world.Admin.PutAsync($"/api/v1/storage-target-drafts/{id}", Definition("elsewhere"), null))
        {
            Assert.Equal(HttpStatusCode.OK, moved.StatusCode);
        }

        var away = ExistingCopies(await ChecksAsync(world, id));
        Assert.Equal(("error", StorageFindings.ExistingCopiesMissing), (away.GetProperty("status").GetString(), away.GetProperty("finding").GetString()));
        Assert.Contains("0 of ", away.GetProperty("detail").GetString(), StringComparison.Ordinal);
        Assert.NotNull(away.GetProperty("fix").GetString());
        using var refused = await world.Admin.PostAsync($"/api/v1/storage-target-drafts/{id}/save", new { });
        Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
        Assert.Equal("target-draft.checks-failed", await refused.Code());

        using (var back = await world.Admin.PutAsync($"/api/v1/storage-target-drafts/{id}", Definition("vault", "Vault renamed"), null))
        {
            Assert.Equal(HttpStatusCode.OK, back.StatusCode);
        }

        await ChecksAsync(world, id);
        var current = await world.Admin.JsonAsync($"/api/v1/storage-target-drafts/{id}");
        if (current.TryGetProperty("enableBlockedBy", out var blocked) && blocked.GetString() == "target-draft.checks-unacknowledged")
        {
            using var acknowledged = await world.Admin.PutAsync($"/api/v1/storage-target-drafts/{id}/acknowledgement", new { acknowledged = true }, null);
            Assert.Equal(HttpStatusCode.OK, acknowledged.StatusCode);
        }

        using var saved = await world.Admin.PostAsync($"/api/v1/storage-target-drafts/{id}/save", new { });
        var target = await saved.Body();
        Assert.Equal(HttpStatusCode.OK, saved.StatusCode);
        Assert.Equal(("vault", "Vault renamed", true), (target.GetProperty("id").GetString(), target.GetProperty("name").GetString(), target.GetProperty("enabled").GetBoolean()));
        Assert.Equal(AccessValue, secrets.GetString(StorageSecretNames.For("vault", InMemoryStorageProvider.AccessSecretName)));
        Assert.DoesNotContain(secrets.Names(), n => n.StartsWith(TargetDraft.SecretPrefix, StringComparison.Ordinal));
        Assert.Contains(await world.Factory.AuditAsync(), r => r.Action == "storage-target.saved-from-draft" && r.TargetId == "vault" && r.Detail!.Contains("\"edit\":true", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ANewSecretTypedIntoTheEditReplacesTheStoredOneOnlyWhenSaved()
    {
        await using var world = await WorldWithBackupsAsync();
        var secrets = world.Factory.Service<ISecretStore>();
        using var disabled = await world.Admin.GetAsync("/api/v1/storage-targets/vault");
        using (var off = await world.Admin.PostAsync("/api/v1/storage-targets/vault/disable", null, disabled.ETag()))
        {
            Assert.Equal(HttpStatusCode.OK, off.StatusCode);
        }

        using var opened = await world.Admin.PostAsync("/api/v1/storage-target-drafts", new { fromTargetId = "vault" });
        var id = (await opened.Body()).GetProperty("id").GetString()!;
        using (var typed = await world.Admin.PutAsync($"/api/v1/storage-target-drafts/{id}", new
        {
            kind = InMemoryStorageProvider.ProviderKind,
            name = "Vault",
            settings = new Dictionary<string, object> { [InMemoryStorageProvider.BucketSetting] = "vault", [InMemoryStorageProvider.RequireSecretSetting] = true },
            secrets = new Dictionary<string, string> { [InMemoryStorageProvider.AccessSecretName] = "a-rotated-access-secret-4" },
        }, null))
        {
            Assert.Equal(HttpStatusCode.OK, typed.StatusCode);
        }

        Assert.Equal(AccessValue, secrets.GetString(StorageSecretNames.For("vault", InMemoryStorageProvider.AccessSecretName)));
        using var saved = await world.Admin.PostAsync($"/api/v1/storage-target-drafts/{id}/save", new { });
        Assert.Equal(HttpStatusCode.OK, saved.StatusCode);
        Assert.False((await saved.Body()).GetProperty("enabled").GetBoolean());
        Assert.Equal("a-rotated-access-secret-4", secrets.GetString(StorageSecretNames.For("vault", InMemoryStorageProvider.AccessSecretName)));
        Assert.DoesNotContain(secrets.Names(), n => n.StartsWith(TargetDraft.SecretPrefix, StringComparison.Ordinal));
    }
}
