using Laganor.Core.Configuration;
using Laganor.Core.Scheduling;
using Xunit;

namespace Laganor.Core.Tests.Scheduling;

public sealed class ScheduleHelperTests
{
    private static readonly DateTimeOffset _after = new(2026, 3, 2, 12, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData("0 0 3 * * ?", true)]
    [InlineData(" 0 15 */4 ? * MON-FRI ", true)]
    [InlineData("0 0 3 * *", false)]
    [InlineData("not a cron", false)]
    [InlineData("0 0 99 * * ?", false)]
    [InlineData("0 75 3 * * ?", false)]
    [InlineData("0 0 3-27 * * ?", false)]
    [InlineData("0 0/15 3-23 * * ?", true)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void IsValid(string? cron, bool expected) => Assert.Equal(expected, ScheduleHelper.IsValid(cron));

    [Fact]
    public void NormalizeCronTrimsValidAndReplacesInvalid()
    {
        Assert.Equal("0 0 1 * * ?", ScheduleHelper.NormalizeCron("  0 0 1 * * ?  "));
        Assert.Equal(ScheduleHelper.DefaultCron, ScheduleHelper.NormalizeCron("bogus"));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("UTC")]
    [InlineData("Etc/UTC")]
    public void UtcIsTheDefaultTimeZone(string? id) => Assert.Equal(TimeZoneInfo.Utc, ScheduleHelper.ResolveTimeZone(id));

    [Fact]
    public void IanaTimeZoneIsResolved()
    {
        Assert.True(ScheduleHelper.TryResolveTimeZone("Europe/Berlin", out var zone));
        Assert.True(zone.HasIanaId);
    }

    [Theory]
    [InlineData("Mars/Olympus_Mons")]
    [InlineData("W. Europe Standard Time")]
    public void NonIanaTimeZoneIsRejected(string id)
    {
        Assert.False(ScheduleHelper.TryResolveTimeZone(id, out _));
        Assert.Throws<TimeZoneNotFoundException>(() => ScheduleHelper.ResolveTimeZone(id));
    }

    [Fact]
    public void NextRunsAreComputedInTheGivenTimeZone()
    {
        var runs = ScheduleHelper.NextRuns("0 0 3 * * ?", "America/New_York", _after, 3);

        Assert.Equal(3, runs.Count);
        Assert.All(runs, r => Assert.Equal(3, r.Hour));
        Assert.Equal(TimeSpan.FromHours(-5), runs[0].Offset);
        Assert.Equal(new DateTimeOffset(2026, 3, 3, 8, 0, 0, TimeSpan.Zero), runs[0].ToUniversalTime());
    }

    [Fact]
    public void NextRunsHandlesDaylightSavingTransition()
    {
        var runs = ScheduleHelper.NextRuns("0 0 12 * * ?", "America/New_York", new DateTimeOffset(2026, 3, 7, 0, 0, 0, TimeSpan.Zero), 2);

        Assert.Equal(TimeSpan.FromHours(-5), runs[0].Offset);
        Assert.Equal(TimeSpan.FromHours(-4), runs[1].Offset);
        Assert.All(runs, r => Assert.Equal(12, r.Hour));
    }

    [Fact]
    public void NextRunsIsEmptyForInvalidCron() => Assert.Empty(ScheduleHelper.NextRuns("bad", "UTC", _after));

    [Fact]
    public void NextRunRespectsEnabledFlagsAndServerCron()
    {
        var options = new LaganorOptions();
        var server = new ServerProfile { Id = "erp", Jobs = [Laganor.Core.Jobs.BackupJob.ImplicitFull("0 30 1 * * ?")] };

        Assert.Equal(new DateTimeOffset(2026, 3, 3, 1, 30, 0, TimeSpan.Zero), ScheduleHelper.NextRun(options, server, _after));

        server.Enabled = false;
        Assert.Null(ScheduleHelper.NextRun(options, server, _after));

        server.Enabled = true;
        options.Schedule.Enabled = false;
        Assert.Null(ScheduleHelper.NextRun(options, server, _after));
    }

    [Fact]
    public void StaggerTimesSpacesServersByEstimatedDuration()
    {
        var times = ScheduleHelper.StaggerTimes(
            [TimeSpan.FromMinutes(40), null, TimeSpan.FromMinutes(1)],
            new TimeSpan(23, 0, 0),
            minGapMinutes: 15);

        Assert.Equal([new TimeSpan(23, 0, 0), new TimeSpan(23, 50, 0), new TimeSpan(0, 5, 0)], times);
    }

    [Fact]
    public void StaggerTimesUsesAtLeastOneMinuteGap()
    {
        var times = ScheduleHelper.StaggerTimes([null, null], TimeSpan.Zero, minGapMinutes: 0);

        Assert.Equal([TimeSpan.Zero, TimeSpan.FromMinutes(1)], times);
    }

    [Fact]
    public void DescribeDaily()
    {
        var description = ScheduleHelper.Describe("0 5 3 * * ?");

        Assert.Equal(CronPatternKind.Daily, description.Kind);
        Assert.Equal(3, description.Hour);
        Assert.Equal(5, description.Minute);
    }

    [Theory]
    [InlineData("0 0 22 ? * MON-FRI")]
    [InlineData("0 0 22 ? * 2-6")]
    public void DescribeWeekdays(string cron) => Assert.Equal(CronPatternKind.Weekdays, ScheduleHelper.Describe(cron).Kind);

    [Fact]
    public void DescribeWeekly()
    {
        var description = ScheduleHelper.Describe("0 0 1 ? * SUN,4");

        Assert.Equal(CronPatternKind.Weekly, description.Kind);
        Assert.Equal([DayOfWeek.Sunday, DayOfWeek.Wednesday], description.DaysOfWeek);
    }

    [Fact]
    public void DescribeMonthly()
    {
        var description = ScheduleHelper.Describe("0 0 2 15 * ?");

        Assert.Equal(CronPatternKind.Monthly, description.Kind);
        Assert.Equal(15, description.DayOfMonth);
    }

    [Theory]
    [InlineData("0 10 0/6 * * ?")]
    [InlineData("0 10 */6 ? * *")]
    public void DescribeHourlyInterval(string cron)
    {
        var description = ScheduleHelper.Describe(cron);

        Assert.Equal(CronPatternKind.HourlyInterval, description.Kind);
        Assert.Equal(6, description.IntervalHours);
        Assert.Equal(10, description.Minute);
    }

    [Theory]
    [InlineData("0 0 3 L * ?")]
    [InlineData("30 0 3 * * ?")]
    [InlineData("0 0 3 * 1 ?")]
    [InlineData("0 0 3 ? * MON#2")]
    public void DescribeCustom(string cron)
    {
        var description = ScheduleHelper.Describe(cron);

        Assert.Equal(CronPatternKind.Custom, description.Kind);
        Assert.Equal(cron, description.Expression);
    }

    [Fact]
    public void DescribeInvalid() => Assert.Equal(CronPatternKind.Invalid, ScheduleHelper.Describe("nope").Kind);

    [Theory]
    [InlineData("Turkey", "Europe/Istanbul")]
    [InlineData("US/Eastern", "America/New_York")]
    public void AZoneNamedByAnOldAliasIsReportedByTheNameTheZoneListUses(string machineZone, string expected)
    {
        if (!TimeZoneInfo.TryFindSystemTimeZoneById(machineZone, out var zone) || !zone.HasIanaId)
        {
            Assert.Skip($"This machine does not know the time zone {machineZone} by its IANA name.");
            return;
        }

        var id = ScheduleHelper.IanaIdOf(zone);

        Assert.Equal(expected, id);
        Assert.Contains(id, ScheduleHelper.IanaTimeZoneIds());
    }

    [Fact]
    public void EveryNameOfTheZoneListIsReportedUnchanged()
    {
        var zones = ScheduleHelper.IanaTimeZoneIds();

        Assert.All(zones, id => Assert.Equal(id, ScheduleHelper.IanaIdOf(ScheduleHelper.ResolveTimeZone(id))));
    }

    [Fact]
    public void TheMachineZoneIsInTheZoneList()
        => Assert.Contains(ScheduleHelper.IanaIdOf(TimeZoneInfo.Local), ScheduleHelper.IanaTimeZoneIds());
}
