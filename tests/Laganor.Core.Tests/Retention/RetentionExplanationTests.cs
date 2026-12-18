using Laganor.Core.Catalog;
using Laganor.Core.Retention;
using Laganor.Core.Storage;
using Xunit;

namespace Laganor.Core.Tests.Retention;

public sealed class RetentionExplanationTests
{
    private static readonly DateTimeOffset _now = new(2026, 6, 30, 12, 0, 0, TimeSpan.Zero);

    private static CatalogEntry Entry(DateTimeOffset started, string target = "t")
    {
        var id = ArtifactKeys.NewArtifactId(started);
        return new CatalogEntry(
            new CatalogArtifact { ArtifactId = id, SourceId = "erp", EngineId = "e", Unit = "Sales", StartedUtc = started },
            new CatalogCopy { ArtifactId = id, TargetId = target, State = CopyState.Committed });
    }

    [Fact]
    public void TheDayRuleKeepsABackupUntilItsAgePassesTheLimitAndNamesTheLastBackupsKept()
    {
        var newest = Entry(_now.AddHours(-2));
        var old = Entry(_now.AddDays(-20));
        var policy = new StorageRetentionPolicy { Days = 14, KeepLastPerUnit = 1 };

        var reasons = RetentionPlanner.Explain([newest, old], policy, _now, TimeZoneInfo.Utc);

        Assert.Equal(
            [new RetentionReason(RetentionRule.KeepLast, null), new RetentionReason(RetentionRule.Days, newest.Artifact.StartedUtc.AddDays(14))],
            reasons[newest.Artifact.ArtifactId]);
        Assert.False(reasons.ContainsKey(old.Artifact.ArtifactId));
    }

    [Fact]
    public void ADayRuleOfZeroKeepsEverythingForever()
    {
        var entry = Entry(_now.AddDays(-400));

        var reasons = RetentionPlanner.Explain([entry], new StorageRetentionPolicy { Days = 0, KeepLastPerUnit = 0 }, _now, TimeZoneInfo.Utc);

        Assert.Equal([new RetentionReason(RetentionRule.KeepForever, null)], reasons[entry.Artifact.ArtifactId]);
    }

    [Fact]
    public void TieredRulesNameEachRuleAndTheStartOfTheDayItExpires()
    {
        var today = Entry(new DateTimeOffset(2026, 6, 30, 3, 0, 0, TimeSpan.Zero));
        var monthStart = Entry(new DateTimeOffset(2026, 6, 1, 3, 0, 0, TimeSpan.Zero));
        var policy = new StorageRetentionPolicy { KeepDaily = 7, KeepWeekly = 0, KeepMonthly = 12, KeepYearly = 0 };

        var reasons = RetentionPlanner.Explain([today, monthStart], policy, _now, TimeZoneInfo.Utc);

        Assert.Equal([new RetentionReason(RetentionRule.Daily, new DateTimeOffset(2026, 7, 7, 0, 0, 0, TimeSpan.Zero))], reasons[today.Artifact.ArtifactId]);
        Assert.Equal([new RetentionReason(RetentionRule.Monthly, new DateTimeOffset(2027, 6, 1, 0, 0, 0, TimeSpan.Zero))], reasons[monthStart.Artifact.ArtifactId]);
    }

    [Fact]
    public void TheDailyRuleNamesEachOfTheNewestBackupsItKeepsOfADay()
    {
        var morning = Entry(new DateTimeOffset(2026, 6, 29, 8, 0, 0, TimeSpan.Zero));
        var afternoon = Entry(new DateTimeOffset(2026, 6, 29, 14, 0, 0, TimeSpan.Zero));
        var evening = Entry(new DateTimeOffset(2026, 6, 29, 20, 0, 0, TimeSpan.Zero));

        var reasons = RetentionPlanner.Explain([evening, afternoon, morning], StorageRetentionPolicy.Tiered(7, 0, 0, 0, 2), _now, TimeZoneInfo.Utc);

        var daily = new RetentionReason(RetentionRule.Daily, new DateTimeOffset(2026, 7, 6, 0, 0, 0, TimeSpan.Zero));
        Assert.Equal([daily], reasons[evening.Artifact.ArtifactId]);
        Assert.Equal([daily], reasons[afternoon.Artifact.ArtifactId]);
        Assert.False(reasons.ContainsKey(morning.Artifact.ArtifactId));
    }

    [Fact]
    public void TheExplanationAgreesWithTheCopiesRetentionDeletes()
    {
        var entries = Enumerable.Range(0, 40).Select(day => Entry(_now.AddDays(-day).AddHours(-1))).ToList();
        var policy = new StorageRetentionPolicy { KeepDaily = 7, KeepWeekly = 4, KeepMonthly = 2, KeepYearly = 1 };

        var reasons = RetentionPlanner.Explain(entries, policy, _now, TimeZoneInfo.Utc);
        var expired = RetentionPlanner.SelectExpiredCopies(entries, policy, _now, TimeZoneInfo.Utc).Select(e => e.Artifact.ArtifactId).ToHashSet();

        foreach (var entry in entries)
        {
            Assert.Equal(expired.Contains(entry.Artifact.ArtifactId), !reasons.ContainsKey(entry.Artifact.ArtifactId));
        }
    }

    [Fact]
    public void TheStartOfADayIsReadInTheScheduleTimeZone()
    {
        var zone = TimeZoneInfo.CreateCustomTimeZone("plus-three", TimeSpan.FromHours(3), "plus-three", "plus-three");

        Assert.Equal(new DateTimeOffset(2026, 7, 6, 21, 0, 0, TimeSpan.Zero), RetentionPlanner.StartOfDay(new DateOnly(2026, 7, 7), zone));
    }

    [Fact]
    public void ABackupWithoutARuleOfItsOwnIsKeptWithTheChainItBelongsTo()
    {
        var full = Entry(_now.AddDays(-2));
        var differential = Dependent(_now.AddDays(-2).AddHours(6), full);
        var log = Dependent(_now.AddDays(-2).AddHours(7), differential);
        var lone = Entry(_now.AddDays(-40));
        var policy = new StorageRetentionPolicy { KeepWeekly = 2 };

        var reasons = RetentionPlanner.Explain([full, differential, log, lone], policy, _now, TimeZoneInfo.Utc);

        var kept = Assert.Single(reasons[full.Artifact.ArtifactId]);
        Assert.Equal(RetentionRule.Weekly, kept.Rule);
        Assert.Equal([new RetentionReason(RetentionRule.Chain, kept.UntilUtc)], reasons[differential.Artifact.ArtifactId]);
        Assert.Equal([new RetentionReason(RetentionRule.Chain, kept.UntilUtc)], reasons[log.Artifact.ArtifactId]);
        Assert.False(reasons.ContainsKey(lone.Artifact.ArtifactId));
    }

    private static CatalogEntry Dependent(DateTimeOffset started, CatalogEntry parent)
    {
        var id = ArtifactKeys.NewArtifactId(started);
        return new CatalogEntry(
            new CatalogArtifact { ArtifactId = id, SourceId = "erp", EngineId = "e", Unit = "Sales", StartedUtc = started, ParentArtifactId = parent.Artifact.ArtifactId },
            new CatalogCopy { ArtifactId = id, TargetId = "t", State = CopyState.Committed });
    }
}
