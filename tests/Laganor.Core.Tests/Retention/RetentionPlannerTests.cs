using Laganor.Core.Catalog;
using Laganor.Core.Configuration;
using Laganor.Core.Retention;
using Laganor.Core.Storage;
using Xunit;

namespace Laganor.Core.Tests.Retention;

public sealed class RetentionPlannerTests
{
    private static readonly DateTimeOffset _now = new(2026, 6, 30, 12, 0, 0, TimeSpan.Zero);

    private static CatalogEntry Entry(string unit, double daysAgo, CopyState state = CopyState.Committed, DateTimeOffset? retainUntil = null, string target = "t", string unitKind = ArtifactNames.DatabaseUnit)
    {
        var started = _now.AddDays(-daysAgo);
        var id = ArtifactKeys.NewArtifactId(started);
        return new CatalogEntry(
            new CatalogArtifact { ArtifactId = id, SourceId = "erp", EngineId = "e", Unit = unit, UnitKind = unitKind, StartedUtc = started },
            new CatalogCopy { ArtifactId = id, TargetId = target, State = state, RetainUntilUtc = retainUntil });
    }

    private static List<double> Expired(IEnumerable<CatalogEntry> entries, int days, int keepLast)
        => [.. RetentionPlanner.SelectExpiredCopies(entries, new StorageRetentionPolicy { Days = days, KeepLastPerUnit = keepLast }, _now)
            .Select(e => Math.Round((_now - e.Artifact.StartedUtc).TotalDays))
            .Order()];

    [Fact]
    public void DeletesOnlyCopiesOlderThanTheCutoffBeyondKeepLast()
        => Assert.Equal([20, 30], Expired([Entry("Sales", 1), Entry("Sales", 10), Entry("Sales", 20), Entry("Sales", 30)], days: 14, keepLast: 1));

    [Fact]
    public void AHeldBackupAndTheBackupsItDependsOnAreNeverExpired()
    {
        var full = Entry("Sales", 40);
        var held = Entry("Sales", 39);
        held = held with { Artifact = held.Artifact with { ParentArtifactId = full.Artifact.ArtifactId, HeldUtc = _now.AddDays(-1), HeldBy = "admin" } };
        var unrelated = Entry("Sales", 30);

        Assert.Equal([30], Expired([Entry("Sales", 1), full, held, unrelated], days: 14, keepLast: 1));
        Assert.Equal([30, 39, 40], Expired([Entry("Sales", 1), full, held with { Artifact = held.Artifact with { HeldUtc = null } }, unrelated], days: 14, keepLast: 1));
    }

    [Fact]
    public void KeepLastProtectsTheNewestCopiesEvenWhenOld()
        => Assert.Equal([60], Expired([Entry("Sales", 40), Entry("Sales", 50), Entry("Sales", 60)], days: 14, keepLast: 2));

    [Fact]
    public void ACopyExactlyAtTheCutoffIsKept()
        => Assert.Empty(Expired([Entry("Sales", 0), Entry("Sales", 14)], days: 14, keepLast: 1));

    [Fact]
    public void NonPositiveDaysDisablesDeletion()
    {
        Assert.Empty(Expired([Entry("Sales", 100), Entry("Sales", 200)], days: 0, keepLast: 0));
        Assert.Empty(Expired([Entry("Sales", 100), Entry("Sales", 200)], days: -1, keepLast: 0));
    }

    [Fact]
    public void NegativeKeepLastIsTreatedAsZero()
        => Assert.Equal([100, 200], Expired([Entry("Sales", 100), Entry("Sales", 200)], days: 14, keepLast: -3));

    [Fact]
    public void DatabasesWhoseNamesDifferOnlyInLetterCaseAreKeptApart()
        => Assert.Equal([40], Expired([Entry("Sales", 20), Entry("SALES", 30), Entry("SALES", 40), Entry("Hr", 50)], days: 14, keepLast: 1));

    [Fact]
    public void OnlyCommittedCopiesAreConsidered()
        => Assert.Equal([30], Expired(
            [Entry("Sales", 1), Entry("Sales", 30), Entry("Sales", 40, CopyState.Deleted), Entry("Sales", 50, CopyState.Missing)],
            days: 14,
            keepLast: 1));

    [Fact]
    public void ACopyStillUnderImmutabilityIsSkippedUntilItsDate()
    {
        Assert.Empty(Expired([Entry("Sales", 1), Entry("Sales", 30, retainUntil: _now.AddDays(1))], days: 14, keepLast: 1));
        Assert.Equal([30], Expired([Entry("Sales", 1), Entry("Sales", 30, retainUntil: _now.AddDays(-1))], days: 14, keepLast: 1));
    }

    [Fact]
    public void TheNewestArtifactPerUnitIgnoresUncommittedCopies()
    {
        var committed = Entry("Sales", 5);
        var newerFailed = Entry("Sales", 1, CopyState.Failed);
        var other = Entry("sales", 3);

        var newest = RetentionPlanner.NewestArtifactPerUnit([committed, newerFailed, other, Entry("Sales", 9)]);

        Assert.Equal(committed.Artifact.ArtifactId, newest[ArtifactNames.UnitKey(ArtifactNames.DatabaseUnit, "Sales")]);
        Assert.Equal(other.Artifact.ArtifactId, newest[ArtifactNames.UnitKey(ArtifactNames.DatabaseUnit, "sales")]);
    }

    [Fact]
    public void ADatabaseNamedLikeTheGlobalsUnitIsRetainedSeparatelyFromTheGlobals()
    {
        var globals = Entry(ArtifactNames.GlobalsUnitName, 30, unitKind: ArtifactNames.GlobalsUnit);
        var database = Entry(ArtifactNames.GlobalsUnitName, 20);

        Assert.Empty(Expired([globals, database], days: 14, keepLast: 1));

        var newest = RetentionPlanner.NewestArtifactPerUnit([globals, database]);
        Assert.Equal(globals.Artifact.ArtifactId, newest[ArtifactNames.UnitKey(ArtifactNames.GlobalsUnit, ArtifactNames.GlobalsUnitName)]);
        Assert.Equal(database.Artifact.ArtifactId, newest[ArtifactNames.UnitKey(ArtifactNames.DatabaseUnit, ArtifactNames.GlobalsUnitName)]);
    }

    [Theory]
    [InlineData(3, 2, false)]
    [InlineData(3, 4, true)]
    [InlineData(0, 0, false)]
    [InlineData(0, 1, true)]
    public void LocalExpiryUsesLastWriteTime(int localDays, int ageDays, bool expected)
        => Assert.Equal(
            expected,
            RetentionPlanner.IsLocalFileExpired(_now.AddDays(-ageDays), new RetentionOptions { LocalDays = localDays }, _now));
}
