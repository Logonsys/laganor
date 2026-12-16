using System.Net;
using System.Text.Json;
using Laganor.Core.Crypto;
using Laganor.Core.Identity;
using Laganor.Persistence.Audit;
using Xunit;

namespace Laganor.Server.Tests;

public sealed class KeysPaneTests
{
    private const string Passphrase = "escrow-passphrase-for-tests-9";

    [Fact]
    public async Task NewBackupsUseTheNewKeyAfterARotationAndBackupsOfTheRetiredKeyStayRestorable()
    {
        await using var world = await ApiWorld.CreateAsync();
        var first = await world.CreateKeyAsync();
        await world.CreateTargetAsync("vault");
        await world.CreateSourceAsync("erp");
        await world.BackupAsync("erp");
        world.Factory.Time.Advance(TimeSpan.FromMinutes(20));

        using var rotate = await world.Admin.PostAsync("/api/v1/keys/rotate");
        var second = (await rotate.Body()).GetProperty("id").GetString()!;
        await world.BackupAsync("erp");

        var artifacts = (await world.Admin.JsonAsync("/api/v1/catalog/artifacts?unit=sales")).GetProperty("items").EnumerateArray().ToList();
        Assert.Equal(2, artifacts.Count);
        Assert.Equal(second, artifacts[0].GetProperty("keyId").GetString());
        Assert.Equal(first, artifacts[1].GetProperty("keyId").GetString());

        foreach (var (artifact, name) in new[] { (artifacts[1], "sales_old_key"), (artifacts[0], "sales_new_key") })
        {
            using var started = await world.Admin.PostAsync("/api/v1/restores", new { artifactId = artifact.GetProperty("id").GetString(), sourceId = "erp", newDatabaseName = name });
            Assert.Equal(HttpStatusCode.Accepted, started.StatusCode);
            var finished = await world.WaitForOperationAsync((await started.Body()).GetProperty("id").GetString()!);
            Assert.True(finished.GetProperty("state").GetString() == "succeeded", finished.ToString());
        }

        Assert.Contains(world.Engine.Restored, r => r.Database == "sales_old_key");
        Assert.Contains(world.Engine.Restored, r => r.Database == "sales_new_key");

        var summary = await world.Admin.JsonAsync("/api/v1/keys/summary");
        var retired = Key(summary, first);
        Assert.Equal("retired", retired.GetProperty("state").GetString());
        Assert.False(retired.GetProperty("deletable").GetBoolean());
        Assert.Equal("key.still-needed", retired.GetProperty("deleteBlockedBy").GetString());
        Assert.NotEqual("not-needed", retired.GetProperty("needed").GetProperty("state").GetString());
        Assert.True(retired.GetProperty("liveBackups").GetInt32() > 0);
        Assert.Equal(1, retired.GetProperty("sources").GetInt32());
        Assert.Equal(1, retired.GetProperty("targets").GetInt32());
        Assert.Equal("rotation", Key(summary, second).GetProperty("createdHow").GetString());
        Assert.Equal("admin", Key(summary, second).GetProperty("createdBy").GetString());
        Assert.Equal("first-key", retired.GetProperty("createdHow").GetString());
        Assert.NotNull(retired.GetProperty("retiredUtc").GetString());
        Assert.Equal(1, summary.GetProperty("activeKeys").GetInt32());
        Assert.Equal(1, summary.GetProperty("retiredKeys").GetInt32());
        var vault = summary.GetProperty("vault");
        Assert.Equal(
            vault.GetProperty("protector").GetString() == "keyfile" && vault.GetProperty("keyFilePath").GetString()!.StartsWith(Path.GetDirectoryName(vault.GetProperty("vaultPath").GetString()!)!, StringComparison.Ordinal),
            vault.GetProperty("keyBesideVault").GetBoolean());

        using var refused = await world.Admin.DeleteAsync($"/api/v1/keys/{first}?confirmation={first}");
        Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
        Assert.Equal("key.still-needed", await refused.Code());
        using var active = await world.Admin.DeleteAsync($"/api/v1/keys/{second}?confirmation={second}");
        Assert.Equal(HttpStatusCode.Conflict, active.StatusCode);
        Assert.Equal(KeyringErrors.ActiveKeyNotRemovable, await active.Code());
        var audit = await world.Factory.AuditAsync();
        Assert.Contains(audit, a => a.Action == "key.deleted" && a.Outcome == AuditOutcome.Failure && a.TargetId == first && a.Detail!.Contains("key.still-needed", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ARetiredKeyThatNothingNeedsIsDeletedOnlyWithItsIdAsConfirmation()
    {
        await using var factory = new LaganorFactory();
        using var admin = await factory.CompleteSetupAsync();
        using var created = await admin.PostAsync("/api/v1/keys/rotate");
        var first = (await created.Body()).GetProperty("id").GetString()!;
        using var rotated = await admin.PostAsync("/api/v1/keys/rotate");

        var summary = await admin.JsonAsync("/api/v1/keys/summary");
        Assert.True(Key(summary, first).GetProperty("deletable").GetBoolean());
        Assert.Equal("not-needed", Key(summary, first).GetProperty("needed").GetProperty("state").GetString());

        using var unconfirmed = await admin.DeleteAsync($"/api/v1/keys/{first}");
        using var wrong = await admin.DeleteAsync($"/api/v1/keys/{first}?confirmation=0000-0000");
        using var deleted = await admin.DeleteAsync($"/api/v1/keys/{first}?confirmation={first}");
        using var again = await admin.DeleteAsync($"/api/v1/keys/{first}?confirmation={first}");

        Assert.Equal(HttpStatusCode.BadRequest, unconfirmed.StatusCode);
        Assert.Equal(KeyringErrors.RemovalNotConfirmed, await unconfirmed.Code());
        Assert.Equal(HttpStatusCode.BadRequest, wrong.StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, deleted.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, again.StatusCode);
        var keys = await admin.JsonAsync("/api/v1/keys");
        Assert.Equal(1, keys.GetArrayLength());
        var audit = await factory.AuditAsync();
        Assert.Contains(audit, a => a.Action == "key.deleted" && a.Outcome == AuditOutcome.Success && a.TargetId == first && a.Actor.Name == "admin");
    }

    [Fact]
    public async Task EscrowConfirmationDrivesTheOverviewWarningAndItsSwitches()
    {
        await using var factory = new LaganorFactory();
        using var admin = await factory.CompleteSetupAsync();
        using var created = await admin.PostAsync("/api/v1/keys/rotate");
        var key = (await created.Body()).GetProperty("id").GetString()!;

        Assert.Contains(await WarningsAsync(admin), w => w == ("overview.escrow-unconfirmed", key));

        using var exported = await admin.PostAsync($"/api/v1/keys/{key}/escrow", new { passphrase = Passphrase });
        Assert.Equal(HttpStatusCode.OK, exported.StatusCode);
        var document = await exported.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        Assert.DoesNotContain(Passphrase, document, StringComparison.Ordinal);
        using var wrong = await admin.PostAsync($"/api/v1/keys/{key}/escrow/confirm", new { document, passphrase = "not-the-passphrase-1" });
        Assert.Equal(HttpStatusCode.BadRequest, wrong.StatusCode);
        Assert.Contains(await WarningsAsync(admin), w => w.Code == "overview.escrow-unconfirmed");

        using var confirmed = await admin.PostAsync($"/api/v1/keys/{key}/escrow/confirm", new { document, passphrase = Passphrase });
        Assert.Equal(HttpStatusCode.OK, confirmed.StatusCode);
        Assert.DoesNotContain(await WarningsAsync(admin), w => w.Code.StartsWith("overview.escrow", StringComparison.Ordinal));
        Assert.Equal("confirmed", Key(await admin.JsonAsync("/api/v1/keys/summary"), key).GetProperty("escrow").GetProperty("standing").GetString());

        await UpdateEncryptionAsync(admin, new { enabled = true, chunkSize = BackupCipher.DefaultChunkSize, escrowWarning = true, escrowReconfirm = true, escrowReconfirmMonths = 6, rotationEnabled = false, rotationIntervalMonths = 12 });
        factory.Time.Advance(TimeSpan.FromDays(186));
        using var later = await factory.SignInAsync("admin", TestPasswords.Admin);
        Assert.Contains(await WarningsAsync(later), w => w == ("overview.escrow-confirmation-due", key));
        var due = Key(await later.JsonAsync("/api/v1/keys/summary"), key).GetProperty("escrow");
        Assert.Equal("confirmation-due", due.GetProperty("standing").GetString());
        Assert.Equal(due.GetProperty("confirmedUtc").GetDateTimeOffset().AddMonths(6), due.GetProperty("confirmationDueUtc").GetDateTimeOffset());

        await UpdateEncryptionAsync(later, new { enabled = true, chunkSize = BackupCipher.DefaultChunkSize, escrowWarning = false, escrowReconfirm = true, escrowReconfirmMonths = 6, rotationEnabled = false, rotationIntervalMonths = 12 });
        Assert.DoesNotContain(await WarningsAsync(later), w => w.Code.StartsWith("overview.escrow", StringComparison.Ordinal));
        var overview = await later.JsonAsync("/api/v1/overview");
        Assert.Contains(key, overview.GetProperty("keys").GetProperty("unconfirmedEscrow").EnumerateArray().Select(e => e.GetString()));

        var audit = await factory.AuditAsync();
        Assert.Contains(audit, a => a.Action == "key.escrow-confirmed" && a.Outcome == AuditOutcome.Failure);
        Assert.Contains(audit, a => a.Action == "key.escrow-confirmed" && a.Outcome == AuditOutcome.Success && a.TargetId == key);
        Assert.Contains(audit, a => a.Action == "settings.updated" && a.TargetId == "encryption" && a.Detail!.Contains("escrowReconfirm", StringComparison.Ordinal));
        Assert.DoesNotContain(audit, a => (a.Detail ?? "").Contains(Passphrase, StringComparison.Ordinal));
    }

    [Fact]
    public async Task TheSchedulerRotatesTheKeyWhenTheIntervalHasPassed()
    {
        await using var factory = new LaganorFactory();
        using var admin = await factory.CompleteSetupAsync();
        using var created = await admin.PostAsync("/api/v1/keys/rotate");
        var first = (await created.Body()).GetProperty("id").GetString()!;
        var createdUtc = (await created.Body()).GetProperty("createdUtc").GetDateTimeOffset();

        await UpdateEncryptionAsync(admin, new { enabled = true, chunkSize = BackupCipher.DefaultChunkSize, escrowWarning = true, escrowReconfirm = false, escrowReconfirmMonths = 6, rotationEnabled = true, rotationIntervalMonths = 1 });
        var summary = await admin.JsonAsync("/api/v1/keys/summary");
        Assert.Equal(createdUtc.AddMonths(1), summary.GetProperty("rotation").GetProperty("nextUtc").GetDateTimeOffset());
        Assert.Equal(1, (await admin.JsonAsync("/api/v1/keys")).GetArrayLength());

        factory.Time.Advance(TimeSpan.FromDays(32));
        using var later = await factory.SignInAsync("admin", TestPasswords.Admin);
        var audit = await factory.AuditWithAsync("key.rotated");

        var keys = await later.JsonAsync("/api/v1/keys");
        Assert.Equal(2, keys.GetArrayLength());
        var active = keys.EnumerateArray().Single(k => k.GetProperty("state").GetString() == "active").GetProperty("id").GetString()!;
        Assert.NotEqual(first, active);
        var rotation = Assert.Single(audit, a => a.Action == "key.rotated" && a.Actor.Name == AuditActor.SystemName);
        Assert.Equal(active, rotation.TargetId);
        Assert.Contains("\"scheduled\":true", rotation.Detail!, StringComparison.Ordinal);
        Assert.Contains(first, rotation.Detail!, StringComparison.Ordinal);
        Assert.Contains(await WarningsAsync(later), w => w == ("overview.escrow-unconfirmed", active));
        var after = await later.JsonAsync("/api/v1/keys/summary");
        Assert.Equal("scheduled-rotation", Key(after, active).GetProperty("createdHow").GetString());
        Assert.True(after.GetProperty("rotation").GetProperty("nextUtc").GetDateTimeOffset() > factory.Time.GetUtcNow());
    }

    [Fact]
    public async Task RefusedKeyActionsAreAuditedWithTheRole()
    {
        await using var factory = new LaganorFactory();
        using var admin = await factory.CompleteSetupAsync();
        using var created = await admin.PostAsync("/api/v1/keys/rotate");
        var key = (await created.Body()).GetProperty("id").GetString()!;
        await LaganorFactory.CreateUserAsync(admin, "ayse", UserRole.Operator);
        using var ayse = await factory.SignInAsync("ayse", TestPasswords.Other, remote: "10.20.4.31");

        using var export = await ayse.PostAsync($"/api/v1/keys/{key}/escrow", new { passphrase = Passphrase });
        using var read = await ayse.GetAsync("/api/v1/keys/summary");

        Assert.Equal(HttpStatusCode.Forbidden, export.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, read.StatusCode);
        var audit = await factory.AuditAsync();
        var denied = Assert.Single(audit, a => a.Action == "key.escrow-exported" && a.Outcome == AuditOutcome.Denied);
        Assert.Equal("ayse", denied.Actor.Name);
        Assert.Equal(key, denied.TargetId);
        Assert.Equal("10.20.4.31", denied.SourceAddress);
        Assert.Contains("operator", denied.Detail!, StringComparison.Ordinal);
        Assert.DoesNotContain(Passphrase, denied.Detail!, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheReferenceFilesForReadingBackupsWithoutLaganorAreServed()
    {
        await using var factory = new LaganorFactory();
        using var admin = await factory.CompleteSetupAsync();

        using var format = await admin.GetAsync("/api/v1/keys/reference/encryption-format.md");
        using var script = await admin.GetAsync("/api/v1/keys/reference/decrypt_laganor_backup.py");
        using var other = await admin.GetAsync("/api/v1/keys/reference/laganor.db");

        Assert.Equal(HttpStatusCode.OK, format.StatusCode);
        Assert.Contains("# ", await format.Content.ReadAsStringAsync(TestContext.Current.CancellationToken), StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.OK, script.StatusCode);
        Assert.Contains("def ", await script.Content.ReadAsStringAsync(TestContext.Current.CancellationToken), StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.NotFound, other.StatusCode);
    }

    internal static JsonElement Key(JsonElement summary, string id)
        => summary.GetProperty("keys").EnumerateArray().Single(k => k.GetProperty("id").GetString() == id);

    private static async Task<List<(string Code, string? Subject)>> WarningsAsync(ApiSession session)
        => [.. (await session.JsonAsync("/api/v1/overview")).GetProperty("warnings").EnumerateArray()
            .Select(w => (w.GetProperty("code").GetString()!, w.TryGetProperty("subject", out var s) ? s.GetString() : null))];

    private static async Task UpdateEncryptionAsync(ApiSession admin, object value)
    {
        using var current = await admin.GetAsync("/api/v1/settings/encryption");
        using var updated = await admin.PutAsync("/api/v1/settings/encryption", value, current.ETag());
        Assert.True(updated.StatusCode == HttpStatusCode.OK, await updated.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
    }
}
