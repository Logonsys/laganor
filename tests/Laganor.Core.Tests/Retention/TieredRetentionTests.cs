using Laganor.Core.Catalog;
using Laganor.Core.Retention;
using Laganor.Core.Storage;
using Xunit;

namespace Laganor.Core.Tests.Retention;

public sealed class TieredRetentionTests
{
    private static readonly DateTimeOffset _now = new(2026, 12, 2, 12, 0, 0, TimeSpan.Zero);
    private static readonly int[] _fourTimesADay = [2, 8, 14, 20];

    private static CatalogEntry Entry(DateTimeOffset started, string? parent = null, DateTimeOffset? retainUntil = null, string unit = "Sales", string? id = null)
    {
        var artifactId = id ?? ArtifactKeys.NewArtifactId(started);
        return new CatalogEntry(
            new CatalogArtifact
            {
                ArtifactId = artifactId,
                SourceId = "erp",
                EngineId = "e",
                Unit = unit,
                StartedUtc = started,
                ParentArtifactId = parent,
                BackupKind = parent is null ? ArtifactNames.FullBackup : "differential",
            },
            new CatalogCopy { ArtifactId = artifactId, TargetId = "t", State = CopyState.Committed, RetainUntilUtc = retainUntil });
    }

    private static List<CatalogEntry> Daily(int days, int hour = 1)
        => [.. Enumerable.Range(0, days).Select(i => Entry(new DateTimeOffset(_now.Date, TimeSpan.Zero).AddDays(-i).AddHours(hour)))];

    private static HashSet<DateOnly> KeptDays(IReadOnlyList<CatalogEntry> all, StorageRetentionPolicy policy, TimeZoneInfo? zone = null)
    {
        var expired = RetentionPlanner.SelectExpiredCopies(all, policy, _now, zone).Select(e => e.Artifact.ArtifactId).ToHashSet();
        return [.. all.Where(e => !expired.Contains(e.Artifact.ArtifactId)).Select(e => DateOnly.FromDateTime(e.Artifact.StartedUtc.UtcDateTime))];
    }

    [Theory]
    [InlineData(2, new[] { "12-02 02", "12-02 08", "12-01 14", "12-01 20", "11-30 14", "11-30 20", "11-29 14", "11-29 20", "11-28 14", "11-28 20", "11-27 14", "11-27 20", "11-26 14", "11-26 20" })]
    [InlineData(1, new[] { "12-02 08", "12-01 20", "11-30 20", "11-29 20", "11-28 20", "11-27 20", "11-26 20" })]
    public void TheDailyRowKeepsTheNewestBackupsOfEachDayUpToItsCountPerDay(int perDay, string[] expected)
    {
        var all = Enumerable.Range(0, 10)
            .SelectMany(day => _fourTimesADay.Select(hour => new DateTimeOffset(_now.Date, TimeSpan.Zero).AddDays(-day).AddHours(hour)))
            .Where(started => started <= _now)
            .Select(started => Entry(started))
            .ToList();

        var expired = RetentionPlanner.SelectExpiredCopies(all, StorageRetentionPolicy.Tiered(7, 0, 0, 0, perDay), _now).Select(e => e.Artifact.ArtifactId).ToHashSet();

        Assert.Equal(
            expected,
            all.Where(e => !expired.Contains(e.Artifact.ArtifactId)).Select(e => e.Artifact.StartedUtc.ToString("MM-dd HH", System.Globalization.CultureInfo.InvariantCulture)));
    }

    [Fact]
    public void DailyKeepsTheNewestBackupOfEachOfTheLastDays()
    {
        var day = new DateTimeOffset(_now.Date, TimeSpan.Zero);
        var earlier = Entry(day.AddHours(1));
        var later = Entry(day.AddHours(2));
        var yesterday = Entry(day.AddDays(-1).AddHours(1));
        var old = Entry(day.AddDays(-2).AddHours(1));
        var expired = RetentionPlanner.SelectExpiredCopies([earlier, later, yesterday, old], StorageRetentionPolicy.Tiered(2, 0, 0, 0), _now);
        Assert.Equal(new[] { earlier.Artifact.ArtifactId, old.Artifact.ArtifactId }.Order(StringComparer.Ordinal), expired.Select(e => e.Artifact.ArtifactId).Order(StringComparer.Ordinal));
    }

    [Fact]
    public void TheDesignDefaultKeepsSevenDailyFiveWeeklyAndTwelveMonthly()
    {
        var all = Daily(400);
        var kept = KeptDays(all, StorageRetentionPolicy.Tiered(7, 5, 12, 0));
        var today = DateOnly.FromDateTime(_now.UtcDateTime);
        for (var i = 0; i < 7; i++)
        {
            Assert.Contains(today.AddDays(-i), kept);
        }

        var weekStart = RetentionPlanner.WeekStart(today);
        for (var i = 1; i < 5; i++)
        {
            Assert.Contains(weekStart.AddDays(-7 * i), kept);
        }

        for (var i = 1; i < 12; i++)
        {
            var month = new DateOnly(today.Year, today.Month, 1).AddMonths(-i);
            Assert.Contains(month, kept);
        }

        Assert.DoesNotContain(new DateOnly(today.Year, today.Month, 1).AddMonths(-12), kept);
        Assert.True(kept.Count <= 7 + 5 + 12);
        Assert.Equal(DayOfWeek.Monday, weekStart.DayOfWeek);
    }

    [Fact]
    public void YearlyKeepsTheFirstBackupOfEachYear()
    {
        var all = Daily(800);
        var kept = KeptDays(all, StorageRetentionPolicy.Tiered(0, 0, 0, 3));
        Assert.Equal(
            [new DateOnly(2024, 9, 24), new DateOnly(2025, 1, 1), new DateOnly(2026, 1, 1)],
            kept.Order());
    }

    [Fact]
    public void DayBoundariesFollowTheScheduleTimeZone()
    {
        var zone = TimeZoneInfo.CreateCustomTimeZone("plus-three", TimeSpan.FromHours(3), "plus-three", "plus-three");
        var lateUtc = Entry(new DateTimeOffset(2026, 12, 1, 22, 0, 0, TimeSpan.Zero));
        var earlyUtc = Entry(new DateTimeOffset(2026, 12, 1, 20, 0, 0, TimeSpan.Zero));
        var utcExpired = RetentionPlanner.SelectExpiredCopies([lateUtc, earlyUtc], StorageRetentionPolicy.Tiered(2, 0, 0, 0), _now);
        Assert.Contains(utcExpired, e => e.Artifact.ArtifactId == earlyUtc.Artifact.ArtifactId);
        var localExpired = RetentionPlanner.SelectExpiredCopies([lateUtc, earlyUtc], StorageRetentionPolicy.Tiered(2, 0, 0, 0), _now, zone);
        Assert.Empty(localExpired);
    }

    [Fact]
    public void ALockedBackupWaitsUntilTheLockEnds()
    {
        var day = new DateTimeOffset(_now.Date, TimeSpan.Zero);
        var locked = Entry(day.AddDays(-10), retainUntil: _now.AddDays(20));
        var unlocked = Entry(day.AddDays(-11), retainUntil: _now.AddDays(-1));
        var expired = RetentionPlanner.SelectExpiredCopies([Entry(day.AddHours(1)), locked, unlocked], StorageRetentionPolicy.Tiered(7, 0, 0, 0), _now);
        Assert.Equal([unlocked.Artifact.ArtifactId], expired.Select(e => e.Artifact.ArtifactId));
    }

    [Fact]
    public void DependentBackupsAreKeptAsLongAsTheFullBackupTheyDependOn()
    {
        var day = new DateTimeOffset(_now.Date, TimeSpan.Zero);
        var keptFull = Entry(day.AddDays(-1));
        var keptDiff = Entry(day.AddDays(-1).AddHours(6), keptFull.Artifact.ArtifactId);
        var oldFull = Entry(day.AddDays(-20));
        var oldDiff = Entry(day.AddDays(-19), oldFull.Artifact.ArtifactId);
        var oldLog = Entry(day.AddDays(-18), oldDiff.Artifact.ArtifactId);
        var expired = RetentionPlanner.SelectExpiredCopies([keptFull, keptDiff, oldFull, oldDiff, oldLog], StorageRetentionPolicy.Tiered(7, 0, 0, 0), _now);
        Assert.Equal([oldLog.Artifact.ArtifactId, oldDiff.Artifact.ArtifactId, oldFull.Artifact.ArtifactId], expired.Select(e => e.Artifact.ArtifactId));
    }

    [Fact]
    public void ADependentsLockKeepsTheWholeChain()
    {
        var day = new DateTimeOffset(_now.Date, TimeSpan.Zero);
        var full = Entry(day.AddDays(-30));
        var diff = Entry(day.AddDays(-29), full.Artifact.ArtifactId, retainUntil: _now.AddDays(5));
        var expired = RetentionPlanner.SelectExpiredCopies([Entry(day.AddHours(1)), full, diff], StorageRetentionPolicy.Tiered(7, 0, 0, 0), _now);
        Assert.Empty(expired);
    }

    [Fact]
    public void TheDayRuleKeepsAChainWhileOneOfItsBackupsIsInsideItAndThenDeletesItWhole()
    {
        var full = Entry(_now.AddDays(-30));
        var diff = Entry(_now.AddDays(-2), full.Artifact.ArtifactId);
        CatalogEntry[] all = [Entry(_now.AddDays(-1)), full, diff];
        var policy = new StorageRetentionPolicy { Days = 14, KeepLastPerUnit = 1 };
        Assert.Empty(RetentionPlanner.SelectExpiredCopies(all, policy, _now));
        var later = RetentionPlanner.SelectExpiredCopies(all, policy, _now.AddDays(12).AddMinutes(1));
        Assert.Equal([diff.Artifact.ArtifactId, full.Artifact.ArtifactId], later.Select(e => e.Artifact.ArtifactId));
    }

    [Theory]
    [InlineData(0, 0, 0, 0, false)]
    [InlineData(7, 5, 12, 0, true)]
    [InlineData(-1, 5, 12, 0, false)]
    [InlineData(3651, 0, 0, 0, false)]
    [InlineData(0, 0, 0, 1, true)]
    public void ATieredPolicyMustKeepSomethingAndStayInRange(int daily, int weekly, int monthly, int yearly, bool valid)
        => Assert.Equal(valid, StorageRetentionPolicy.Tiered(daily, weekly, monthly, yearly).IsValid);
}
