namespace Laganor.Core.Scheduling;

public enum CronPatternKind
{
    Invalid,
    Custom,
    Daily,
    Weekdays,
    Weekly,
    Monthly,
    HourlyInterval,
}

public sealed record CronDescription(CronPatternKind Kind, string? Expression)
{
    public int? Hour { get; init; }

    public int? Minute { get; init; }

    public IReadOnlyList<DayOfWeek> DaysOfWeek { get; init; } = [];

    public int? DayOfMonth { get; init; }

    public int? IntervalHours { get; init; }
}
