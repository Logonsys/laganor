using Laganor.Core.Jobs;
using Laganor.Core.Scheduling;
using Xunit;

namespace Laganor.Core.Tests.Jobs;

public sealed class JobScheduleEvaluatorTests
{
    private static readonly TimeZoneInfo _berlin = ScheduleHelper.ResolveTimeZone("Europe/Berlin");
    private static readonly TimeZoneInfo _istanbul = ScheduleHelper.ResolveTimeZone("Europe/Istanbul");

    private static JobSchedule Daily(int hour, int minute, params DayOfWeek[] days) => new()
    {
        Repeat = ScheduleRepeat.OnDays,
        At = new TimeOnly(hour, minute),
        Days = days.Length == 0 ? [.. JobSchedule.EveryDay] : [.. days],
    };

    private static DateTimeOffset Utc(int month, int day, int hour, int minute = 0) => new(2026, month, day, hour, minute, 0, TimeSpan.Zero);

    [Fact]
    public void ADailyStartFollowsTheZoneAcrossTheSpringChange()
    {
        var runs = JobScheduleEvaluator.Next(Daily(3, 0), _berlin, Utc(3, 27, 12), 3);

        Assert.Equal([Utc(3, 28, 2), Utc(3, 29, 1), Utc(3, 30, 1)], runs);
    }

    [Fact]
    public void ADailyStartInTheSkippedHourRunsRightAfterTheChange()
    {
        var runs = JobScheduleEvaluator.Next(Daily(2, 30), _berlin, Utc(3, 28, 12), 2);

        Assert.Equal(Utc(3, 29, 1, 30), runs[0]);
        Assert.Equal(new TimeOnly(3, 30), TimeOnly.FromDateTime(TimeZoneInfo.ConvertTime(runs[0], _berlin).DateTime));
        Assert.Equal(Utc(3, 30, 0, 30), runs[1]);
    }

    [Fact]
    public void ADailyStartInTheRepeatedHourRunsOnceOnTheFirstPass()
    {
        var runs = JobScheduleEvaluator.Next(Daily(2, 30), _berlin, Utc(10, 24, 12), 2);

        Assert.Equal([Utc(10, 25, 0, 30), Utc(10, 26, 1, 30)], runs);
    }

    [Fact]
    public void EveryFifteenMinutesKeepsRealIntervalsThroughBothChanges()
    {
        var schedule = new JobSchedule { Repeat = ScheduleRepeat.EveryMinutes, Interval = 15, At = TimeOnly.MinValue };

        var spring = JobScheduleEvaluator.Between(schedule, _berlin, Utc(3, 29, 0), Utc(3, 29, 2));
        var autumn = JobScheduleEvaluator.Between(schedule, _berlin, Utc(10, 25, 0), Utc(10, 25, 2));

        Assert.Equal(8, spring.Count);
        Assert.All(spring.Zip(spring.Skip(1)), pair => Assert.Equal(TimeSpan.FromMinutes(15), pair.Second - pair.First));
        Assert.Equal(8, autumn.Count);
        Assert.All(autumn.Zip(autumn.Skip(1)), pair => Assert.Equal(TimeSpan.FromMinutes(15), pair.Second - pair.First));
    }

    [Fact]
    public void EveryNHoursIsAnchoredOnTheStartTimeAndRestrictedToTheChosenDays()
    {
        var schedule = new JobSchedule
        {
            Repeat = ScheduleRepeat.EveryHours,
            Interval = 6,
            At = new TimeOnly(22, 0),
            Days = [DayOfWeek.Monday],
        };

        var runs = JobScheduleEvaluator.Between(schedule, TimeZoneInfo.Utc, Utc(11, 30, 0), Utc(12, 7, 0));

        Assert.Equal([Utc(11, 30, 4), Utc(11, 30, 10), Utc(11, 30, 16), Utc(11, 30, 22)], runs);
        Assert.Equal("0 0 4/6 ? * MON", JobScheduleText.ToCron(schedule));
    }

    [Fact]
    public void CronSchedulesAreEvaluatedInTheScheduleTimeZone()
    {
        var runs = JobScheduleEvaluator.Next(JobSchedule.FromCron("0 0 3 * * ?"), _istanbul, Utc(12, 1, 12), 2);

        Assert.Equal([Utc(12, 2, 0), Utc(12, 3, 0)], runs);
    }

    [Fact]
    public void TheNextRunsOfAnUnsavedDefinitionStartAfterTheGivenTime()
    {
        var schedule = Daily(3, 0, DayOfWeek.Wednesday, DayOfWeek.Thursday, DayOfWeek.Friday);

        var runs = JobScheduleEvaluator.Next(schedule, _istanbul, Utc(12, 1, 21), 3);

        Assert.Equal([Utc(12, 2, 0), Utc(12, 3, 0), Utc(12, 4, 0)], runs);
        Assert.Equal("0 0 3 ? * WED,THU,FRI", JobScheduleText.Canonical(schedule));
    }

    [Theory]
    [InlineData(ScheduleRepeat.EveryMinutes, 0, "interval")]
    [InlineData(ScheduleRepeat.EveryHours, 24, "interval")]
    [InlineData(ScheduleRepeat.OnDays, 1, "days")]
    [InlineData(ScheduleRepeat.Cron, 1, "cron")]
    public void InvalidDefinitionsNameTheirField(ScheduleRepeat repeat, int interval, string field)
    {
        var schedule = new JobSchedule { Repeat = repeat, Interval = interval, Days = field == "days" ? [] : [.. JobSchedule.EveryDay], Cron = "not a cron" };

        Assert.Contains(field, schedule.Validate());
        Assert.Empty(JobScheduleEvaluator.Next(schedule, TimeZoneInfo.Utc, Utc(1, 1, 0), 3));
    }

    [Fact]
    public void SeveralTimesOfDayStartOnEachChosenDayInOrder()
    {
        var schedule = Daily(22, 0);
        schedule.Times = [new TimeOnly(16, 0), new TimeOnly(8, 0), new TimeOnly(12, 0), new TimeOnly(22, 0)];

        var runs = JobScheduleEvaluator.Between(schedule, _istanbul, Utc(5, 4, 0), Utc(5, 5, 0));

        Assert.Equal([Utc(5, 4, 5), Utc(5, 4, 9), Utc(5, 4, 13), Utc(5, 4, 19)], runs);
        Assert.Equal("0 0 8,12,16,22 ? * *", JobScheduleText.Canonical(schedule));
        Assert.Equal(TimeSpan.FromHours(6), schedule.Step);
    }

    [Fact]
    public void TimesWithDifferentMinutesHaveNoCronForm()
    {
        var schedule = Daily(8, 0, DayOfWeek.Monday, DayOfWeek.Friday);
        schedule.Times = [new TimeOnly(8, 0), new TimeOnly(12, 30)];

        Assert.Null(JobScheduleText.ToCron(schedule));
        Assert.Equal("T@08:00,12:30 MON,FRI", JobScheduleText.Canonical(schedule));
        Assert.Equal([new TimeOnly(8, 0), new TimeOnly(12, 30)], JobScheduleEvaluator.TimesOfDay(schedule));
    }

    [Fact]
    public void RepeatedTimesTooManyTimesAndTimesOnOtherRepeatsAreRefused()
    {
        var repeated = Daily(8, 0);
        repeated.Times = [new TimeOnly(8, 0), new TimeOnly(8, 0)];
        var many = Daily(0, 0);
        many.Times = [.. Enumerable.Range(0, JobSchedule.MaxTimes + 1).Select(i => new TimeOnly(0, i))];
        var hourly = new JobSchedule { Repeat = ScheduleRepeat.EveryHours, Interval = 4, Times = [new TimeOnly(8, 0)] };

        Assert.Equal(["times"], repeated.Validate());
        Assert.Equal(["times"], many.Validate());
        Assert.Equal(["times"], hourly.Validate());
        Assert.Empty(Daily(8, 0).Validate());
    }

    [Fact]
    public void AnIntervalThatDoesNotDivideAnHourHasNoCronForm()
    {
        var schedule = new JobSchedule { Repeat = ScheduleRepeat.EveryMinutes, Interval = 90 };

        Assert.Null(JobScheduleText.ToCron(schedule));
        Assert.Equal("PT90M@03:00 *", JobScheduleText.Canonical(schedule));
        Assert.Equal(16, JobScheduleEvaluator.Between(schedule, TimeZoneInfo.Utc, Utc(5, 1, 0), Utc(5, 2, 0)).Count);
    }

    [Fact]
    public void TheBackupWindowCrossesMidnightAndTellsWhenItCloses()
    {
        var window = new BackupWindow { From = new TimeOnly(22, 0), To = new TimeOnly(6, 0) };

        Assert.True(window.Contains(Utc(12, 1, 23), TimeZoneInfo.Utc));
        Assert.True(window.Contains(Utc(12, 2, 5, 59), TimeZoneInfo.Utc));
        Assert.False(window.Contains(Utc(12, 2, 6), TimeZoneInfo.Utc));
        Assert.Equal(Utc(12, 2, 6), window.ClosesAfter(Utc(12, 2, 3), TimeZoneInfo.Utc));
        Assert.Null(window.ClosesAfter(Utc(12, 2, 12), TimeZoneInfo.Utc));
        var week = window.Spans(Utc(11, 30, 0), Utc(12, 7, 0), TimeZoneInfo.Utc);
        Assert.Equal(new TimeRange(Utc(11, 30, 0), Utc(11, 30, 6)), week[0]);
        Assert.Equal(8, week.Count);
    }
}
