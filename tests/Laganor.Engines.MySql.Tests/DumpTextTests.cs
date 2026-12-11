using System.Text;
using Xunit;

namespace Laganor.Engines.MySql.Tests;

public sealed class DumpInspectorTests
{
    private static readonly string _mySqlDump = SqlText.Lines(
        "-- MySQL dump 10.13  Distrib 26.10.0, for Win64 (x86_64)",
        "--",
        "-- Host: 127.0.0.1    Database: shop",
        "{C}!40101 SET NAMES utf8mb4 *{C}",
        "SET @MYSQLDUMP_TEMP_LOG_BIN = @@SESSION.SQL_LOG_BIN;",
        "SET @@SESSION.SQL_LOG_BIN= 0;",
        "-- GTID state at the beginning of the backup ",
        "{C} SET @@GLOBAL.GTID_PURGED='+39a708bc-edba-11f1-bcae-5a56f26d6473:1-34,",
        "4b1f0a2c-edba-11f1-bcae-5a56f26d6473:1-7';*/",
        "-- CHANGE REPLICATION SOURCE TO SOURCE_LOG_FILE='binlog.000003', SOURCE_LOG_POS=7755;",
        "INSERT INTO `t` VALUES (1,'-- Dump completed on 2020-01-01');",
        "-- Dump completed on 2026-12-01 22:07:07",
        "");

    private static readonly string _mariaDbDump = SqlText.Lines(
        "{C}M!999999\\- enable the sandbox mode */ ",
        "-- MariaDB dump 10.20-13.1.2-MariaDB, for Win64 (AMD64)",
        "-- CHANGE MASTER TO MASTER_USE_GTID=slave_pos;",
        "-- CHANGE MASTER TO MASTER_LOG_FILE='binlog.000002', MASTER_LOG_POS=5741;",
        "INSERT INTO `t` VALUES (1);",
        "-- SET GLOBAL gtid_slave_pos='0-1-29';",
        "-- Dump completed on 2026-12-01 22:08:27");

    private static DumpFacts Inspect(string text, int chunk = int.MaxValue)
    {
        var inspector = new DumpInspector();
        var bytes = Encoding.UTF8.GetBytes(text);
        for (var i = 0; i < bytes.Length; i += chunk)
        {
            inspector.Observe(bytes.AsSpan(i, Math.Min(chunk, bytes.Length - i)));
        }

        inspector.Complete();
        return inspector.Facts;
    }

    [Theory]
    [InlineData(1)]
    [InlineData(7)]
    [InlineData(int.MaxValue)]
    public void ReadsHeaderMarkerAndPositionsOfAMySqlDump(int chunk)
    {
        var facts = Inspect(_mySqlDump, chunk);

        Assert.True(facts.HeaderRecognized);
        Assert.True(facts.Completed);
        Assert.Equal("binlog.000003", facts.BinaryLogFile);
        Assert.Equal(7755, facts.BinaryLogPosition);
        Assert.Equal("39a708bc-edba-11f1-bcae-5a56f26d6473:1-34,4b1f0a2c-edba-11f1-bcae-5a56f26d6473:1-7", facts.GtidPurged);
        Assert.Empty(facts.InsufficientPrivileges);
    }

    [Theory]
    [InlineData(3)]
    [InlineData(int.MaxValue)]
    public void ReadsHeaderMarkerAndPositionsOfAMariaDbDumpWithTheSandboxLine(int chunk)
    {
        var facts = Inspect(_mariaDbDump, chunk);

        Assert.True(facts.HeaderRecognized);
        Assert.True(facts.Completed);
        Assert.Equal("binlog.000002", facts.BinaryLogFile);
        Assert.Equal(5741, facts.BinaryLogPosition);
        Assert.Equal("0-1-29", facts.GtidSlavePos);
    }

    [Fact]
    public void ATruncatedDumpIsNotComplete()
    {
        var truncated = _mySqlDump[.._mySqlDump.IndexOf("-- Dump completed on 2026", StringComparison.Ordinal)];

        Assert.False(Inspect(truncated).Completed);
        Assert.False(Inspect(_mySqlDump + "INSERT INTO `t` VALUES (2);\n").Completed);
    }

    [Fact]
    public void TrailingBlankLinesAfterTheMarkerAreFine()
    {
        Assert.True(Inspect(_mariaDbDump + "\n\r\n").Completed);
    }

    [Fact]
    public void OutputThatIsNotADumpHasNoHeader()
    {
        Assert.False(Inspect("hello\nworld\n-- Dump completed on 2026-12-01\n").HeaderRecognized);
    }

    [Fact]
    public void CollectsInsufficientPrivilegeComments()
    {
        var facts = Inspect(SqlText.Lines("-- MySQL dump 10.13", "-- insufficient privileges to SHOW CREATE PROCEDURE `p`", "-- Dump completed on x"));

        Assert.Equal(["insufficient privileges to SHOW CREATE PROCEDURE `p`"], facts.InsufficientPrivileges);
    }

    [Fact]
    public async Task InspectsTheHeadAndTailOfALargeFile()
    {
        using var temp = new TempDirectory();
        var path = Path.Combine(temp.Path, "dump.sql");
        var body = string.Concat(Enumerable.Repeat("INSERT INTO `t` VALUES (1,'xxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxx');\n", 5000));
        await File.WriteAllTextAsync(path, "-- MySQL dump 10.13\n" + body + "-- Dump completed on 2026-12-01\n", TestContext.Current.CancellationToken);

        var (header, completed) = await DumpInspector.InspectFileAsync(path, TestContext.Current.CancellationToken);
        Assert.True(header);
        Assert.True(completed);

        await File.WriteAllTextAsync(path, "-- MySQL dump 10.13\n" + body, TestContext.Current.CancellationToken);
        Assert.False((await DumpInspector.InspectFileAsync(path, TestContext.Current.CancellationToken)).Completed);
    }
}

public sealed class DumpRestoreFilterTests
{
    private static readonly RestoreFilterOptions _all = new(StripDefiners: true, DisableEvents: true);

    [Fact]
    public void StripsDefinersInTheMySqlForms()
    {
        var filter = new DumpRestoreFilter(_all);
        var input = SqlText.Lines(
            "{C}!50003 CREATE*/ {C}!50017 DEFINER=`root`@`%`*/ {C}!50003 TRIGGER `tr` BEFORE INSERT ON `t` FOR EACH ROW SET NEW.a = 1 */;;",
            "CREATE DEFINER=`app``x`@`10.0.%` PROCEDURE `p`()",
            "{C}!50013 DEFINER='root'@'localhost' SQL SECURITY DEFINER */");

        var output = filter.Transform(input);

        Assert.DoesNotContain("DEFINER=", output, StringComparison.Ordinal);
        Assert.Contains("SQL SECURITY DEFINER", output, StringComparison.Ordinal);
        Assert.Contains("CREATE  PROCEDURE `p`()", output, StringComparison.Ordinal);
        Assert.Equal(3, filter.DefinersRemoved);
        Assert.Equal(input.Split('\n').Length, output.Split('\n').Length);
    }

    [Fact]
    public void StripsDefinersInTheMariaDbFormsIncludingRoles()
    {
        var filter = new DumpRestoreFilter(_all);

        var output = filter.Transform(SqlText.Lines(
            "CREATE ALGORITHM=UNDEFINED DEFINER=`root`@`%` SQL SECURITY DEFINER VIEW `v` AS select 1 AS `1`;",
            "CREATE DEFINER=`app_role` TRIGGER tr BEFORE INSERT ON `t` FOR EACH ROW SET NEW.a = 1"));

        Assert.DoesNotContain("DEFINER=", output, StringComparison.Ordinal);
        Assert.Contains("SQL SECURITY DEFINER VIEW `v`", output, StringComparison.Ordinal);
    }

    [Fact]
    public void LeavesDataAloneEvenWhenItLooksLikeADefiner()
    {
        var filter = new DumpRestoreFilter(_all);
        var input = SqlText.Lines("INSERT INTO `t` VALUES (1,'DEFINER=`x`@`y` ON SCHEDULE EVERY 1 DAY ON COMPLETION NOT PRESERVE ENABLE DO');");

        Assert.Equal(input, filter.Transform(input));
        Assert.Equal(0, filter.DefinersRemoved);
    }

    [Fact]
    public void KeepsDefinersWhenAsked()
    {
        var filter = new DumpRestoreFilter(new RestoreFilterOptions(StripDefiners: false, DisableEvents: false));
        var input = SqlText.Lines("CREATE DEFINER=`root`@`%` PROCEDURE `p`()");

        Assert.Equal(input, filter.Transform(input));
    }

    [Fact]
    public void DropsReplicationStatementsButKeepsLineNumbers()
    {
        var filter = new DumpRestoreFilter(_all);
        var input = SqlText.Lines(
            "SET @MYSQLDUMP_TEMP_LOG_BIN = @@SESSION.SQL_LOG_BIN;",
            "SET @@SESSION.SQL_LOG_BIN= 0;",
            "SET @@GLOBAL.GTID_PURGED={C}!80000 '+'*/ 'aaaa:1-5,",
            "bbbb:1-9';",
            "CREATE TABLE `t` (`a` int);",
            "SET @@SESSION.SQL_LOG_BIN = @MYSQLDUMP_TEMP_LOG_BIN;");

        var output = filter.Transform(input);

        Assert.Equal("\n\n\n\nCREATE TABLE `t` (`a` int);\n\n", output);
        Assert.Equal(4, filter.StatementsDropped);
    }

    [Fact]
    public void DisablesRestoredEventsInBothForms()
    {
        var filter = new DumpRestoreFilter(_all);

        var output = filter.Transform(SqlText.Lines(
            "{C}!50106 CREATE*/ {C}!50117 DEFINER=`root`@`%`*/ {C}!50106 EVENT `ev` ON SCHEDULE EVERY 1 DAY STARTS '2026-12-01 19:07:06' ON COMPLETION NOT PRESERVE ENABLE COMMENT 'c' DO DELETE FROM m */ ;;",
            "CREATE DEFINER=`root`@`%` EVENT `ev2` ON SCHEDULE EVERY 1 DAY ON COMPLETION PRESERVE DISABLE ON SLAVE DO DELETE FROM m"));

        Assert.Contains("ON COMPLETION NOT PRESERVE DISABLE COMMENT 'c' DO", output, StringComparison.Ordinal);
        Assert.Contains("ON COMPLETION PRESERVE DISABLE DO", output, StringComparison.Ordinal);
        Assert.Equal(2, filter.EventsDisabled);
    }

    [Fact]
    public void ReferencesToTheOriginalSchemaPointAtTheRestoredSchema()
    {
        var filter = new DumpRestoreFilter(_all with { OriginalSchema = "lg_shop" });

        var output = filter.Transform(SqlText.Lines(
            "CREATE DEFINER=`root`@`%` TRIGGER `lg_shop`.trim_name BEFORE INSERT ON `lg_shop`.customers FOR EACH ROW SET NEW.name = (SELECT name FROM lg_shop.customers LIMIT 1)",
            "CREATE PROCEDURE `p`() SELECT * FROM my_lg_shop.t, x.lg_shop.y",
            "INSERT INTO `t` VALUES ('`lg_shop`.customers');"));

        Assert.Contains("TRIGGER trim_name BEFORE INSERT ON customers FOR EACH ROW SET NEW.name = (SELECT name FROM customers LIMIT 1)", output, StringComparison.Ordinal);
        Assert.Contains("FROM my_lg_shop.t, x.lg_shop.y", output, StringComparison.Ordinal);
        Assert.Contains("VALUES ('`lg_shop`.customers')", output, StringComparison.Ordinal);
        Assert.Equal(1, filter.SchemaReferencesRewritten);
    }

    [Fact]
    public void QuotedReferencesWorkForSchemaNamesThatNeedQuoting()
    {
        var filter = new DumpRestoreFilter(_all with { OriginalSchema = "my-shop\u00e7" });

        var output = filter.Transform(SqlText.Lines("CREATE TRIGGER `my-shop\u00e7`.`tr` BEFORE INSERT ON `my-shop\u00e7`.`t` FOR EACH ROW SET NEW.a = 1"));

        Assert.Contains("CREATE TRIGGER `tr` BEFORE INSERT ON `t`", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheOriginalSchemaNameIsReadFromTheDumpHeader()
    {
        using var temp = new TempDirectory();
        var path = Path.Combine(temp.Path, "d.sql");
        await File.WriteAllTextAsync(path, SqlText.Lines("{C}M!999999\\- enable the sandbox mode */ ", "-- MariaDB dump 10.20", "--", "-- Host: 127.0.0.1    Database: lg_\u00e7"), TestContext.Current.CancellationToken);

        Assert.Equal("lg_\u00e7", await DumpInspector.ReadSchemaNameAsync(path, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task StreamsLongLinesAndChunkBoundariesUnchanged()
    {
        var longInsert = "INSERT INTO `t` VALUES ('" + new string('a', DumpRestoreFilter.MaxRewrittenLine + 10) + "');\n";
        var longDdl = "CREATE TABLE `x` (`c` text COMMENT '" + new string('b', DumpRestoreFilter.MaxRewrittenLine + 10) + "') DEFINER=`a`@`b`;\n";
        var text = "-- MySQL dump\n" + longInsert + longDdl + "CREATE DEFINER=`a`@`b` PROCEDURE `p`()\n";
        var filter = new DumpRestoreFilter(_all);
        var destination = new MemoryStream();
        var progress = new List<long>();

        await filter.CopyAsync(new MemoryStream(Encoding.UTF8.GetBytes(text)), destination, new SyncProgress(progress.Add), TestContext.Current.CancellationToken);

        var output = Encoding.UTF8.GetString(destination.ToArray());
        Assert.Contains(longInsert, output, StringComparison.Ordinal);
        Assert.Contains(longDdl, output, StringComparison.Ordinal);
        Assert.EndsWith("CREATE  PROCEDURE `p`()\n", output, StringComparison.Ordinal);
        Assert.Equal(Encoding.UTF8.GetByteCount(text), progress[^1]);
    }

    private sealed class SyncProgress(Action<long> report) : IProgress<long>
    {
        public void Report(long value) => report(value);
    }
}

public sealed class DumpCommandTests
{
    private static ClientToolIdentity Tool(ServerProduct product, string version)
        => new("/bin/tool", product, ServerVersion.Parse(version), ToolSource.SearchPath, version);

    [Fact]
    public void MySqlDumpOfASchemaIsConsistentAndCompleteWithoutGtidStatements()
    {
        var arguments = DumpCommand.Arguments(
            new DumpPlan { Flavor = EngineFlavor.MySql, Tool = Tool(ServerProduct.MySql, "8.4.13"), Schema = "shop" },
            "--defaults-file=/tmp/x.cnf");

        Assert.Equal("--defaults-file=/tmp/x.cnf", arguments[0]);
        Assert.Contains("--single-transaction", arguments);
        Assert.Contains("--routines", arguments);
        Assert.Contains("--triggers", arguments);
        Assert.Contains("--events", arguments);
        Assert.Contains("--hex-blob", arguments);
        Assert.Contains("--default-character-set=utf8mb4", arguments);
        Assert.Contains("--set-gtid-purged=OFF", arguments);
        Assert.DoesNotContain("--no-tablespaces", arguments);
        Assert.DoesNotContain(arguments, a => a.StartsWith("--source-data", StringComparison.Ordinal));
        Assert.Equal(["--", "shop"], arguments.TakeLast(2));
    }

    [Theory]
    [InlineData("8.0.25", "--master-data=2", "--set-gtid-purged=OFF")]
    [InlineData("8.0.26", "--source-data=2", "--set-gtid-purged=OFF")]
    [InlineData("8.0.32", "--source-data=2", "--set-gtid-purged=COMMENTED")]
    public void MySqlSnapshotPositionUsesTheToolsOwnOptionNames(string toolVersion, string positionOption, string gtidOption)
    {
        var arguments = DumpCommand.Arguments(
            new DumpPlan
            {
                Flavor = EngineFlavor.MySql,
                Tool = Tool(ServerProduct.MySql, toolVersion),
                Schema = "s",
                CaptureSnapshotPosition = true,
                GtidCommented = true,
            },
            "--defaults-file=x");

        Assert.Contains(positionOption, arguments);
        Assert.Contains(gtidOption, arguments);
    }

    [Fact]
    public void MariaDbDumpNeverGetsMySqlOnlyOptions()
    {
        var arguments = DumpCommand.Arguments(
            new DumpPlan
            {
                Flavor = EngineFlavor.MariaDb,
                Tool = Tool(ServerProduct.MariaDb, "13.1.2"),
                Schema = "-odd",
                CaptureSnapshotPosition = true,
                ColumnStatisticsOff = true,
                NoTablespaces = true,
                Consistency = ConsistencyMode.LockTables,
            },
            "--defaults-file=x");

        Assert.DoesNotContain(arguments, a => a.StartsWith("--set-gtid-purged", StringComparison.Ordinal) || a.StartsWith("--column-statistics", StringComparison.Ordinal));
        Assert.Contains("--master-data=2", arguments);
        Assert.Contains("--gtid", arguments);
        Assert.Contains("--no-tablespaces", arguments);
        Assert.Contains("--lock-tables", arguments);
        Assert.DoesNotContain("--single-transaction", arguments);
        Assert.Equal(["--", "-odd"], arguments.TakeLast(2));
    }

    [Fact]
    public void ColumnStatisticsAreTurnedOffForMySqlWhenTheServerLacksThem()
    {
        var arguments = DumpCommand.Arguments(
            new DumpPlan { Flavor = EngineFlavor.MySql, Tool = Tool(ServerProduct.MySql, "8.0.46"), Schema = "s", ColumnStatisticsOff = true },
            "--defaults-file=x");

        Assert.Contains("--column-statistics=0", arguments);
    }

    [Fact]
    public void RestoreLoadsInBinaryModeAndOnlyForcesWhenAsked()
    {
        Assert.Equal(["--defaults-file=x", "--binary-mode", "--batch", "--skip-auto-rehash"], DumpCommand.RestoreArguments("--defaults-file=x"));
        Assert.Contains("--force", DumpCommand.RestoreArguments("--defaults-file=x", force: true));
    }
}

public sealed class ToolErrorsTests
{
    [Theory]
    [InlineData("mysqldump: Got error: 1045: Access denied for user 'x'@'10.0.0.1' (using password: YES) when trying to connect", MySqlErrorNames.AuthenticationFailed)]
    [InlineData("mysqldump: Got error: 2003: Can't connect to MySQL server on 'db:3306' (10061) when trying to connect", MySqlErrorNames.ServerUnreachable)]
    [InlineData("mariadb-dump: Got error: 2026: \"TLS/SSL error: SSL is required, but the server does not support it\" when trying to connect", MySqlErrorNames.TlsFailed)]
    [InlineData("mysqldump: Got error: 1049: Unknown database 'x' when selecting the database", MySqlErrorNames.SchemaNotFound)]
    [InlineData("mysqldump: Couldn't execute 'FLUSH TABLES': Access denied; you need (at least one of) the RELOAD or FLUSH_TABLES privilege(s) for this operation (1227)", MySqlErrorNames.LockNotPermitted)]
    [InlineData("mysqldump: Couldn't execute 'show events': Access denied for user 'b'@'%' to database 'shop' (1044)", MySqlErrorNames.PrivilegeMissing)]
    [InlineData("mysqldump: Error 2013: Lost connection to MySQL server during query when dumping table `t` at row: 12", MySqlErrorNames.ConnectionLost)]
    [InlineData("ERROR 1153 (08S01) at line 40: Got a packet bigger than 'max_allowed_packet' bytes", MySqlErrorNames.PacketTooLarge)]
    [InlineData("ERROR 1064 (42000) at line 2002: You have an error in your SQL syntax", MySqlErrorNames.ToolFailed)]
    public void ClassifiesTypicalToolErrors(string line, string expected)
    {
        Assert.Equal(expected, ToolErrors.Classify([line]));
    }

    [Fact]
    public void DescriptionsLeaveOutConsoleNoise()
    {
        var result = new ToolRunResult(2, ["mysql: Unknown OS character set 'cp857'.", "mysql: Switching to the default character set 'utf8mb4'.", "ERROR 1064 (42000) at line 3: bad"], TimedOut: false);

        var text = ToolErrors.Describe("/usr/bin/mysql", result);

        Assert.Equal("mysql exited with code 2: ERROR 1064 (42000) at line 3: bad", text);
        Assert.Equal([1064], ToolErrors.ErrorNumbers(result.ErrorLines));
        Assert.Single(ToolErrors.Warnings(result.ErrorLines));
    }
}
