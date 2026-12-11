using Laganor.Core.Scheduling;
using Quartz;

namespace Laganor.Core.Jobs;

public static class JobScheduleEvaluator
{
    public const int MaxPreviewCount = 100;
    private const int MaxEmptyDays = 3700;
    private static readonly TimeSpan _day = TimeSpan.FromDays(1);

    public static bool IsValid(JobSchedule schedule)
    {
        ArgumentNullException.ThrowIfNull(schedule);
        return !schedule.Validate().Any();
    }

    public static IEnumerable<DateTimeOffset> After(JobSchedule schedule, TimeZoneInfo zone, DateTimeOffset after)
    {
        ArgumentNullException.ThrowIfNull(schedule);
        ArgumentNullException.ThrowIfNull(zone);
        if (!IsValid(schedule))
        {
            return [];
        }

        return schedule.Repeat == ScheduleRepeat.Cron ? CronAfter(schedule.Cron!, zone, after) : WallClockAfter(schedule, zone, after);
    }

    public static IReadOnlyList<DateTimeOffset> Next(JobSchedule schedule, TimeZoneInfo zone, DateTimeOffset after, int count)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(count);
        return [.. After(schedule, zone, after).Take(Math.Min(count, MaxPreviewCount))];
    }

    public static DateTimeOffset? NextAfter(JobSchedule schedule, TimeZoneInfo zone, DateTimeOffset after)
    {
        foreach (var next in After(schedule, zone, after))
        {
            return next;
        }

        return null;
    }

    public static IReadOnlyList<DateTimeOffset> Between(JobSchedule schedule, TimeZoneInfo zone, DateTimeOffset fromInclusive, DateTimeOffset toExclusive)
    {
        var result = new List<DateTimeOffset>();
        foreach (var next in After(schedule, zone, fromInclusive.AddTicks(-1)))
        {
            if (next >= toExclusive)
            {
                break;
            }

            result.Add(next);
        }

        return result;
    }

    public static IReadOnlyList<TimeOnly> TimesOfDay(JobSchedule schedule)
    {
        ArgumentNullException.ThrowIfNull(schedule);
        if (schedule.Repeat == ScheduleRepeat.OnDays)
        {
            return [schedule.At];
        }

        var step = schedule.Step.Ticks;
        if (step <= 0)
        {
            return [];
        }

        var phase = schedule.At.Ticks % step;
        var times = new List<TimeOnly>();
        for (var ticks = phase; ticks < _day.Ticks; ticks += step)
        {
            times.Add(new TimeOnly(ticks));
        }

        return times;
    }

    private static IEnumerable<DateTimeOffset> WallClockAfter(JobSchedule schedule, TimeZoneInfo zone, DateTimeOffset after)
    {
        var times = TimesOfDay(schedule);
        if (times.Count == 0)
        {
            yield break;
        }

        var allInstants = schedule.Repeat != ScheduleRepeat.OnDays;
        var day = DateOnly.FromDateTime(LocalTime.ToLocal(after, zone)).AddDays(-1);
        var last = after;
        var empty = 0;
        while (empty < MaxEmptyDays)
        {
            var found = false;
            if (schedule.Days.Contains(day.DayOfWeek))
            {
                var instants = new List<DateTimeOffset>();
                foreach (var time in times)
                {
                    var local = day.ToDateTime(time);
                    var candidates = LocalTime.Instants(local, zone);
                    if (allInstants)
                    {
                        instants.AddRange(candidates);
                    }
                    else
                    {
                        instants.Add(candidates[0]);
                    }
                }

                foreach (var instant in instants.Order())
                {
                    if (instant > last)
                    {
                        last = instant;
                        found = true;
                        yield return instant;
                    }
                }
            }

            empty = found ? 0 : empty + 1;
            day = day.AddDays(1);
        }
    }

    private static IEnumerable<DateTimeOffset> CronAfter(string cron, TimeZoneInfo zone, DateTimeOffset after)
    {
        if (!ScheduleHelper.IsValid(cron))
        {
            yield break;
        }

        var expression = new CronExpression(cron.Trim()) { TimeZone = zone };
        DateTimeOffset? next = after;
        while (true)
        {
            next = expression.GetNextValidTimeAfter(next.Value);
            if (next is null)
            {
                yield break;
            }

            yield return next.Value.ToUniversalTime();
        }
    }
}
