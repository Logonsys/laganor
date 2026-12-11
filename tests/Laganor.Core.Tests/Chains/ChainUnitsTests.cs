using Laganor.Core.Catalog;
using Laganor.Core.Chains;
using Laganor.Core.Engines;
using Xunit;

namespace Laganor.Core.Tests.Chains;

public sealed class ChainUnitsTests
{
    private static readonly DateTimeOffset _day = new(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);

    private static CatalogEntry Entry(string unitKind, string unit, BackupKind kind, int hour, params string[] databases)
    {
        var started = _day.AddHours(hour);
        var id = ArtifactKeys.NewArtifactId(started);
        var artifact = new CatalogArtifact
        {
            ArtifactId = id,
            SourceId = "pg",
            EngineId = "cluster-chain",
            Unit = unit,
            UnitKind = unitKind,
            BackupKind = ArtifactNames.KindName(kind),
            StartedUtc = started,
            FinishedUtc = started.AddMinutes(5),
            PlaintextSize = 100,
            EngineMetadata = System.Text.Json.JsonSerializer.Serialize(new Dictionary<string, string> { ["databases"] = string.Join(',', databases) }),
        };
        return new CatalogEntry(artifact, new CatalogCopy { ArtifactId = id, TargetId = "nas", State = CopyState.Committed, CiphertextSize = 120 });
    }

    [Fact]
    public void EachDatabaseInAClusterBackupGetsThatBackupAndTheWalAfterItNextToItsOwnDumps()
    {
        var shopDump = Entry(ArtifactNames.DatabaseUnit, "shop", BackupKind.Full, 0);
        var clusterA = Entry(ArtifactNames.InstanceUnit, ArtifactNames.InstanceUnitName, BackupKind.Full, 1, "shop", "crm");
        var wal = Entry(ArtifactNames.InstanceUnit, ArtifactNames.InstanceUnitName, BackupKind.Log, 2);
        var clusterB = Entry(ArtifactNames.InstanceUnit, ArtifactNames.InstanceUnitName, BackupKind.Full, 3, "shop");
        var globals = Entry(ArtifactNames.GlobalsUnit, ArtifactNames.GlobalsUnitName, BackupKind.Full, 4);

        var units = ChainUnits.ForDatabases([globals, clusterB, wal, clusterA, shopDump], new ClusterChain());

        Assert.Equal(["crm", "shop"], units.Keys.Order(StringComparer.Ordinal));
        Assert.Equal([shopDump.Artifact.ArtifactId, clusterA.Artifact.ArtifactId, wal.Artifact.ArtifactId, clusterB.Artifact.ArtifactId], units["shop"].Select(e => e.Artifact.ArtifactId));
        Assert.Equal([clusterA.Artifact.ArtifactId, wal.Artifact.ArtifactId], units["crm"].Select(e => e.Artifact.ArtifactId));
    }

    [Fact]
    public void WithoutChainRulesOnlyTheDatabaseDumpsAreUnits()
    {
        var shopDump = Entry(ArtifactNames.DatabaseUnit, "shop", BackupKind.Full, 0);
        var cluster = Entry(ArtifactNames.InstanceUnit, ArtifactNames.InstanceUnitName, BackupKind.Full, 1, "shop", "crm");

        var units = ChainUnits.ForDatabases([cluster, shopDump], null);

        Assert.Equal(["shop"], units.Keys);
        Assert.Single(units["shop"]);
    }

    private sealed class ClusterChain : IEngineChain
    {
        public bool IsDifferentialBase(ChainArtifact full, ChainArtifact differential) => false;

        public LogFit FitLog(ChainArtifact previous, ChainArtifact log) => LogFit.Continues;

        public Task<ChainCheckResult> CheckAsync(ChainCheckRequest request, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task RestoreChainAsync(ChainRestoreRequest request, IProgress<int>? percent = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public IReadOnlyCollection<string>? DatabasesIn(ChainArtifact artifact)
            => artifact.Metadata.TryGetValue("databases", out var list) && list.Length > 0 ? list.Split(',') : null;
    }
}
