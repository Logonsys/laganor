using Laganor.Core.Configuration;
using Laganor.Persistence.Settings;
using Xunit;

namespace Laganor.Persistence.Tests;

public sealed class SettingsRepositoryTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task AnUnstoredSectionReadsAsDefaultsWithVersionZero()
    {
        await using var database = await TestDatabase.CreateAsync();

        var retention = await database.Settings.GetAsync(SettingsSections.Retention, Ct);
        var history = await database.Settings.GetAsync(SettingsSections.History, Ct);

        Assert.Equal(0, retention.Version);
        Assert.Null(retention.UpdatedUtc);
        Assert.Equivalent(new RetentionOptions(), retention.Value, strict: true);
        Assert.Equal(400, history.Value.RetentionDays);
    }

    [Fact]
    public async Task EverySectionRoundTripsAsAVersionedDocument()
    {
        await using var database = await TestDatabase.CreateAsync();
        var backup = new BackupOptions { StagingDirectory = "/srv/stage", Compression = false, VerifyAfterBackup = false };
        var encryption = new EncryptionOptions { Enabled = false, ChunkSize = 1024 * 1024 };
        var schedule = new ScheduleOptions { Enabled = false, Cron = "0 15 1 ? * MON-FRI", TimeZone = "Europe/Istanbul" };
        var retention = new RetentionOptions { LocalDays = 1, RemoteDays = 90, KeepLastPerDatabase = 3 };
        var history = new HistoryOptions { RetentionDays = 30 };

        await database.Settings.UpdateAsync(SettingsSections.Backup, backup, 0, Ct);
        await database.Settings.UpdateAsync(SettingsSections.Encryption, encryption, 0, Ct);
        await database.Settings.UpdateAsync(SettingsSections.Schedule, schedule, 0, Ct);
        await database.Settings.UpdateAsync(SettingsSections.Retention, retention, 0, Ct);
        await database.Settings.UpdateAsync(SettingsSections.History, history, 0, Ct);

        Assert.Equivalent(backup, (await database.Settings.GetAsync(SettingsSections.Backup, Ct)).Value, strict: true);
        Assert.Equivalent(encryption, (await database.Settings.GetAsync(SettingsSections.Encryption, Ct)).Value, strict: true);
        Assert.Equivalent(schedule, (await database.Settings.GetAsync(SettingsSections.Schedule, Ct)).Value, strict: true);
        Assert.Equivalent(retention, (await database.Settings.GetAsync(SettingsSections.Retention, Ct)).Value, strict: true);
        Assert.Equivalent(history, (await database.Settings.GetAsync(SettingsSections.History, Ct)).Value, strict: true);
        Assert.Equal(5, database.Scalar("SELECT COUNT(*) FROM settings WHERE schema_version = 1 AND version = 1"));
        Assert.Equal(1, database.Scalar("SELECT COUNT(*) FROM settings WHERE section = 'schedule' AND document LIKE '%Europe/Istanbul%'"));
    }

    [Fact]
    public async Task UpdatesNeedTheCurrentVersion()
    {
        await using var database = await TestDatabase.CreateAsync();
        var first = await database.Settings.UpdateAsync(SettingsSections.Retention, new RetentionOptions { LocalDays = 5 }, 0, Ct);

        var second = await database.Settings.UpdateAsync(SettingsSections.Retention, new RetentionOptions { LocalDays = 6 }, first.Version, Ct);
        var staleFromZero = await Assert.ThrowsAsync<PersistenceException>(
            () => database.Settings.UpdateAsync(SettingsSections.Retention, new RetentionOptions { LocalDays = 7 }, 0, Ct));
        var stale = await Assert.ThrowsAsync<PersistenceException>(
            () => database.Settings.UpdateAsync(SettingsSections.Retention, new RetentionOptions { LocalDays = 8 }, first.Version, Ct));

        Assert.Equal(1, first.Version);
        Assert.Equal(2, second.Version);
        Assert.Equal(PersistenceErrors.ConcurrencyConflict, staleFromZero.Code);
        Assert.Equal(PersistenceErrors.ConcurrencyConflict, stale.Code);
        Assert.Equal(6, (await database.Settings.GetAsync(SettingsSections.Retention, Ct)).Value.LocalDays);
    }

    [Fact]
    public async Task UpdatingANeverStoredSectionWithANonZeroVersionIsAConflict()
    {
        await using var database = await TestDatabase.CreateAsync();

        var ex = await Assert.ThrowsAsync<PersistenceException>(
            () => database.Settings.UpdateAsync(SettingsSections.Backup, new BackupOptions(), 3, Ct));

        Assert.Equal(PersistenceErrors.ConcurrencyConflict, ex.Code);
    }

    [Fact]
    public async Task InvalidSettingsAreRejectedWithTypedErrors()
    {
        await using var database = await TestDatabase.CreateAsync();

        var schedule = await Assert.ThrowsAsync<PersistenceValidationException>(() => database.Settings.UpdateAsync(
            SettingsSections.Schedule,
            new ScheduleOptions { Cron = "nightly", TimeZone = "Mars/Olympus" },
            0,
            Ct));
        var encryption = await Assert.ThrowsAsync<PersistenceValidationException>(() => database.Settings.UpdateAsync(
            SettingsSections.Encryption,
            new EncryptionOptions { ChunkSize = 10 },
            0,
            Ct));
        var history = await Assert.ThrowsAsync<PersistenceValidationException>(() => database.Settings.UpdateAsync(
            SettingsSections.History,
            new HistoryOptions { RetentionDays = 0 },
            0,
            Ct));

        Assert.Equal(["schedule.cron", "schedule.timeZone"], schedule.Errors.Select(e => e.Field));
        Assert.Equal("encryption.chunkSize", Assert.Single(encryption.Errors).Field);
        Assert.Equal(new ValidationError("history.retentionDays", ValidationCodes.OutOfRange), Assert.Single(history.Errors));
        Assert.Equal(0, database.Scalar("SELECT COUNT(*) FROM settings"));
    }

    [Fact]
    public async Task ADocumentWithANewerSchemaVersionIsRefused()
    {
        await using var database = await TestDatabase.CreateAsync();
        await database.Settings.UpdateAsync(SettingsSections.Retention, new RetentionOptions(), 0, Ct);
        database.Execute("UPDATE settings SET schema_version = 2 WHERE section = 'retention'");

        var ex = await Assert.ThrowsAsync<PersistenceException>(() => database.Settings.GetAsync(SettingsSections.Retention, Ct));

        Assert.Equal(PersistenceErrors.SettingsSchemaUnsupported, ex.Code);
    }

    [Fact]
    public async Task ACorruptedDocumentIsReportedAsInvalid()
    {
        await using var database = await TestDatabase.CreateAsync();
        await database.Settings.UpdateAsync(SettingsSections.Retention, new RetentionOptions(), 0, Ct);
        database.Execute("UPDATE settings SET document = '{\"localDays\":\"x\"}' WHERE section = 'retention'");

        var ex = await Assert.ThrowsAsync<PersistenceException>(() => database.Settings.GetAsync(SettingsSections.Retention, Ct));

        Assert.Equal(PersistenceErrors.SettingsDocumentInvalid, ex.Code);
    }

    [Fact]
    public void SectionNamesAreUniqueAndStable()
        => Assert.Equal(
            ["backup", "encryption", "schedule", "retention", "history", "security", "clock", "heartbeat", "mailServer", "sso", "updates"],
            SettingsSections.All.Select(s => s.Name));
}
