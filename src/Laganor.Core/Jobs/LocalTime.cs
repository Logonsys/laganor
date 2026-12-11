namespace Laganor.Core.Jobs;

public static class LocalTime
{
    private static readonly TimeSpan _probeBeforeGap = TimeSpan.FromHours(6);

    public static DateTimeOffset ToUtc(DateTime local, TimeZoneInfo zone, bool earliest)
    {
        ArgumentNullException.ThrowIfNull(zone);
        var instants = Instants(local, zone);
        return earliest ? instants[0] : instants[^1];
    }

    public static IReadOnlyList<DateTimeOffset> Instants(DateTime local, TimeZoneInfo zone)
    {
        ArgumentNullException.ThrowIfNull(zone);
        var unspecified = DateTime.SpecifyKind(local, DateTimeKind.Unspecified);
        if (zone.IsInvalidTime(unspecified))
        {
            var offsetBefore = zone.GetUtcOffset(unspecified - _probeBeforeGap);
            return [new DateTimeOffset(DateTime.SpecifyKind(unspecified - offsetBefore, DateTimeKind.Utc))];
        }

        if (zone.IsAmbiguousTime(unspecified))
        {
            return
            [
                .. zone.GetAmbiguousTimeOffsets(unspecified)
                    .Select(offset => new DateTimeOffset(DateTime.SpecifyKind(unspecified - offset, DateTimeKind.Utc)))
                    .Distinct()
                    .Order(),
            ];
        }

        return [new DateTimeOffset(DateTime.SpecifyKind(unspecified - zone.GetUtcOffset(unspecified), DateTimeKind.Utc))];
    }

    public static DateTime ToLocal(DateTimeOffset instant, TimeZoneInfo zone)
    {
        ArgumentNullException.ThrowIfNull(zone);
        return TimeZoneInfo.ConvertTime(instant, zone).DateTime;
    }

    public static DateTimeOffset StartOfWeek(DateTimeOffset instant, TimeZoneInfo zone)
    {
        ArgumentNullException.ThrowIfNull(zone);
        var day = DateOnly.FromDateTime(ToLocal(instant, zone));
        var monday = day.AddDays(-(((int)day.DayOfWeek + 6) % 7));
        return ToUtc(monday.ToDateTime(TimeOnly.MinValue), zone, earliest: true);
    }
}
