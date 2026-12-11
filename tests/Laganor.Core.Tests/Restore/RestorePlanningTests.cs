using Laganor.Core.Catalog;
using Laganor.Core.Chains;
using Laganor.Core.Engines;
using Laganor.Core.Restore;
using Laganor.Core.Storage;
using Laganor.Core.Tests.Fakes;
using Xunit;

namespace Laganor.Core.Tests.Restore;

public sealed class RestorePlanningTests
{
    private static readonly DateTimeOffset _day = new(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);
    private readonly FakeChain _chain = new();
    private readonly List<ChainEntry> _unit = [];

    private ChainEntry Add(BackupKind kind, int hour, long first, long last, string? set = null, string? baseSet = null, IReadOnlyList<string>? targets = null, CopyState state = CopyState.Committed, long size = 100)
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
            PlaintextSize = size,
            EngineMetadata = System.Text.Json.JsonSerializer.Serialize(chain.Metadata),
        };
        var entry = new ChainEntry(artifact, [.. (targets ?? ["azure", "nas"]).Select(t => new CatalogCopy { ArtifactId = id, TargetId = t, State = state, CiphertextSize = size + 10 })]);
        _unit.Add(entry);
        return entry;
    }

    private RestorePlanning Plan(RestorePointChoice? point = null, string? readFrom = null, IReadOnlyList<FailedBackupAttempt>? failures = null)
        => RestorePlanner.Plan(new RestorePlanningInput
        {
            Unit = _unit,
            Chain = _chain,
            PointInTimeSupported = true,
            Point = point ?? RestorePointChoice.Latest,
            ReadFrom = readFrom,
            Failures = failures ?? [],
            ReadCosts = new Dictionary<string, StorageReadCost>(StringComparer.Ordinal) { ["azure"] = StorageReadCost.Metered, ["nas"] = StorageReadCost.Local },
        });

    [Fact]
    public void TheCheapestCompleteTargetIsReadAndEveryHolderIsOffered()
    {
        Add(BackupKind.Full, 0, 100, 110, set: "f1");
        Add(BackupKind.Log, 1, 100, 130);

        var planning = Plan();

        Assert.Equal("nas", planning.CheapestTarget);
        Assert.All(planning.Plan!.Steps, s => Assert.Equal("nas", s.TargetId));
        Assert.Equal([("azure", true), ("nas", true)], planning.ReadOptions.Select(o => (o.TargetId, o.Complete)));
        Assert.Equal(220, planning.DownloadBytes);
        Assert.Equal(2, planning.Files);
        Assert.Equal([new RestoreDownload("nas", 220, 2)], planning.Downloads);
    }

    [Fact]
    public void ATargetThatLacksAStepIsIncompleteAndCannotBeChosen()
    {
        Add(BackupKind.Full, 0, 100, 110, set: "f1");
        Add(BackupKind.Log, 1, 100, 130, targets: ["azure"]);

        var automatic = Plan();
        var forced = Plan(readFrom: "nas");

        Assert.Equal("azure", automatic.CheapestTarget);
        Assert.False(automatic.ReadOptions.Single(o => o.TargetId == "nas").Complete);
        Assert.Equal(RestoreCodes.TargetIncomplete, forced.Problem);
        Assert.Null(forced.Plan);
    }

    [Fact]
    public void APointInTimeIsValidatedAgainstTheRestorableRange()
    {
        Add(BackupKind.Full, 2, 100, 110, set: "f1");
        Add(BackupKind.Log, 4, 100, 130);

        Assert.Equal(RestoreCodes.PointBeforeEarliest, Plan(new RestorePointChoice(RestorePointKind.Time, _day.AddHours(1))).Problem);
        Assert.Equal(RestoreCodes.PointAfterLatest, Plan(new RestorePointChoice(RestorePointKind.Time, _day.AddHours(6))).Problem);
        var inside = Plan(new RestorePointChoice(RestorePointKind.Time, _day.AddHours(3)));
        Assert.True(inside.Plan!.StopsAtPoint);
        Assert.Equal(_day.AddHours(3), inside.Plan.PointUtc);
    }

    [Fact]
    public void WithoutLogBackupsAPointInTimeIsRefusedWithTheReason()
    {
        Add(BackupKind.Full, 0, 100, 110, set: "f1");

        var planning = Plan(new RestorePointChoice(RestorePointKind.Time, _day.AddMinutes(30)));

        Assert.False(planning.PointInTimeAllowed);
        Assert.Equal(RestoreCodes.NoLogBackups, planning.PointInTimeReason);
        Assert.Equal(RestoreCodes.NoLogBackups, planning.Problem);
    }

    [Fact]
    public void ASpecificBackupIsRestoredToTheMomentItWasTaken()
    {
        var older = Add(BackupKind.Full, 0, 100, 110, set: "f1");
        Add(BackupKind.Full, 5, 200, 210, set: "f2");

        var planning = Plan(new RestorePointChoice(RestorePointKind.Backup, ArtifactId: older.Artifact.ArtifactId));

        Assert.Equal([older.Artifact.ArtifactId], planning.Plan!.Steps.Select(s => s.Artifact.ArtifactId));
        Assert.Equal(older.Artifact.FinishedUtc, planning.Plan.PointUtc);
        Assert.Equal(RestoreCodes.BackupNotRestorable, Plan(new RestorePointChoice(RestorePointKind.Backup, ArtifactId: "missing")).Problem);
    }

    [Fact]
    public void AFailedNewerFullIsExplainedWithWhatTheOlderChainCosts()
    {
        Add(BackupKind.Full, 0, 100, 110, set: "f1");
        Add(BackupKind.Differential, 6, 150, 160, baseSet: "f1", size: 50);
        Add(BackupKind.Log, 7, 100, 170, size: 10);

        var planning = Plan(failures: [new FailedBackupAttempt(BackupKind.Full, _day.AddHours(5), _day.AddHours(5).AddMinutes(5), null)]);

        var fallback = planning.Fallback!;
        Assert.Equal(RestoreCodes.BaseFailed, fallback.Reason);
        Assert.Equal(_day.AddHours(5).AddMinutes(5), fallback.NaturalBaseUtc);
        Assert.Equal(1, fallback.ExtraDifferentials);
        Assert.Equal(0, fallback.ExtraLogs);
        Assert.Equal(60, fallback.ExtraBytes);
    }

    [Fact]
    public void AFullThatIsNotStoredAnyMoreIsNamedAndATargetWithoutTheNewestFullIsNotComplete()
    {
        Add(BackupKind.Full, 0, 100, 110, set: "f1");
        Add(BackupKind.Full, 5, 200, 210, set: "f2", state: CopyState.Missing);

        Assert.Equal(RestoreCodes.BaseMissing, Plan().Fallback!.Reason);

        _unit.RemoveAt(1);
        Add(BackupKind.Full, 5, 200, 210, set: "f2", targets: ["azure"]);
        Assert.Equal(RestoreCodes.TargetIncomplete, Plan(readFrom: "nas").Problem);
        Assert.Null(Plan(readFrom: "azure").Fallback);
    }

    [Fact]
    public void NoStoredBackupMeansNothingToRestore()
    {
        Add(BackupKind.Full, 0, 100, 110, set: "f1", state: CopyState.Failed);

        Assert.Equal(RestoreCodes.NoBackups, Plan().Problem);
    }
}
