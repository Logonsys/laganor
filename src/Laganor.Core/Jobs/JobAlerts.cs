namespace Laganor.Core.Jobs;

public sealed record JobAlert(string Code, DateTimeOffset SinceUtc, TimeSpan Threshold);

public sealed record JobMissedStart(string Code, DateTimeOffset ScheduledUtc);

public static class JobAlerts
{
    public const string NoRecentSuccess = "job.no-recent-success";
    public const string StartTooLate = "job.start-too-late";
    public const string PreviousRunRunning = "job.previous-run-running";

    public static JobAlert? Evaluate(BackupJob job, DateTimeOffset? lastSuccessUtc, DateTimeOffset jobCreatedUtc, DateTimeOffset nowUtc, bool sourceEnabled = true)
    {
        ArgumentNullException.ThrowIfNull(job);
        if (!job.Enabled || !sourceEnabled || job.AlertAfter is not { } threshold || threshold <= TimeSpan.Zero)
        {
            return null;
        }

        var since = lastSuccessUtc is { } success && success > jobCreatedUtc ? success : jobCreatedUtc;
        return nowUtc - since > threshold ? new JobAlert(NoRecentSuccess, lastSuccessUtc ?? jobCreatedUtc, threshold) : null;
    }

    public static JobMissedStart? MissedStart(BackupJob job, DateTimeOffset? lastSkippedUtc, string? skipReason, DateTimeOffset? lastSuccessStartedUtc, bool sourceEnabled = true)
    {
        ArgumentNullException.ThrowIfNull(job);
        if (!job.Enabled || !sourceEnabled || lastSkippedUtc is not { } skipped || string.IsNullOrEmpty(skipReason))
        {
            return null;
        }

        return lastSuccessStartedUtc is { } success && success >= skipped ? null : new JobMissedStart(skipReason, skipped);
    }
}
