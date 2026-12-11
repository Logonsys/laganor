using Laganor.Core.Catalog;
using Laganor.Core.Chains;
using Laganor.Core.Engines;
using Laganor.Core.Tests.Fakes;
using Xunit;

namespace Laganor.Core.Tests.Chains;

public sealed class ChainPlannerTests
{
    private static readonly DateTimeOffset _day = new(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);
    private readonly FakeChain _chain = new();
    private readonly List<ChainEntry> _unit = [];

    private ChainEntry Add(
        BackupKind kind,
        int hour,
        long first,
        long last,
        string? set = null,
        string? baseSet = null,
        string? parent = null,
        IReadOnlyList<string>? targets = null,
        CopyState state = CopyState.Committed)
    {
        var started = _day.AddHours(hour);
        var id = ArtifactKeys.NewArtifactId(started);
        var chain = FakeChain.Artifact(id, kind, started, first, last, set, baseSet);
        var artifact = new CatalogArtifact
        {
            ArtifactId = id,
            SourceId = "erp",
            EngineId = FakeChain.EngineId,
            Unit = "Sales",
            BackupKind = ArtifactNames.KindName(kind),
            StartedUtc = started,
            FinishedUtc = chain.FinishedUtc,
            PlaintextSize = 100,
            ParentArtifactId = parent,
            EngineMetadata = System.Text.Json.JsonSerializer.Serialize(chain.Metadata),
        };
        var entry = new ChainEntry(
            artifact,
            [.. (targets ?? ["azure"]).Select(t => new CatalogCopy { ArtifactId = id, TargetId = t, State = state, CiphertextSize = 120 })]);
        _unit.Add(entry);
        return entry;
    }

    [Fact]
    public void TheLatestPointNeedsTheFullTheNewestDifferentialAndTheLogsAfterIt()
    {
        var full = Add(BackupKind.Full, 0, 100, 110, set: "f1");
        Add(BackupKind.Log, 1, 100, 130, parent: full.Artifact.ArtifactId);
        var differential = Add(BackupKind.Differential, 2, 140, 145, baseSet: "f1", parent: full.Artifact.ArtifactId);
        var log2 = Add(BackupKind.Log, 3, 130, 150);
        var log3 = Add(BackupKind.Log, 4, 150, 160);

        var plan = ChainPlanner.Plan(_unit, _chain)!;

        Assert.Equal([full.Artifact.ArtifactId, differential.Artifact.ArtifactId, log2.Artifact.ArtifactId, log3.Artifact.ArtifactId], plan.Steps.Select(s => s.Artifact.ArtifactId));
        Assert.Equal(log3.Artifact.StartedUtc, plan.PointUtc);
        Assert.Equal((1, 1, 2), (plan.Fulls, plan.Differentials, plan.Logs));
        Assert.All(plan.Steps, s => Assert.Equal("azure", s.TargetId));
    }

    [Fact]
    public void APointInTimeStopsAtTheFirstLogThatCoversIt()
    {
        var full = Add(BackupKind.Full, 0, 100, 110, set: "f1");
        var log1 = Add(BackupKind.Log, 1, 100, 130);
        Add(BackupKind.Log, 2, 130, 140);

        var plan = ChainPlanner.Plan(_unit, _chain, _day.AddMinutes(30))!;

        Assert.Equal([full.Artifact.ArtifactId, log1.Artifact.ArtifactId], plan.Steps.Select(s => s.Artifact.ArtifactId));
        Assert.True(plan.StopsAtPoint);
        Assert.Equal(_day.AddMinutes(30), plan.PointUtc);
        Assert.Null(ChainPlanner.Plan(_unit, _chain, _day.AddHours(5)));
    }

    [Fact]
    public void AFailedFullIsSkippedAndTheOlderFullIsUsedWithMoreSteps()
    {
        var older = Add(BackupKind.Full, 0, 100, 110, set: "f1");
        var log1 = Add(BackupKind.Log, 1, 100, 130);
        Add(BackupKind.Full, 2, 140, 150, set: "f2", state: CopyState.Failed);
        var log2 = Add(BackupKind.Log, 3, 130, 160);

        var plan = ChainPlanner.Plan(_unit, _chain)!;

        Assert.Equal([older.Artifact.ArtifactId, log1.Artifact.ArtifactId, log2.Artifact.ArtifactId], plan.Steps.Select(s => s.Artifact.ArtifactId));
    }

    [Fact]
    public void StepsComeFromTheTargetThatHoldsMostOfThemOrFromThePreferredOne()
    {
        Add(BackupKind.Full, 0, 100, 110, set: "f1", targets: ["azure", "nas"]);
        Add(BackupKind.Log, 1, 100, 130, targets: ["azure"]);

        Assert.All(ChainPlanner.Plan(_unit, _chain)!.Steps, s => Assert.Equal("azure", s.TargetId));
        var preferred = ChainPlanner.Plan(_unit, _chain, preferredTarget: "nas")!;
        Assert.Equal(["nas", "azure"], preferred.Steps.Select(s => s.TargetId));
    }

    [Fact]
    public void AGapInTheLogsIsABreakAndEndsTheRestorableRange()
    {
        var full = Add(BackupKind.Full, 0, 100, 110, set: "f1");
        var log1 = Add(BackupKind.Log, 1, 100, 130);
        var orphan = Add(BackupKind.Log, 3, 140, 150);

        var status = ChainPlanner.Status("Sales", _unit, _chain, [], ["azure"]);

        Assert.False(status.Intact);
        Assert.Equal(ChainCodes.LogGap, Assert.Single(status.Breaks).Code);
        Assert.Equal(orphan.Artifact.ArtifactId, status.Breaks[0].ArtifactId);
        Assert.Equal(full.Artifact.FinishedUtc, status.EarliestRestorableUtc);
        Assert.Equal(log1.Artifact.StartedUtc, status.LatestRestorableUtc);
    }

    [Fact]
    public void ADependentOfAFullWithoutCopiesShowsTheBaseFailed()
    {
        Add(BackupKind.Full, 0, 100, 110, set: "f1");
        var failed = Add(BackupKind.Full, 1, 120, 130, set: "f2", state: CopyState.Failed);
        Add(BackupKind.Differential, 2, 140, 145, baseSet: "f2", parent: failed.Artifact.ArtifactId);

        var status = ChainPlanner.Status("Sales", _unit, _chain, [], ["azure"]);

        var broken = Assert.Single(status.Breaks);
        Assert.Equal(ChainCodes.BaseFailed, broken.Code);
        Assert.Equal(failed.Artifact.ArtifactId, broken.ArtifactId);
    }

    [Fact]
    public void ADependentWhoseBaseIsGoneShowsTheBaseMissing()
    {
        Add(BackupKind.Full, 0, 100, 110, set: "f1");
        Add(BackupKind.Differential, 2, 140, 145, baseSet: "f0", parent: ArtifactKeys.NewArtifactId(_day.AddDays(-3)));

        var status = ChainPlanner.Status("Sales", _unit, _chain, [], ["azure"]);

        Assert.Equal(ChainCodes.BaseMissing, Assert.Single(status.Breaks).Code);
    }

    [Theory]
    [InlineData(ChainCodes.ForeignBackup)]
    [InlineData(FakeChain.ResetCode)]
    public void ABreakFoundAtBackupTimeStaysUntilTheNextFull(string code)
    {
        Add(BackupKind.Full, 0, 100, 110, set: "f1");

        var broken = ChainPlanner.Status("Sales", _unit, _chain, [new RecordedBreak(code, _day.AddHours(2))], ["azure"]);
        Add(BackupKind.Full, 3, 200, 210, set: "f2");
        var repaired = ChainPlanner.Status("Sales", _unit, _chain, [new RecordedBreak(code, _day.AddHours(2))], ["azure"]);

        Assert.Equal(code, Assert.Single(broken.Breaks).Code);
        Assert.True(repaired.Intact);
    }

    [Fact]
    public void ATargetWithoutTheNewestLogsIsReportedIncomplete()
    {
        var full = Add(BackupKind.Full, 0, 100, 110, set: "f1", targets: ["azure", "nas"]);
        var log = Add(BackupKind.Log, 1, 100, 130, targets: ["azure"]);

        var status = ChainPlanner.Status("Sales", _unit, _chain, [], ["azure", "nas"]);

        Assert.True(status.Intact);
        Assert.True(status.Targets.Single(t => t.TargetId == "azure").Complete);
        var nas = status.Targets.Single(t => t.TargetId == "nas");
        Assert.False(nas.Complete);
        Assert.Equal(full.Artifact.FinishedUtc, nas.LatestRestorableUtc);
        Assert.Equal(log.Artifact.ArtifactId, nas.MissingArtifactId);
    }

    [Fact]
    public void WithoutAnyFullThereIsNoBaseAndNoPlan()
    {
        Add(BackupKind.Log, 1, 100, 130);

        var status = ChainPlanner.Status("Sales", _unit, _chain, [], ["azure"]);

        Assert.Equal(ChainCodes.NoBase, Assert.Single(status.Breaks).Code);
        Assert.Null(ChainPlanner.Plan(_unit, _chain));
    }

    [Fact]
    public void EnginesWithoutChainsRestoreOnlyFromFulls()
    {
        var full = Add(BackupKind.Full, 0, 100, 110, set: "f1");

        var plan = ChainPlanner.Plan(_unit, null)!;

        Assert.Equal(full.Artifact.ArtifactId, Assert.Single(plan.Steps).Artifact.ArtifactId);
        Assert.Equal(full.Artifact.FinishedUtc, plan.PointUtc);
    }
}
