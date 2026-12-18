using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using Laganor.Core.Configuration;
using Quartz;

namespace Laganor.Core.Scheduling;

public static class ScheduleHelper
{
    public const string DefaultCron = "0 0 3 * * ?";
    public const string DefaultTimeZoneId = "UTC";

    private const int MinutesPerDay = 24 * 60;
    private const double DurationSafetyFactor = 1.25;
    private const int StaggerRoundingMinutes = 5;

    private static readonly Dictionary<string, DayOfWeek> _dayAbbreviations = new(StringComparer.OrdinalIgnoreCase)
    {
        ["SUN"] = DayOfWeek.Sunday,
        ["MON"] = DayOfWeek.Monday,
        ["TUE"] = DayOfWeek.Tuesday,
        ["WED"] = DayOfWeek.Wednesday,
        ["THU"] = DayOfWeek.Thursday,
        ["FRI"] = DayOfWeek.Friday,
        ["SAT"] = DayOfWeek.Saturday,
    };

    private static readonly int[] _timeFieldLimits = [59, 59, 23];

    public static bool IsValid([NotNullWhen(true)] string? cron)
        => !string.IsNullOrWhiteSpace(cron) && CronExpression.TryParse(cron.Trim(), out _) && TimeFieldsInRange(cron.Trim());

    private static bool TimeFieldsInRange(string cron)
    {
        var fields = cron.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        for (var index = 0; index < _timeFieldLimits.Length && index < fields.Length; index++)
        {
            foreach (var item in fields[index].Split(','))
            {
                var values = item.Split('/')[0].Split('-');
                foreach (var value in values)
                {
                    if (int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var number) && number > _timeFieldLimits[index])
                    {
                        return false;
                    }
                }
            }
        }

        return true;
    }

    public static string NormalizeCron(string? cron) => IsValid(cron) ? cron.Trim() : DefaultCron;

    public static bool TryResolveTimeZone(string? id, [NotNullWhen(true)] out TimeZoneInfo? timeZone)
    {
        if (string.IsNullOrWhiteSpace(id) || IsUtcId(id.Trim()))
        {
            timeZone = TimeZoneInfo.Utc;
            return true;
        }

        if (TimeZoneInfo.TryFindSystemTimeZoneById(id.Trim(), out var found) && found.HasIanaId)
        {
            timeZone = found;
            return true;
        }

        timeZone = null;
        return false;
    }

    public static string IanaIdOf(TimeZoneInfo timeZone)
    {
        ArgumentNullException.ThrowIfNull(timeZone);
        if (timeZone.Id.Equals(TimeZoneInfo.Utc.Id, StringComparison.OrdinalIgnoreCase) || IsUtcId(timeZone.Id))
        {
            return DefaultTimeZoneId;
        }

        if (timeZone.HasIanaId)
        {
            return Canonical(timeZone);
        }

        return TimeZoneInfo.TryConvertWindowsIdToIanaId(timeZone.Id, out var iana) && TryResolveTimeZone(iana, out _)
            ? iana
            : DefaultTimeZoneId;
    }

    private static readonly Lazy<HashSet<string>> _listedZoneIds = new(() => TimeZoneInfo.GetSystemTimeZones()
        .Select(z => z.HasIanaId ? z.Id : TimeZoneInfo.TryConvertWindowsIdToIanaId(z.Id, out var iana) ? iana : null)
        .OfType<string>()
        .ToHashSet(StringComparer.Ordinal));

    private static string Canonical(TimeZoneInfo timeZone)
    {
        if (_listedZoneIds.Value.Contains(timeZone.Id)
            || !TimeZoneInfo.TryConvertIanaIdToWindowsId(timeZone.Id, out var windows)
            || !TimeZoneInfo.TryConvertWindowsIdToIanaId(windows, out var iana)
            || !_listedZoneIds.Value.Contains(iana)
            || !TryResolveTimeZone(iana, out var canonical)
            || !canonical.HasSameRules(timeZone))
        {
            return timeZone.Id;
        }

        return iana;
    }

    public static IReadOnlyList<string> IanaTimeZoneIds()
    {
        var ids = new SortedSet<string>(StringComparer.Ordinal) { DefaultTimeZoneId };
        foreach (var zone in TimeZoneInfo.GetSystemTimeZones())
        {
            var id = IanaIdOf(zone);
            if (id.Contains('/', StringComparison.Ordinal) && TryResolveTimeZone(id, out _))
            {
                ids.Add(id);
            }
        }

        return [.. ids];
    }

    public static TimeZoneInfo ResolveTimeZone(string? id)
        => TryResolveTimeZone(id, out var timeZone)
            ? timeZone
            : throw new TimeZoneNotFoundException($"'{id}' is not a known IANA time zone id.");

    public static IReadOnlyList<DateTimeOffset> NextRuns(string? cron, string? timeZoneId, DateTimeOffset after, int count = 5)
    {
        var runs = new List<DateTimeOffset>();
        if (!IsValid(cron) || count <= 0)
        {
            return runs;
        }

        var timeZone = ResolveTimeZone(timeZoneId);
        var expression = new CronExpression(cron.Trim(), timeZone);
        DateTimeOffset? next = after;
        for (var i = 0; i < count; i++)
        {
            next = expression.GetNextValidTimeAfter(next.Value);
            if (next is null)
            {
                break;
            }

            runs.Add(TimeZoneInfo.ConvertTime(next.Value, timeZone));
        }

        return runs;
    }

    public static DateTimeOffset? NextRun(LaganorOptions options, ServerProfile server, DateTimeOffset after)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(server);

        if (!options.Schedule.Enabled || !server.Enabled)
        {
            return null;
        }

        var zone = TryResolveTimeZone(options.Schedule.TimeZone, out var resolved) ? resolved : TimeZoneInfo.Utc;
        DateTimeOffset? earliest = null;
        foreach (var job in options.JobsFor(server).Where(j => j.Enabled))
        {
            if (Jobs.JobScheduleEvaluator.NextAfter(job.Schedule, zone, after) is { } next && (earliest is null || next < earliest))
            {
                earliest = next;
            }
        }

        return earliest;
    }

    public static IReadOnlyList<TimeSpan> StaggerTimes(IReadOnlyList<TimeSpan?> lastDurations, TimeSpan start, int minGapMinutes)
    {
        ArgumentNullException.ThrowIfNull(lastDurations);

        var times = new List<TimeSpan>(lastDurations.Count);
        var gap = Math.Max(1, minGapMinutes);
        var minutes = Math.Floor(start.TotalMinutes);
        foreach (var lastDuration in lastDurations)
        {
            var minuteOfDay = (int)(((minutes % MinutesPerDay) + MinutesPerDay) % MinutesPerDay);
            times.Add(new TimeSpan(minuteOfDay / 60, minuteOfDay % 60, 0));
            var estimated = lastDuration is { } duration
                ? Math.Ceiling(duration.TotalMinutes * DurationSafetyFactor / StaggerRoundingMinutes) * StaggerRoundingMinutes
                : 0;
            minutes += Math.Max(gap, estimated);
        }

        return times;
    }

    public static CronDescription Describe(string? cron)
    {
        if (!IsValid(cron))
        {
            return new CronDescription(CronPatternKind.Invalid, cron);
        }

        var expression = cron.Trim();
        var custom = new CronDescription(CronPatternKind.Custom, expression);
        var parts = expression.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 6 || parts[0] != "0" || parts[4] != "*" || (parts.Length > 6 && parts[6] != "*"))
        {
            return custom;
        }

        var (minuteField, hourField, dayOfMonth, dayOfWeek) = (parts[1], parts[2], parts[3], parts[5]);
        if (!TryParseInt(minuteField, out var minute))
        {
            return custom;
        }

        if (TryParseInt(hourField, out var hour))
        {
            return DescribeFixedTime(expression, hour, minute, dayOfMonth, dayOfWeek) ?? custom;
        }

        if (TryParseHourInterval(hourField, out var interval) && dayOfMonth is "*" or "?" && dayOfWeek is "*" or "?")
        {
            return new CronDescription(CronPatternKind.HourlyInterval, expression) { Minute = minute, IntervalHours = interval };
        }

        return custom;
    }

    private static CronDescription? DescribeFixedTime(string expression, int hour, int minute, string dayOfMonth, string dayOfWeek)
    {
        if ((dayOfMonth == "?" && dayOfWeek == "*") || (dayOfMonth == "*" && dayOfWeek == "?"))
        {
            return new CronDescription(CronPatternKind.Daily, expression) { Hour = hour, Minute = minute };
        }

        if (dayOfMonth == "?" && dayOfWeek != "*")
        {
            if (dayOfWeek.Equals("MON-FRI", StringComparison.OrdinalIgnoreCase) || dayOfWeek == "2-6")
            {
                return new CronDescription(CronPatternKind.Weekdays, expression) { Hour = hour, Minute = minute };
            }

            return TryParseDays(dayOfWeek, out var days)
                ? new CronDescription(CronPatternKind.Weekly, expression) { Hour = hour, Minute = minute, DaysOfWeek = days }
                : null;
        }

        if (TryParseInt(dayOfMonth, out var day) && dayOfWeek == "?")
        {
            return new CronDescription(CronPatternKind.Monthly, expression) { Hour = hour, Minute = minute, DayOfMonth = day };
        }

        return null;
    }

    private static bool TryParseDays(string field, out IReadOnlyList<DayOfWeek> days)
    {
        var result = new List<DayOfWeek>();
        foreach (var part in field.Split(','))
        {
            if (_dayAbbreviations.TryGetValue(part, out var named))
            {
                result.Add(named);
            }
            else if (TryParseInt(part, out var number) && number is >= 1 and <= 7)
            {
                result.Add((DayOfWeek)(number - 1));
            }
            else
            {
                days = [];
                return false;
            }
        }

        days = result;
        return true;
    }

    private static bool TryParseHourInterval(string field, out int interval)
    {
        interval = 0;
        var prefix = field.StartsWith("0/", StringComparison.Ordinal) || field.StartsWith("*/", StringComparison.Ordinal);
        return prefix && TryParseInt(field[2..], out interval) && interval > 0;
    }

    private static bool TryParseInt(string value, out int result)
        => int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out result);

    private static bool IsUtcId(string id)
        => id.Equals("UTC", StringComparison.OrdinalIgnoreCase) || id.Equals("Etc/UTC", StringComparison.OrdinalIgnoreCase);
}
