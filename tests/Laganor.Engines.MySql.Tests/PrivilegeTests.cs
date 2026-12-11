using Xunit;

namespace Laganor.Engines.MySql.Tests;

public sealed class GrantSetTests
{
    [Fact]
    public void ReadsGlobalSchemaAndDynamicPrivileges()
    {
        var grants = GrantSet.Parse(
        [
            "GRANT RELOAD, PROCESS, REPLICATION CLIENT ON *.* TO `backup`@`%`",
            "GRANT BACKUP_ADMIN,SHOW_ROUTINE ON *.* TO `backup`@`%`",
            "GRANT SELECT, SHOW VIEW, TRIGGER, EVENT, LOCK TABLES ON `shop`.* TO `backup`@`%`",
            "GRANT `reporting`@`%` TO `backup`@`%`",
        ]);

        Assert.True(grants.HasGlobal(Privileges.Reload));
        Assert.True(grants.HasGlobal(Privileges.ShowRoutine));
        Assert.False(grants.HasGlobal(Privileges.Super));
        Assert.True(grants.Has(Privileges.ShowView, "shop"));
        Assert.True(grants.Has(Privileges.Select, "SHOP"));
        Assert.False(grants.Has(Privileges.Select, "crm"));
    }

    [Fact]
    public void AllPrivilegesCoverStaticButNotDynamicPrivileges()
    {
        var global = GrantSet.Parse(["GRANT ALL PRIVILEGES ON *.* TO `root`@`localhost` WITH GRANT OPTION"]);
        var schema = GrantSet.Parse(["GRANT ALL ON `crm`.* TO `app`@`%`"]);

        Assert.True(global.HasGlobal(Privileges.Reload));
        Assert.True(global.Has(Privileges.Event, "anything"));
        Assert.False(global.HasGlobal(Privileges.ShowRoutine));
        Assert.True(schema.Has(Privileges.LockTables, "crm"));
        Assert.False(schema.Has(Privileges.Process, "crm"));
        Assert.False(schema.HasGlobal(Privileges.Select));
    }

    [Fact]
    public void SchemaPatternsFollowTheGrantWildcardRules()
    {
        var grants = GrantSet.Parse(["GRANT SELECT ON `shop\\_%`.* TO `b`@`%`", "GRANT EVENT ON `a_c`.* TO `b`@`%`"]);

        Assert.True(grants.Has(Privileges.Select, "shop_eu"));
        Assert.False(grants.Has(Privileges.Select, "shopXeu"));
        Assert.True(grants.Has(Privileges.Event, "abc"));
        Assert.True(GrantSet.Matches("we``ird", "we``ird"));
    }

    [Fact]
    public void TableAndRoutineGrantsAreNotSchemaGrants()
    {
        var grants = GrantSet.Parse(
        [
            "GRANT SELECT (`id`, `name`), INSERT ON `shop`.`orders` TO `b`@`%`",
            "GRANT EXECUTE ON PROCEDURE `shop`.`p` TO `b`@`%`",
            "GRANT USAGE ON *.* TO `b`@`%` IDENTIFIED BY PASSWORD '*AB'",
        ]);

        Assert.False(grants.Has(Privileges.Select, "shop"));
        Assert.True(grants.HasTableLevelGrants("shop"));
        Assert.False(grants.HasTableLevelGrants("crm"));
    }

    [Fact]
    public void MariaDbPrivilegeNamesWithSpacesAreKept()
    {
        var grants = GrantSet.Parse(["GRANT BINLOG MONITOR, SHOW CREATE ROUTINE ON *.* TO `b`@`%`"]);

        Assert.True(grants.HasGlobal(Privileges.BinlogMonitor));
        Assert.True(grants.HasGlobal(Privileges.ShowCreateRoutine));
    }
}

public sealed class PreflightRuleTests
{
    private static SchemaDetails Schema(string name, int views = 0)
        => new(new SchemaInfo(name, 1024, "utf8mb4", "utf8mb4_0900_ai_ci", 3, ["InnoDB"], false), [], views, 0, 0, 100);

    [Fact]
    public void SelectTriggerAndEventAreAlwaysNeededShowViewOnlyWithViewsLockTablesOnlyWhenLocking()
    {
        var grants = GrantSet.Parse(["GRANT SELECT ON `shop`.* TO `b`@`%`", "GRANT SELECT, TRIGGER, EVENT ON `crm`.* TO `b`@`%`"]);

        var single = MySqlPreflight.MissingPrivileges(grants, ConsistencyMode.SingleTransaction, [Schema("shop", views: 1), Schema("crm")]);
        var locking = MySqlPreflight.MissingPrivileges(grants, ConsistencyMode.LockTables, [Schema("crm")]);

        var shop = Assert.Single(single);
        Assert.Equal("shop", shop.Schema);
        Assert.Equal([Privileges.Trigger, Privileges.Event, Privileges.ShowView], shop.Missing);
        Assert.Equal([Privileges.LockTables], Assert.Single(locking).Missing);
    }

    [Theory]
    [InlineData(false, "GRANT SHOW_ROUTINE ON *.* TO `b`@`%`", true)]
    [InlineData(false, "GRANT SELECT ON `mysql`.* TO `b`@`%`", false)]
    [InlineData(true, "GRANT SELECT ON `mysql`.* TO `b`@`%`", true)]
    [InlineData(true, "GRANT SELECT ON `mysql`.`proc` TO `b`@`%`", true)]
    [InlineData(true, "GRANT SELECT ON `mysql`.`user` TO `b`@`%`", false)]
    [InlineData(true, "GRANT SHOW CREATE ROUTINE ON *.* TO `b`@`%`", true)]
    [InlineData(true, "GRANT SELECT ON *.* TO `b`@`%`", true)]
    [InlineData(true, "GRANT USAGE ON *.* TO `b`@`%`", false)]
    public void RoutinesAreFullyReadableOnlyWithTheProductsRoutinePrivilege(bool mariaDb, string grant, bool expected)
    {
        var preflight = new MySqlPreflight(
            mariaDb ? EngineFlavor.MariaDb : EngineFlavor.MySql,
            new MySqlCatalog(EngineFlavor.MySql, new MySqlConnectionFactory()),
            new ClientToolLocator(),
            new ClientOptionFileFactory(new Core.AppPaths(Path.GetTempPath()), TimeProvider.System),
            new StaticOptionsMonitor<Core.Configuration.LaganorOptions>(new()),
            new Core.AppPaths(Path.GetTempPath()));

        Assert.Equal(expected, preflight.CanReadAllRoutines(GrantSet.Parse([grant])));
    }

    [Fact]
    public void NonTransactionalEnginesAreRecognized()
    {
        Assert.True(StorageEngines.IsSnapshotConsistent("InnoDB"));
        Assert.True(StorageEngines.IsSnapshotConsistent("BLACKHOLE"));
        Assert.True(StorageEngines.IsSnapshotConsistent(null));
        Assert.False(StorageEngines.IsSnapshotConsistent("MyISAM"));
        Assert.False(StorageEngines.IsSnapshotConsistent("Aria"));
        Assert.False(StorageEngines.IsSnapshotConsistent("MEMORY"));
    }
}

public sealed class BinaryLogCaptureTests
{
    private static ServerFacts Facts(bool binlog = true, bool readable = true, string[]? grants = null, string? managed = null)
        => new()
        {
            Product = ServerProduct.MySql,
            Version = new ServerVersion(8, 4, 13),
            VersionText = "8.4.13",
            BinaryLogEnabled = binlog,
            CanReadBinaryLogStatus = readable,
            Grants = GrantSet.Parse(grants ?? ["GRANT RELOAD, REPLICATION CLIENT ON *.* TO `b`@`%`"]),
            GrantsKnown = true,
            ManagedService = managed,
        };

    [Fact]
    public void MySqlUsesTheToolsSnapshotPositionOnlyWithReloadAndOutsideManagedServices()
    {
        var settings = new MySqlSettings();

        Assert.Equal(BinaryLogCaptureMode.Snapshot, BinaryLogCapture.Decide(EngineFlavor.MySql, Facts(), settings));
        Assert.Equal(BinaryLogCaptureMode.BeforeSnapshot, BinaryLogCapture.Decide(EngineFlavor.MySql, Facts(grants: ["GRANT REPLICATION CLIENT ON *.* TO `b`@`%`"]), settings));
        Assert.Equal(BinaryLogCaptureMode.BeforeSnapshot, BinaryLogCapture.Decide(EngineFlavor.MySql, Facts(managed: "Amazon RDS"), settings));
        Assert.Equal(BinaryLogCaptureMode.None, BinaryLogCapture.Decide(EngineFlavor.MySql, Facts(readable: false), settings));
        Assert.Equal(BinaryLogCaptureMode.None, BinaryLogCapture.Decide(EngineFlavor.MySql, Facts(binlog: false), settings));
        Assert.Equal(BinaryLogCaptureMode.None, BinaryLogCapture.Decide(EngineFlavor.MySql, Facts(), new MySqlSettings { RecordBinaryLogPosition = false }));
        Assert.Equal(BinaryLogCaptureMode.BeforeSnapshot, BinaryLogCapture.Decide(EngineFlavor.MySql, Facts(), new MySqlSettings { Consistency = ConsistencyMode.LockTables }));
    }

    [Fact]
    public void AMySqlToolThatSpeaksANewerBinaryLogSyntaxThanTheServerFallsBackToTheApproximatePosition()
    {
        var old = Facts() with { Version = new ServerVersion(8, 0, 46) };
        var settings = new MySqlSettings();

        Assert.Equal(BinaryLogCaptureMode.BeforeSnapshot, BinaryLogCapture.Decide(EngineFlavor.MySql, old, settings, new ServerVersion(26, 10, 0)));
        Assert.Equal(BinaryLogCaptureMode.Snapshot, BinaryLogCapture.Decide(EngineFlavor.MySql, old, settings, new ServerVersion(8, 0, 46)));
        Assert.Equal(BinaryLogCaptureMode.Snapshot, BinaryLogCapture.Decide(EngineFlavor.MySql, Facts(), settings, new ServerVersion(26, 10, 0)));
    }

    [Fact]
    public void MariaDbTakesTheExactPositionFromTheConsistentSnapshotWithoutReload()
    {
        var settings = new MySqlSettings();

        Assert.Equal(BinaryLogCaptureMode.Snapshot, BinaryLogCapture.Decide(EngineFlavor.MariaDb, Facts(grants: ["GRANT BINLOG MONITOR ON *.* TO `b`@`%`"]), settings));
        Assert.Equal(BinaryLogCaptureMode.GtidOnly, BinaryLogCapture.Decide(EngineFlavor.MariaDb, Facts(readable: false), settings));
    }
}
