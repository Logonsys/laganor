using Laganor.Core.Scheduling;

namespace Laganor.Core.Configuration;

public sealed class ScheduleOptions
{
    public const int DefaultMaxConcurrentRuns = 4;
    public const int DefaultMaxConcurrentRunsPerSource = 2;
    public const int MaxConcurrencyLimit = 64;

    public bool Enabled { get; set; } = true;

    public string Cron { get; set; } = ScheduleHelper.DefaultCron;

    public string TimeZone { get; set; } = ScheduleHelper.DefaultTimeZoneId;

    public int MaxConcurrentRuns { get; set; } = DefaultMaxConcurrentRuns;

    public int MaxConcurrentRunsPerSource { get; set; } = DefaultMaxConcurrentRunsPerSource;
}
