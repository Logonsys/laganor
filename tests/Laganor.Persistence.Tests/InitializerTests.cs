using Laganor.Core.Platform;
using Laganor.Persistence.Initialization;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Laganor.Persistence.Tests;

public sealed class InitializerTests
{
    private const string InitialMigration = "20261201144904_Initial";
    private const string SecondMigration = "20261201144922_RunHistoryAndAuditLog";
    private const string ThirdMigration = "20261201164946_Identity";
    private const string FourthMigration = "20261201181821_StorageCatalog";
    private const string FifthMigration = "20261201223350_KeyEscrows";
    private const string SixthMigration = "20261202003110_SetupAndSecondFactor";
    private const string SeventhMigration = "20261202121647_CheckAcknowledgements";
    private const string EighthMigration = "20261202132916_StorageTargetConsole";
    private const string NinthMigration = "20261202153218_BackupConsole";
    private const string TenthMigration = "20261202183202_BackupJobs";
    private const string EleventhMigration = "20261203031649_RestoreRuns";
    private const string TwelfthMigration = "20261203124127_UsersAndKeys";
    private const string ThirteenthMigration = "20261203203934_ArtifactHold";
    private const string FourteenthMigration = "20261203224305_NotificationChannels";
    private const string FifteenthMigration = "20261204011926_JobAlarmState";
    private const string SixteenthMigration = "20261204031520_ImportedSecrets";
    private const string SeventeenthMigration = "20261204135215_ExternalSecretSources";
    private const string EighteenthMigration = "20261208111401_SingleSignOn";
    private const string NineteenthMigration = "20261210090159_CopyVerifiedTime";
    private const string TwentiethMigration = "20261210112428_RestoreDrills";
    private const string TwentyFirstMigration = "20261210142213_InstanceUnits";
    private const string TwentySecondMigration = "20261210183922_DirectWrite";
    private const string TwentyThirdMigration = "20261216160827_StagingShare";
    private const string TwentyFourthMigration = "20261218103813_UpdateCheck";
    private const string TwentyFifthMigration = "20261218115428_KeepPerDay";

    [Fact]
    public async Task AFreshDatabaseIsCreatedInThePrivateDirectoryAndFullyMigrated()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var database = await TestDatabase.CreateAsync(initialize: false);
        Assert.False(File.Exists(database.DatabasePath));

        var result = await database.Initializer.InitializeAsync(ct);

        Assert.True(result.Created);
        Assert.Equal([InitialMigration, SecondMigration, ThirdMigration, FourthMigration, FifthMigration, SixthMigration, SeventhMigration, EighthMigration, NinthMigration, TenthMigration, EleventhMigration, TwelfthMigration, ThirteenthMigration, FourteenthMigration, FifteenthMigration, SixteenthMigration, SeventeenthMigration, EighteenthMigration, NineteenthMigration, TwentiethMigration, TwentyFirstMigration, TwentySecondMigration, TwentyThirdMigration, TwentyFourthMigration, TwentyFifthMigration], result.AppliedMigrations);
        Assert.Null(result.SafetyCopyPath);
        Assert.Equal(Path.Combine(database.Paths.PrivateDirectory, "laganor.db"), result.DatabasePath);
        Assert.True((await database.Initializer.GetStatusAsync(ct)).IsCurrent);
        Assert.Equal("wal", ScalarText(database, "PRAGMA journal_mode;"));
        var hardening = database.Provider.GetRequiredService<IDataDirectoryHardening>();
        Assert.True(hardening.Check(database.Paths.PrivateDirectory).IsHardened, string.Join(", ", hardening.Check(database.Paths.PrivateDirectory).Findings.Select(f => f.Code)));
        Assert.True(hardening.CheckPrivateFile(database.DatabasePath).IsHardened);
        Assert.False(Directory.Exists(database.Paths.StagingDirectory));
    }

    [Fact]
    public async Task ConnectionsUseForeignKeysBusyTimeoutAndFullSynchronous()
    {
        await using var database = await TestDatabase.CreateAsync(busyTimeout: TimeSpan.FromMilliseconds(2500));
        await using var db = database.CreateContext();
        await db.Database.OpenConnectionAsync(TestContext.Current.CancellationToken);
        var connection = db.Database.GetDbConnection();

        Assert.Equal(1L, Pragma(connection, "foreign_keys"));
        Assert.Equal(2500L, Pragma(connection, "busy_timeout"));
        Assert.Equal(2L, Pragma(connection, "synchronous"));
    }

    [Fact]
    public async Task ASecondInitializationChangesNothing()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var database = await TestDatabase.CreateAsync();

        var result = await database.Initializer.InitializeAsync(ct);

        Assert.False(result.Created);
        Assert.Empty(result.AppliedMigrations);
        Assert.Null(result.SafetyCopyPath);
        Assert.Empty(SafetyCopies(database));
    }

    [Fact]
    public async Task UpgradingAnOlderDatabaseKeepsItsDataAndWritesATimestampedSafetyCopyFirst()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var database = await TestDatabase.CreateAsync(initialize: false);
        Directory.CreateDirectory(database.Paths.PrivateDirectory);
        await File.WriteAllBytesAsync(database.DatabasePath, [], ct);
        await using (var db = database.CreateContext())
        {
            await db.GetService<IMigrator>().MigrateAsync(InitialMigration, ct);
        }

        database.Execute(
            "INSERT INTO server_profiles (id, name, normalized_name, enabled, engine, connection_host, connection_port, connection_user_name, "
            + "connection_password_secret_name, connection_timeout_seconds, database_selection, engine_settings, staging_directory, "
            + "server_staging_directory, storage_prefix, cron, created_utc, updated_utc, version) VALUES ('erp', 'ERP', 'ERP', 1, 'sqlserver', "
            + "'erp.example', 1433, 'backup', 'db-password-erp', 20, '{}', '{}', NULL, NULL, NULL, NULL, 0, 0, 1);");
        database.Time.Set(new DateTimeOffset(2026, 12, 2, 3, 4, 5, 678, TimeSpan.Zero));

        var result = await database.Initializer.InitializeAsync(ct);

        Assert.False(result.Created);
        Assert.Equal([SecondMigration, ThirdMigration, FourthMigration, FifthMigration, SixthMigration, SeventhMigration, EighthMigration, NinthMigration, TenthMigration, EleventhMigration, TwelfthMigration, ThirteenthMigration, FourteenthMigration, FifteenthMigration, SixteenthMigration, SeventeenthMigration, EighteenthMigration, NineteenthMigration, TwentiethMigration, TwentyFirstMigration, TwentySecondMigration, TwentyThirdMigration, TwentyFourthMigration, TwentyFifthMigration], result.AppliedMigrations);
        Assert.Equal(database.DatabasePath + ".pre-migration-20261202T030405678Z", result.SafetyCopyPath);
        Assert.True(File.Exists(result.SafetyCopyPath));
        var upgraded = (await database.Profiles.GetAsync("erp", ct))!.Profile;
        Assert.Equal("ERP", upgraded.Name);
        Assert.Empty(upgraded.StorageTargets);
        Assert.Equal(0, (await database.History.QueryAsync(new History.RunHistoryQuery(), ct)).TotalCount);

        using var copy = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={result.SafetyCopyPath};Mode=ReadOnly;Pooling=False");
        copy.Open();
        Assert.Equal(1L, Count(copy, "SELECT COUNT(*) FROM server_profiles WHERE id = 'erp'"));
        Assert.Equal(1L, Count(copy, "SELECT COUNT(*) FROM \"__EFMigrationsHistory\""));
        Assert.Equal(0L, Count(copy, "SELECT COUNT(*) FROM sqlite_master WHERE name = 'audit_log'"));
        var hardening = database.Provider.GetRequiredService<IDataDirectoryHardening>();
        Assert.True(hardening.CheckPrivateFile(result.SafetyCopyPath!).IsHardened);
    }

    [Fact]
    public async Task ADatabaseFromANewerVersionIsRefusedAndLeftUntouched()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var database = await TestDatabase.CreateAsync();
        database.Execute("INSERT INTO \"__EFMigrationsHistory\" (\"MigrationId\", \"ProductVersion\") VALUES ('29991231000000_FromTheFuture', '99.0.0');");

        var ex = await Assert.ThrowsAsync<DatabaseVersionException>(() => database.Initializer.InitializeAsync(ct));

        Assert.Equal(PersistenceErrors.DatabaseNewerThanCode, ex.Code);
        Assert.Equal(["29991231000000_FromTheFuture"], ex.UnknownMigrations);
        Assert.True((await database.Initializer.GetStatusAsync(ct)).IsNewerThanCode);
        Assert.Empty(SafetyCopies(database));
        Assert.Equal(26, database.Scalar("SELECT COUNT(*) FROM \"__EFMigrationsHistory\""));
    }

    [Fact]
    public async Task RepositoriesNeverCreateOrMigrateTheDatabaseImplicitly()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var database = await TestDatabase.CreateAsync(initialize: false);

        var missing = await Assert.ThrowsAsync<PersistenceException>(() => database.Profiles.ListAsync(ct));

        Assert.Equal(PersistenceErrors.DatabaseNotInitialized, missing.Code);
        Assert.False(File.Exists(database.DatabasePath));

        Directory.CreateDirectory(database.Paths.PrivateDirectory);
        await File.WriteAllBytesAsync(database.DatabasePath, [], ct);
        var empty = await Assert.ThrowsAsync<PersistenceException>(() => database.Profiles.ListAsync(ct));
        Assert.Equal(PersistenceErrors.DatabaseNotInitialized, empty.Code);
        Assert.Throws<PersistenceException>(() => database.Options.CurrentValue);
    }

    [Fact]
    public async Task TheStatusOfAMissingDatabaseListsEveryMigrationAsPending()
    {
        await using var database = await TestDatabase.CreateAsync(initialize: false);

        var status = await database.Initializer.GetStatusAsync(TestContext.Current.CancellationToken);

        Assert.False(status.Exists);
        Assert.Equal([InitialMigration, SecondMigration, ThirdMigration, FourthMigration, FifthMigration, SixthMigration, SeventhMigration, EighthMigration, NinthMigration, TenthMigration, EleventhMigration, TwelfthMigration, ThirteenthMigration, FourteenthMigration, FifteenthMigration, SixteenthMigration, SeventeenthMigration, EighteenthMigration, NineteenthMigration, TwentiethMigration, TwentyFirstMigration, TwentySecondMigration, TwentyThirdMigration, TwentyFourthMigration, TwentyFifthMigration], status.PendingMigrations);
        Assert.False(File.Exists(database.DatabasePath));
    }

    [Fact]
    public async Task TheMigrationsMatchTheModel()
    {
        await using var database = await TestDatabase.CreateAsync();
        await using var db = database.CreateContext();

        Assert.False(db.Database.HasPendingModelChanges());
    }

    private static string[] SafetyCopies(TestDatabase database)
        => Directory.GetFiles(database.Paths.PrivateDirectory, "*" + DatabaseInitializer.SafetyCopyMarker + "*");

    private static string ScalarText(TestDatabase database, string sql)
    {
        using var connection = database.OpenRaw();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return (string)command.ExecuteScalar()!;
    }

    private static long Pragma(System.Data.Common.DbConnection connection, string name)
    {
        using var command = connection.CreateCommand();
        command.CommandText = $"PRAGMA {name};";
        return Convert.ToInt64(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture);
    }

    private static long Count(Microsoft.Data.Sqlite.SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return (long)command.ExecuteScalar()!;
    }
}
