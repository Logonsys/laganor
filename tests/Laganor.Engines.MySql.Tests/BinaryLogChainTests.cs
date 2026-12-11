using Laganor.Core.Chains;
using Laganor.Core.Engines;
using Xunit;

namespace Laganor.Engines.MySql.Tests;

public sealed class BinaryLogChainTests
{
    private static readonly EngineFlavor _flavor = EngineFlavor.MySql;
    private static readonly DateTimeOffset _t0 = new(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);

    private static ChainArtifact Full(string id, int hour, string? file, long position, string source = BinaryLogPositionSources.Snapshot)
    {
        var metadata = new Dictionary<string, string>(StringComparer.Ordinal);
        if (file is not null)
        {
            metadata["mysql.binlogFile"] = file;
            metadata["mysql.binlogPosition"] = position.ToString(System.Globalization.CultureInfo.InvariantCulture);
            metadata["mysql.binlogPositionSource"] = source;
        }

        return new ChainArtifact(id, BackupKind.Full, false, _t0.AddHours(hour), _t0.AddHours(hour), metadata);
    }

    private static ChainArtifact Log(string id, int hour, string startFile, long start, string endFile, long end)
        => new(
            id,
            BackupKind.Log,
            false,
            _t0.AddHours(hour),
            _t0.AddHours(hour),
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["mysql.binlogStartFile"] = startFile,
                ["mysql.binlogStartPosition"] = start.ToString(System.Globalization.CultureInfo.InvariantCulture),
                ["mysql.binlogEndFile"] = endFile,
                ["mysql.binlogEndPosition"] = end.ToString(System.Globalization.CultureInfo.InvariantCulture),
            });

    [Fact]
    public void ALogContinuesWhereThePreviousLinkEndedAndAGapOrAnOlderLogDoesNot()
    {
        var full = Full("f", 0, "binlog.000002", 500);
        var first = Log("l1", 1, "binlog.000002", 500, "binlog.000004", 4);

        Assert.Equal(LogFit.Continues, MySqlChain.Fit(full, first, _flavor));
        Assert.Equal(LogFit.Continues, MySqlChain.Fit(first, Log("l2", 2, "binlog.000004", 4, "binlog.000005", 4), _flavor));
        Assert.Equal(LogFit.Gap, MySqlChain.Fit(first, Log("l3", 3, "binlog.000006", 4, "binlog.000007", 4), _flavor));
        Assert.Equal(LogFit.Before, MySqlChain.Fit(first, Log("l0", 0, "binlog.000001", 4, "binlog.000002", 300), _flavor));
    }

    [Fact]
    public void AFullTakenInsideALogsRangeIsCoveredByThatLog()
    {
        var full = Full("f", 2, "binlog.000003", 900);
        var log = Log("l", 3, "binlog.000002", 100, "binlog.000005", 4);

        Assert.Equal(LogFit.Continues, MySqlChain.Fit(full, log, _flavor));
        Assert.Equal(LogFit.Before, MySqlChain.Fit(full, Log("old", 1, "binlog.000001", 4, "binlog.000003", 4), _flavor));
    }

    [Fact]
    public void AFullWithoutAnExactSnapshotPositionCannotStartAChain()
    {
        Assert.Equal(LogFit.Gap, MySqlChain.Fit(Full("f", 0, "binlog.000002", 500, BinaryLogPositionSources.BeforeSnapshot), Log("l", 1, "binlog.000002", 500, "binlog.000003", 4), _flavor));

        var result = MySqlChain.Choose([new ChainCandidate(Full("f", 0, "binlog.000002", 500, BinaryLogPositionSources.BeforeSnapshot), true)], _flavor);
        Assert.False(result.Intact);
        Assert.Equal("mysql.binlog-position-not-exact", result.BreakCode);
    }

    [Fact]
    public void TheNextLogContinuesFromTheNewestStoredLogOrRestartsFromANewerExactFull()
    {
        var full = Full("f", 0, "binlog.000002", 500);
        var log = Log("l1", 1, "binlog.000002", 500, "binlog.000004", 4);
        var laterFull = Full("f2", 2, "binlog.000004", 800);

        Assert.Equal("l1", MySqlChain.Choose([new(laterFull, true), new(log, true), new(full, true)], _flavor).ParentArtifactId);
        Assert.Equal("f2", MySqlChain.Choose([new(laterFull, true), new(log, false), new(full, true)], _flavor).ParentArtifactId);
        Assert.Equal(ChainCodes.BaseFailed, MySqlChain.Choose([new(log, false), new(full, true)], _flavor).BreakCode);
        Assert.Equal("f", MySqlChain.Choose([new(full, true)], _flavor).ParentArtifactId);
        Assert.Equal(ChainCodes.NoBase, MySqlChain.Choose([], _flavor).BreakCode);
    }
}

public sealed class LogBackupPreflightTests
{
    private static ServerFacts Facts(params string[] grants) => new()
    {
        Product = ServerProduct.MySql,
        Version = new ServerVersion(8, 4, 3),
        VersionText = "8.4.3",
        Grants = GrantSet.Parse(grants),
        GrantsKnown = true,
    };

    [Fact]
    public void TheMissingPrivilegesAreNamedAndAllPrivilegesCoverThem()
    {
        Assert.Equal(
            ["REPLICATION SLAVE", "REPLICATION CLIENT", "RELOAD"],
            MySqlPreflight.MissingLogPrivileges(EngineFlavor.MySql, Facts("GRANT SELECT ON *.* TO `b`@`%`")));
        Assert.Empty(MySqlPreflight.MissingLogPrivileges(EngineFlavor.MySql, Facts("GRANT ALL PRIVILEGES ON *.* TO `root`@`%`")));
        Assert.Empty(MySqlPreflight.MissingLogPrivileges(EngineFlavor.MySql, Facts("GRANT RELOAD, REPLICATION SLAVE, REPLICATION CLIENT ON *.* TO `b`@`%`")));
        Assert.Equal(["BINLOG MONITOR"], MySqlPreflight.MissingLogPrivileges(EngineFlavor.MariaDb, Facts("GRANT RELOAD, REPLICATION SLAVE ON *.* TO `b`@`%`")));
        Assert.Empty(MySqlPreflight.MissingLogPrivileges(EngineFlavor.MySql, new ServerFacts { Product = ServerProduct.MySql, Version = new ServerVersion(8, 4, 3), VersionText = "8.4.3" }));
    }

    [Fact]
    public void TheLongestGapIsMeasuredOverTheWeekAcrossEveryLogJob()
    {
        var everyHour = new Laganor.Core.Jobs.JobSchedule { Repeat = Laganor.Core.Jobs.ScheduleRepeat.EveryHours, Interval = 1, At = new TimeOnly(0, 0) };
        var weekdays = new Laganor.Core.Jobs.JobSchedule
        {
            Repeat = Laganor.Core.Jobs.ScheduleRepeat.OnDays,
            Days = [DayOfWeek.Monday, DayOfWeek.Tuesday, DayOfWeek.Wednesday, DayOfWeek.Thursday, DayOfWeek.Friday],
            At = new TimeOnly(22, 0),
        };

        Assert.Equal(1, MySqlPreflight.LongestLogGapHours([everyHour]));
        Assert.Equal(72, MySqlPreflight.LongestLogGapHours([weekdays]));
        Assert.Equal(1, MySqlPreflight.LongestLogGapHours([weekdays, everyHour]));
        Assert.Null(MySqlPreflight.LongestLogGapHours([]));
    }
}
