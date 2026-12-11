using System.Text.Json.Nodes;
using Laganor.Core.Auditing;
using Laganor.Core.Storage;
using Laganor.Persistence.Audit;
using Laganor.Storage.Contract;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Laganor.Persistence.Tests;

public sealed class StorageTargetRepositoryTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static StorageTarget Target(string id, string? name = null)
    {
        var target = InMemoryStorageProvider.Target(id);
        target.Name = name ?? $"Target {id}";
        target.Retention = new StorageRetentionPolicy { Days = 30, KeepLastPerUnit = 3 };
        target.BandwidthLimitBytesPerSecond = 10 * 1024 * 1024;
        target.Retry = new StorageRetryOptions { MaxAttempts = 6, InitialDelay = TimeSpan.FromSeconds(5), MaxDelay = TimeSpan.FromMinutes(2) };
        target.Settings[InMemoryStorageProvider.OptionsSetting] = new JsonObject { ["region"] = "eu-central", ["list"] = new JsonArray(1, 2) };
        return target;
    }

    [Fact]
    public async Task ATargetRoundTripsWithEveryField()
    {
        await using var database = await TestDatabase.CreateAsync();

        var created = await database.Targets.CreateAsync(Target("nas", "NAS"), "alice", Ct);
        var loaded = (await database.Targets.GetStoredAsync("nas", Ct))!;
        var listed = Assert.Single(await database.Targets.ListAsync(Ct));

        Assert.Equal(1, created.Version);
        Assert.Equal(TestDatabase.Start, created.CreatedUtc);
        Assert.Equal("NAS", loaded.Target.Name);
        Assert.Equal(InMemoryStorageProvider.ProviderKind, loaded.Target.Kind);
        Assert.Equal("eu-central", loaded.Target.Settings[InMemoryStorageProvider.OptionsSetting]!["region"]!.GetValue<string>());
        Assert.Equal(30, loaded.Target.Retention!.Days);
        Assert.Equal(3, loaded.Target.Retention.KeepLastPerUnit);
        Assert.Equal(10 * 1024 * 1024, loaded.Target.BandwidthLimitBytesPerSecond);
        Assert.Equal(TimeSpan.FromMinutes(2), loaded.Target.Retry.MaxDelay);
        Assert.Equal(6, listed.Retry.MaxAttempts);
        Assert.Same(database.Targets, database.Provider.GetRequiredService<IStorageTargetStore>());
    }

    [Fact]
    public async Task UpdatesUseOptimisticConcurrencyAndTheKindCannotChange()
    {
        await using var database = await TestDatabase.CreateAsync();
        var created = await database.Targets.CreateAsync(Target("nas"), cancellationToken: Ct);
        var changed = created.Target.Clone();
        changed.Name = "Renamed";

        var updated = await database.Targets.UpdateAsync(changed, created.Version, cancellationToken: Ct);
        var conflict = await Assert.ThrowsAsync<PersistenceException>(() => database.Targets.UpdateAsync(changed, created.Version, cancellationToken: Ct));
        changed.Kind = "other";
        var kind = await Assert.ThrowsAsync<PersistenceValidationException>(() => database.Targets.UpdateAsync(changed, updated.Version, cancellationToken: Ct));

        Assert.Equal(2, updated.Version);
        Assert.Equal("Renamed", updated.Target.Name);
        Assert.Equal(PersistenceErrors.ConcurrencyConflict, conflict.Code);
        Assert.Contains(kind.Errors, e => e.Field == "kind");
    }

    [Fact]
    public async Task IdsAndNamesAreUnique()
    {
        await using var database = await TestDatabase.CreateAsync();
        await database.Targets.CreateAsync(Target("nas", "Backup NAS"), cancellationToken: Ct);

        var sameId = await Assert.ThrowsAsync<PersistenceException>(() => database.Targets.CreateAsync(Target("nas", "Other"), cancellationToken: Ct));
        var sameName = await Assert.ThrowsAsync<PersistenceException>(() => database.Targets.CreateAsync(Target("other", " backup nas "), cancellationToken: Ct));

        Assert.Equal(PersistenceErrors.AlreadyExists, sameId.Code);
        Assert.Equal(PersistenceErrors.DuplicateName, sameName.Code);
    }

    [Fact]
    public async Task InvalidTargetsAreRefusedWithFieldCodes()
    {
        await using var database = await TestDatabase.CreateAsync();
        var target = Target("Bad Id");
        target.Settings["secretAccessKey"] = "AKIA-not-allowed";
        target.Settings.Remove(InMemoryStorageProvider.BucketSetting);

        var ex = await Assert.ThrowsAsync<PersistenceValidationException>(() => database.Targets.CreateAsync(target, cancellationToken: Ct));
        var unknown = Target("s3");
        unknown.Kind = "s3";
        var kind = await Assert.ThrowsAsync<PersistenceValidationException>(() => database.Targets.CreateAsync(unknown, cancellationToken: Ct));

        Assert.Contains(new ValidationError("id", StorageErrorCodes.SettingInvalid), ex.Errors);
        Assert.Contains(new ValidationError("settings.secretAccessKey", StorageErrorCodes.SecretValueNotAllowed), ex.Errors);
        Assert.Contains(new ValidationError("settings.bucket", "memory.bucket-required"), ex.Errors);
        Assert.Contains(new ValidationError("kind", StorageErrorCodes.UnknownProvider), kind.Errors);
        Assert.Equal(0, database.Scalar("SELECT COUNT(*) FROM storage_targets"));
    }

    [Fact]
    public async Task EveryChangeIsAudited()
    {
        await using var database = await TestDatabase.CreateAsync();
        var created = await database.Targets.CreateAsync(Target("nas"), "alice", Ct);
        var disabled = await database.Targets.SetEnabledAsync("nas", false, created.Version, "bob", Ct);
        var changed = disabled.Target.Clone();
        changed.Enabled = true;
        changed.Name = "New name";
        var updated = await database.Targets.UpdateAsync(changed, disabled.Version, "carol", Ct);
        await database.Targets.DeleteAsync("nas", updated.Version, "dave", Ct);

        var records = (await database.Audit.QueryAsync(new AuditQuery { ActionPrefix = "storage-target." }, Ct)).Items.Reverse().ToList();

        Assert.Equal(
            [
                (AuditActions.StorageTargetCreated, "alice"),
                (AuditActions.StorageTargetDisabled, "bob"),
                (AuditActions.StorageTargetUpdated, "carol"),
                (AuditActions.StorageTargetEnabled, "carol"),
                (AuditActions.StorageTargetDeleted, "dave"),
            ],
            records.Select(r => (r.Action, r.Actor.Name)));
        Assert.All(records, r =>
        {
            Assert.Equal(AuditTargetTypes.StorageTarget, r.TargetType);
            Assert.Equal("nas", r.TargetId);
            Assert.Contains("\"kind\":\"memory\"", r.Detail, StringComparison.Ordinal);
        });
        Assert.True((await database.Audit.VerifyAsync(Ct)).IsIntact);
    }

    [Fact]
    public async Task SecretsLiveOnlyInTheVaultUnderThePerTargetNameAndGoWithTheTarget()
    {
        await using var database = await TestDatabase.CreateAsync();
        var created = await database.Targets.CreateAsync(Target("nas"), cancellationToken: Ct);

        await database.Targets.SetSecretAsync("nas", InMemoryStorageProvider.AccessSecretName, [1, 2, 3], "alice", Ct);
        var unknown = await Assert.ThrowsAsync<PersistenceValidationException>(
            () => database.Targets.SetSecretAsync("nas", "other-secret", [9], cancellationToken: Ct));
        var stored = database.Secrets.GetBytes("storage-nas-access-secret");
        var rows = database.Scalar("SELECT COUNT(*) FROM storage_targets WHERE settings LIKE '%access-secret%' OR settings LIKE '%AQID%'");
        await database.Targets.DeleteAsync("nas", created.Version, cancellationToken: Ct);

        Assert.Equal([1, 2, 3], stored);
        Assert.Contains(unknown.Errors, e => e.Field == "secretKey");
        Assert.Equal(0, rows);
        Assert.Null(database.Secrets.GetBytes("storage-nas-access-secret"));
        var audit = (await database.Audit.QueryAsync(new AuditQuery { Action = AuditActions.StorageTargetUpdated }, Ct)).Items.Single();
        Assert.Contains("secretChanged", audit.Detail, StringComparison.Ordinal);
        Assert.DoesNotContain("AQID", audit.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task DeletingAMissingTargetIsNotFound()
    {
        await using var database = await TestDatabase.CreateAsync();

        var ex = await Assert.ThrowsAsync<PersistenceException>(() => database.Targets.DeleteAsync("ghost", 1, cancellationToken: Ct));

        Assert.Equal(PersistenceErrors.NotFound, ex.Code);
        Assert.Null(await database.Targets.GetAsync("ghost", Ct));
    }

    [Fact]
    public async Task ServerProfilesKeepTheirTargetListAndValidateIt()
    {
        await using var database = await TestDatabase.CreateAsync();
        var profile = Samples.Profile("erp");
        profile.StorageTargets = ["nas", "offsite"];

        await database.Profiles.CreateAsync(profile, Ct);
        var loaded = (await database.Profiles.GetAsync("erp", Ct))!.Profile;
        var invalid = Samples.Profile("crm");
        invalid.StorageTargets = ["nas", "nas", "Bad Id"];
        invalid.StoragePrefix = "a/../b";
        var ex = await Assert.ThrowsAsync<PersistenceValidationException>(() => database.Profiles.CreateAsync(invalid, Ct));

        Assert.Equal(["nas", "offsite"], loaded.StorageTargets);
        Assert.Contains(new ValidationError("storageTargets", ValidationCodes.Duplicate), ex.Errors);
        Assert.Contains(new ValidationError("storageTargets", ValidationCodes.InvalidFormat), ex.Errors);
        Assert.Contains(new ValidationError("storagePrefix", ValidationCodes.InvalidFormat), ex.Errors);
    }

    [Fact]
    public async Task TheAuditRecorderWritesChainedRecords()
    {
        await using var database = await TestDatabase.CreateAsync();
        var recorder = database.Provider.GetRequiredService<IAuditRecorder>();

        await recorder.RecordAsync(
            new AuditEvent(AuditActions.CatalogRebuilt)
            {
                ActorName = "local:admin",
                TargetType = AuditTargetTypes.StorageTarget,
                TargetId = "nas",
                Succeeded = false,
                Detail = new Dictionary<string, string?> { ["count"] = "3", ["long"] = new string('x', 2000) },
            },
            Ct);
        await recorder.RecordAsync(new AuditEvent(AuditActions.BackupRefused), Ct);

        var records = (await database.Audit.QueryAsync(new AuditQuery(), Ct)).Items;
        Assert.IsType<AuditRecorder>(recorder);
        Assert.Equal(AuditOutcome.Failure, records[1].Outcome);
        Assert.Equal("local:admin", records[1].Actor.Name);
        Assert.Contains("\"count\":\"3\"", records[1].Detail, StringComparison.Ordinal);
        Assert.True(records[1].Detail!.Length < 1000);
        Assert.Equal(AuditActor.SystemName, records[0].Actor.Name);
        Assert.Null(records[0].Detail);
    }
}
