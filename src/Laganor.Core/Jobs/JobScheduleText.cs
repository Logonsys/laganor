using System.Globalization;

namespace Laganor.Core.Jobs;

public static class JobScheduleText
{
    private static readonly string[] _dayNames = ["SUN", "MON", "TUE", "WED", "THU", "FRI", "SAT"];

    public static string Canonical(JobSchedule schedule)
    {
        ArgumentNullException.ThrowIfNull(schedule);
        if (ToCron(schedule) is { } cron)
        {
            return cron;
        }

        return schedule.Repeat == ScheduleRepeat.OnDays
            ? string.Create(CultureInfo.InvariantCulture, $"T@{string.Join(",", schedule.DailyTimes.Select(t => t.ToString("HH:mm", CultureInfo.InvariantCulture)))} {Days(schedule.Days)}")
            : string.Create(CultureInfo.InvariantCulture, $"PT{(int)schedule.Step.TotalMinutes}M@{schedule.At:HH\\:mm} {Days(schedule.Days)}");
    }

    public static string? ToCron(JobSchedule schedule)
    {
        ArgumentNullException.ThrowIfNull(schedule);
        var days = Days(schedule.Days);
        switch (schedule.Repeat)
        {
            case ScheduleRepeat.Cron:
                return schedule.Cron?.Trim();
            case ScheduleRepeat.OnDays:
                var times = schedule.DailyTimes;
                if (times.Any(t => t.Minute != times[0].Minute))
                {
                    return null;
                }

                return string.Create(CultureInfo.InvariantCulture, $"0 {times[0].Minute} {string.Join(",", times.Select(t => t.Hour))} ? * {days}");
            case ScheduleRepeat.EveryHours:
                var hourPhase = schedule.At.Hour % schedule.Interval;
                return string.Create(CultureInfo.InvariantCulture, $"0 {schedule.At.Minute} {hourPhase}/{schedule.Interval} ? * {days}");
            case ScheduleRepeat.EveryMinutes when schedule.Interval < 60 && 60 % schedule.Interval == 0:
                var minutePhase = schedule.At.Minute % schedule.Interval;
                return string.Create(CultureInfo.InvariantCulture, $"0 {minutePhase}/{schedule.Interval} * ? * {days}");
            default:
                return null;
        }
    }

    private static string Days(List<DayOfWeek> days)
        => days.Count is 0 or 7 ? "*" : string.Join(",", days.OrderBy(d => ((int)d + 6) % 7).Select(d => _dayNames[(int)d]));
}
