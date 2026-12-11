using Laganor.Core.Backup;
using Laganor.Core.Chains;
using Laganor.Core.Engines;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Laganor.Engines.SqlServer.Tests;

public sealed class SqlServerChainTests
{
    private const string FullGuid = "6f1d7a52-2a0b-4c8e-9a51-0d5c3b1e2f01";
    private const string OtherGuid = "0b4f2c11-8e3d-4a6f-b2c7-91d0e5a4f302";

    private static readonly DateTimeOffset _start = new(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);

    private static readonly SqlServerChain _chain = new(new SqlConnectionFactory(), NullLogger<SqlServerChain>.Instance);

    private static ChainArtifact Full(string id, int hour, string lastLsn, string guid = FullGuid, bool copyOnly = false)
        => new(id, BackupKind.Full, copyOnly, _start.AddHours(hour), _start.AddHours(hour),
            SqlServerChain.Metadata(null, lastLsn, lastLsn, null, null, null, guid, "FULL", copyOnly, "1"));

    private static ChainArtifact Differential(string id, int hour, string baseGuid = FullGuid)
        => new(id, BackupKind.Differential, false, _start.AddHours(hour), _start.AddHours(hour),
            SqlServerChain.Metadata(null, "500", "500", null, null, baseGuid, null, "FULL", false, "5"));

    private static ChainArtifact Log(string id, int hour, string first, string last)
        => new(id, BackupKind.Log, false, _start.AddHours(hour), _start.AddHours(hour),
            SqlServerChain.Metadata(first, last, null, null, null, null, null, "FULL", false, "2"));

    private static ChainCandidate[] Newest(params ChainCandidate[] candidates)
        => [.. candidates.OrderByDescending(c => c.Artifact.StartedUtc)];

    private static ChainState Live(decimal? nextLog, string? baseGuid = FullGuid, string recovery = "FULL")
        => new(recovery, LogStateKnown: true, nextLog, DifferentialBaseKnown: true, baseGuid);

    [Fact]
    public void ADifferentialBelongsToTheFullWhoseBackupSetItNames()
    {
        Assert.True(_chain.IsDifferentialBase(Full("f", 0, "100"), Differential("d", 1)));
        Assert.False(_chain.IsDifferentialBase(Full("f", 0, "100", OtherGuid), Differential("d", 1)));
        Assert.False(_chain.IsDifferentialBase(Differential("x", 0), Differential("d", 1)));
    }

    [Fact]
    public void LogsFitByTheirLogSequenceNumbers()
    {
        var full = Full("f", 0, "150");

        Assert.Equal(LogFit.Continues, _chain.FitLog(full, Log("l1", 1, "100", "200")));
        Assert.Equal(LogFit.Gap, _chain.FitLog(full, Log("l1", 1, "160", "200")));
        Assert.Equal(LogFit.Before, _chain.FitLog(full, Log("l0", 1, "50", "150")));
        Assert.Equal(LogFit.Continues, _chain.FitLog(Log("l1", 1, "100", "200"), Log("l2", 2, "200", "300")));
        Assert.Equal(LogFit.Gap, _chain.FitLog(Log("l1", 1, "100", "200"), Log("l3", 3, "300", "400")));
        Assert.Equal(LogFit.Before, _chain.FitLog(Log("l2", 2, "200", "300"), Log("l1", 1, "100", "200")));
        Assert.Equal(LogFit.Gap, _chain.FitLog(full, new ChainArtifact("bare", BackupKind.Log, false, _start, _start, new Dictionary<string, string>())));
    }

    [Fact]
    public void TheDifferentialBaseIsTheFullTheServerNames()
    {
        var full = new ChainCandidate(Full("f", 0, "100"), true);
        var copyOnly = new ChainCandidate(Full("c", 1, "120", OtherGuid, copyOnly: true), true);

        Assert.Equal("f", SqlServerChain.CheckDifferential(Live(null), Newest(full, copyOnly)).ParentArtifactId);
        Assert.Equal(ChainCodes.BaseFailed, SqlServerChain.CheckDifferential(Live(null), Newest(full with { Stored = false })).BreakCode);
        Assert.Equal(ChainCodes.ForeignBackup, SqlServerChain.CheckDifferential(Live(null, OtherGuid), Newest(full)).BreakCode);
        Assert.Equal(ChainCodes.NoBase, SqlServerChain.CheckDifferential(Live(null, OtherGuid), []).BreakCode);
        Assert.Equal(ChainCodes.NoBase, SqlServerChain.CheckDifferential(Live(null, null), Newest(full)).BreakCode);
    }

    [Fact]
    public void WithoutTheServersViewTheNewestNonCopyOnlyFullIsTheBase()
    {
        var unknown = new ChainState("FULL", LogStateKnown: false, null, DifferentialBaseKnown: false, null);
        var full = new ChainCandidate(Full("f", 0, "100"), true);
        var copyOnly = new ChainCandidate(Full("c", 1, "120", OtherGuid, copyOnly: true), true);

        Assert.Equal("f", SqlServerChain.CheckDifferential(unknown, Newest(full, copyOnly)).ParentArtifactId);
        Assert.Equal(ChainCodes.NoBase, SqlServerChain.CheckDifferential(unknown, Newest(copyOnly)).BreakCode);
        Assert.Equal("f", SqlServerChain.CheckLog(unknown, Newest(full)).ParentArtifactId);
        var log = new ChainCandidate(Log("l", 2, "100", "200"), true);
        Assert.Equal("l", SqlServerChain.CheckLog(unknown, Newest(full, log)).ParentArtifactId);
        Assert.Equal(ChainCodes.BaseFailed, SqlServerChain.CheckLog(unknown, Newest(full, log with { Stored = false })).BreakCode);
    }

    [Fact]
    public void ALogContinuesThePreviousLogOrTheFullThatRestartedTheChain()
    {
        var full = new ChainCandidate(Full("f", 0, "150"), true);
        var log = new ChainCandidate(Log("l", 1, "100", "200"), true);
        var laterFull = new ChainCandidate(Full("g", 2, "250"), true);

        Assert.Equal("f", SqlServerChain.CheckLog(Live(150), Newest(full)).ParentArtifactId);
        Assert.Equal("l", SqlServerChain.CheckLog(Live(200), Newest(full, log)).ParentArtifactId);
        Assert.Equal("g", SqlServerChain.CheckLog(Live(200), Newest(full, log, laterFull)).ParentArtifactId);
        Assert.Equal(ChainCodes.BaseFailed, SqlServerChain.CheckLog(Live(200), Newest(full, log with { Stored = false })).BreakCode);
        Assert.Equal(ChainCodes.BaseFailed, SqlServerChain.CheckLog(Live(150), Newest(full with { Stored = false })).BreakCode);
    }

    [Fact]
    public void ALogChainBreaksForEveryReasonWithItsOwnCode()
    {
        var full = new ChainCandidate(Full("f", 0, "150"), true);
        var log = new ChainCandidate(Log("l", 1, "100", "200"), true);

        Assert.Equal(SqlServerChainCodes.RecoveryModelSimple, SqlServerChain.CheckLog(Live(200, recovery: "SIMPLE"), Newest(full, log)).BreakCode);
        Assert.Equal(SqlServerChainCodes.RecoveryModelChanged, SqlServerChain.CheckLog(Live(null), Newest(full, log)).BreakCode);
        Assert.Equal(SqlServerChainCodes.LogChainNotStarted, SqlServerChain.CheckLog(Live(null), Newest(full)).BreakCode);
        Assert.Equal(ChainCodes.ForeignBackup, SqlServerChain.CheckLog(Live(300), Newest(full, log)).BreakCode);
        Assert.Equal(ChainCodes.NoBase, SqlServerChain.CheckLog(Live(300), []).BreakCode);
    }

    [Fact]
    public void LogSequenceNumbersParseAsLargeDecimals()
    {
        Assert.Equal(46000000041600001m, SqlServerChain.ParseLsn("46000000041600001"));
        Assert.Null(SqlServerChain.ParseLsn("not a number"));
        Assert.Null(SqlServerChain.ParseLsn(null));
    }
}
