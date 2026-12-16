using Laganor.Core.Engines;
using Laganor.Core.Scheduling;
using Laganor.Core.Storage;

namespace Laganor.Core.Jobs;

public enum ScheduleRepeat
{
    OnDays,
    EveryHours,
    EveryMinutes,
    Cron,
}

public enum JobScopeMode
{
    All,
    Eligible,
    Chosen,
}

public sealed class JobSchedule
{
    public const int MaxIntervalHours = 23;
    public const int MaxIntervalMinutes = 720;
    public const int MaxCronLength = 128;
    public const int MaxTimes = 24;

    public static IReadOnlyList<DayOfWeek> EveryDay { get; } =
    [
        DayOfWeek.Monday, DayOfWeek.Tuesday, DayOfWeek.Wednesday, DayOfWeek.Thursday, DayOfWeek.Friday, DayOfWeek.Saturday, DayOfWeek.Sunday,
    ];

    public ScheduleRepeat Repeat { get; set; } = ScheduleRepeat.OnDays;

    public List<DayOfWeek> Days { get; set; } = [.. EveryDay];

    public TimeOnly At { get; set; } = new(3, 0);

    public List<TimeOnly> Times { get; set; } = [];

    public int Interval { get; set; } = 1;

    public string? Cron { get; set; }

    public static JobSchedule FromCron(string cron) => new() { Repeat = ScheduleRepeat.Cron, Cron = cron.Trim() };

    public JobSchedule Clone() => new()
    {
        Repeat = Repeat,
        Days = [.. Days],
        At = At,
        Times = [.. Times],
        Interval = Interval,
        Cron = Cron,
    };

    [System.Text.Json.Serialization.JsonIgnore]
    public IReadOnlyList<TimeOnly> DailyTimes => Times.Count > 0 ? [.. Times.Distinct().Order()] : [At];

    [System.Text.Json.Serialization.JsonIgnore]
    public TimeSpan Step => Repeat switch
    {
        ScheduleRepeat.EveryHours => TimeSpan.FromHours(Interval),
        ScheduleRepeat.EveryMinutes => TimeSpan.FromMinutes(Interval),
        _ => TimeSpan.FromDays(1) / DailyTimes.Count,
    };

    public IEnumerable<string> Validate()
    {
        switch (Repeat)
        {
            case ScheduleRepeat.Cron:
                if (!ScheduleHelper.IsValid(Cron) || Cron.Length > MaxCronLength)
                {
                    yield return "cron";
                }

                yield break;
            case ScheduleRepeat.EveryHours when Interval is < 1 or > MaxIntervalHours:
            case ScheduleRepeat.EveryMinutes when Interval is < 1 or > MaxIntervalMinutes:
                yield return "interval";
                break;
            case ScheduleRepeat.OnDays when Times.Count > MaxTimes || Times.Distinct().Count() != Times.Count:
                yield return "times";
                break;
            case ScheduleRepeat.EveryHours or ScheduleRepeat.EveryMinutes when Times.Count > 0:
                yield return "times";
                break;
            case ScheduleRepeat.OnDays:
            case ScheduleRepeat.EveryHours:
            case ScheduleRepeat.EveryMinutes:
                break;
            default:
                yield return "repeat";
                yield break;
        }

        if (Days is null || Days.Count == 0 || Days.Count > 7 || Days.Distinct().Count() != Days.Count || !Days.All(Enum.IsDefined))
        {
            yield return "days";
        }
    }
}

public sealed class JobScope
{
    public const int MaxDatabases = 1000;

    public JobScopeMode Mode { get; set; } = JobScopeMode.All;

    public List<string> Databases { get; set; } = [];

    public JobScope Clone() => new() { Mode = Mode, Databases = [.. Databases] };
}

public sealed class JobRules
{
    public bool OnlyInWindow { get; set; }

    public bool VerifyAfterBackup { get; set; } = true;

    public bool FullWhenChainBroken { get; set; } = true;

    public bool RunMissedStart { get; set; }

    public bool? CopyOnly { get; set; }

    public JobRules Clone() => (JobRules)MemberwiseClone();
}

public sealed class JobRetry
{
    public const int MaxAttempts = 10;
    public static readonly TimeSpan MaxDelay = TimeSpan.FromHours(6);

    public int Attempts { get; set; }

    public TimeSpan Delay { get; set; }

    public static JobRetry None => new();

    public JobRetry Clone() => (JobRetry)MemberwiseClone();
}

public sealed class JobTarget
{
    public string TargetId { get; set; } = "";

    public bool Enabled { get; set; } = true;

    public StorageRetentionPolicy? Retention { get; set; }

    public JobTarget Clone() => new() { TargetId = TargetId, Enabled = Enabled, Retention = Retention?.Clone() };
}

public sealed class BackupJob
{
    public const int MaxIdLength = 32;
    public const int MaxNameLength = 128;
    public const int MaxParallelism = 16;
    public const int MaxTargets = 32;
    public const string DefaultFullJobId = "full";
    public const string DefaultFullJobName = "Full backup";
    public static readonly TimeSpan MaxStopAfter = TimeSpan.FromDays(7);
    public static readonly TimeSpan MaxAlertAfter = TimeSpan.FromDays(366);

    public string Id { get; set; } = "";

    public string Name { get; set; } = "";

    public BackupKind Kind { get; set; } = BackupKind.Full;

    public BackupUnit Unit { get; set; } = BackupUnit.Database;

    public bool Enabled { get; set; } = true;

    public JobSchedule Schedule { get; set; } = new();

    public JobScope Scope { get; set; } = new();

    public int Parallelism { get; set; } = 1;

    public JobRules Rules { get; set; } = new();

    public JobRetry Retry { get; set; } = new();

    public TimeSpan? StopAfter { get; set; }

    public TimeSpan? AlertAfter { get; set; }

    public List<JobTarget> Targets { get; set; } = [];

    [System.Text.Json.Serialization.JsonIgnore]
    public string DisplayName => string.IsNullOrWhiteSpace(Name) ? Id : Name;

    public static bool IsValidId(string? id) => id is { Length: > 0 and <= MaxIdLength } && Configuration.ServerProfile.IsValidId(id);

    public static bool IsJobKind(BackupKind kind) => kind is BackupKind.Full or BackupKind.Differential or BackupKind.Log;

    public static bool IsJobUnit(BackupUnit unit) => unit is BackupUnit.Database or BackupUnit.Instance;

    public static BackupJob ImplicitFull(string? cron) => new()
    {
        Id = DefaultFullJobId,
        Name = DefaultFullJobName,
        Kind = BackupKind.Full,
        Schedule = JobSchedule.FromCron(ScheduleHelper.NormalizeCron(cron)),
    };

    public BackupJob Clone() => new()
    {
        Id = Id,
        Name = Name,
        Kind = Kind,
        Unit = Unit,
        Enabled = Enabled,
        Schedule = Schedule.Clone(),
        Scope = Scope.Clone(),
        Parallelism = Parallelism,
        Rules = Rules.Clone(),
        Retry = Retry.Clone(),
        StopAfter = StopAfter,
        AlertAfter = AlertAfter,
        Targets = [.. Targets.Select(t => t.Clone())],
    };

    public JobTarget? TargetFor(string targetId) => Targets.FirstOrDefault(t => string.Equals(t.TargetId, targetId, StringComparison.Ordinal));
}

public sealed class BackupWindow
{
    public List<DayOfWeek> Days { get; set; } = [.. JobSchedule.EveryDay];

    public TimeOnly From { get; set; } = new(22, 0);

    public TimeOnly To { get; set; } = new(6, 0);

    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsValid => Days is { Count: > 0 and <= 7 } && Days.Distinct().Count() == Days.Count && Days.All(Enum.IsDefined) && From != To;

    public BackupWindow Clone() => new() { Days = [.. Days], From = From, To = To };

    public bool Contains(DateTimeOffset instant, TimeZoneInfo zone)
    {
        ArgumentNullException.ThrowIfNull(zone);
        if (!IsValid)
        {
            return false;
        }

        var local = TimeZoneInfo.ConvertTime(instant, zone);
        var time = TimeOnly.FromDateTime(local.DateTime);
        if (From < To)
        {
            return Days.Contains(local.DayOfWeek) && time >= From && time < To;
        }

        return (Days.Contains(local.DayOfWeek) && time >= From)
               || (Days.Contains(local.AddDays(-1).DayOfWeek) && time < To);
    }

    public IReadOnlyList<TimeRange> Spans(DateTimeOffset fromUtc, DateTimeOffset toUtc, TimeZoneInfo zone)
    {
        ArgumentNullException.ThrowIfNull(zone);
        var spans = new List<TimeRange>();
        if (!IsValid)
        {
            return spans;
        }

        var firstDay = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(fromUtc, zone).DateTime).AddDays(-1);
        var lastDay = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(toUtc, zone).DateTime);
        for (var day = firstDay; day <= lastDay; day = day.AddDays(1))
        {
            if (!Days.Contains(day.DayOfWeek))
            {
                continue;
            }

            var start = LocalTime.ToUtc(day.ToDateTime(From), zone, earliest: true);
            var end = LocalTime.ToUtc((From < To ? day : day.AddDays(1)).ToDateTime(To), zone, earliest: true);
            var clippedStart = start < fromUtc ? fromUtc : start;
            var clippedEnd = end > toUtc ? toUtc : end;
            if (clippedEnd > clippedStart)
            {
                spans.Add(new TimeRange(clippedStart, clippedEnd));
            }
        }

        return Merge(spans);
    }

    public DateTimeOffset? ClosesAfter(DateTimeOffset instant, TimeZoneInfo zone)
    {
        ArgumentNullException.ThrowIfNull(zone);
        foreach (var span in Spans(instant.AddDays(-2), instant.AddDays(8), zone))
        {
            if (span.Start <= instant && span.End > instant)
            {
                return span.End;
            }
        }

        return null;
    }

    private static List<TimeRange> Merge(List<TimeRange> spans)
    {
        var merged = new List<TimeRange>();
        foreach (var span in spans.OrderBy(s => s.Start))
        {
            if (merged.Count > 0 && merged[^1].End >= span.Start)
            {
                var last = merged[^1];
                merged[^1] = last with { End = span.End > last.End ? span.End : last.End };
            }
            else
            {
                merged.Add(span);
            }
        }

        return merged;
    }
}

public sealed record TimeRange(DateTimeOffset Start, DateTimeOffset End)
{
    public TimeSpan Length => End - Start;

    public bool Overlaps(TimeRange other)
    {
        ArgumentNullException.ThrowIfNull(other);
        return Start < other.End && other.Start < End;
    }
}

public sealed class RecoveryObjective
{
    public const int MaxMinutes = 525_600;

    public int? MaxDataLossMinutes { get; set; }

    public int? MaxDowntimeMinutes { get; set; }

    public RecoveryObjective Clone() => (RecoveryObjective)MemberwiseClone();
}
