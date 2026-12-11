using Laganor.Core.Backup;
using Laganor.Core.Engines;
using Laganor.Core.Preflight;

namespace Laganor.Core.Notifications;

public static class NotificationEventKinds
{
    public const string BackupSucceeded = "backup.succeeded";
    public const string BackupPartial = "backup.completed-with-errors";
    public const string BackupFailed = "backup.failed";
    public const string BackupMissed = "backup.missed";
    public const string BackupOverdue = "backup.overdue";
    public const string RestoreSucceeded = "restore.succeeded";
    public const string RestorePartial = "restore.completed-with-errors";
    public const string RestoreFailed = "restore.failed";
    public const string Test = "test";

    public static IReadOnlyList<string> Subscribable { get; } =
        [BackupFailed, BackupPartial, BackupMissed, BackupOverdue, BackupSucceeded, RestoreFailed, RestorePartial, RestoreSucceeded];

    public static IReadOnlyList<string> SubscribedByDefault { get; } = [BackupFailed, BackupPartial, BackupMissed, BackupOverdue, RestoreFailed, RestorePartial];
}

public enum NotificationSeverity
{
    Information,
    Warning,
    Critical,
}

public static class NotificationOutcomes
{
    public const string Succeeded = "succeeded";
    public const string Partial = "partial";
    public const string Failed = "failed";
    public const string Skipped = "skipped";
}

public sealed record NotificationUnit(string Name, string Outcome)
{
    public string? BackupKind { get; init; }

    public long? SizeBytes { get; init; }

    public string? FailureCode { get; init; }
}

public sealed record NotificationEvent(string Kind, NotificationSeverity Severity, DateTimeOffset OccurredUtc)
{
    public string? SourceId { get; init; }

    public string? SourceName { get; init; }

    public string? EngineId { get; init; }

    public string? JobName { get; init; }

    public string? Trigger { get; init; }

    public string? StartedBy { get; init; }

    public DateTimeOffset? StartedUtc { get; init; }

    public TimeSpan? Duration { get; init; }

    public long? SizeBytes { get; init; }

    public string? Database { get; init; }

    public string? DestinationDatabase { get; init; }

    public string? DestinationSource { get; init; }

    public string? FailureCode { get; init; }

    public DateTimeOffset? ScheduledUtc { get; init; }

    public DateTimeOffset? LastSuccessUtc { get; init; }

    public TimeSpan? Threshold { get; init; }

    public IReadOnlyList<NotificationUnit> Units { get; init; } = [];
}

public static class BackupRunEvents
{
    public static NotificationEvent? From(BackupRunReport report)
    {
        ArgumentNullException.ThrowIfNull(report);
        if (report.Cancelled || report.Failure == BackupRunFailure.RunAlreadyInProgress)
        {
            return null;
        }

        var failed = report.Failure is not null || report.NothingStored;
        var kind = failed
            ? NotificationEventKinds.BackupFailed
            : report.AnyFailed || report.RetentionErrorCode is not null ? NotificationEventKinds.BackupPartial : NotificationEventKinds.BackupSucceeded;
        var finished = report.FinishedUtc ?? report.StartedUtc;
        return new NotificationEvent(kind, SeverityOf(kind), finished)
        {
            SourceId = report.ServerId,
            SourceName = string.IsNullOrWhiteSpace(report.ServerName) ? report.ServerId : report.ServerName,
            EngineId = report.EngineId,
            JobName = report.JobName,
            Trigger = report.Trigger.ToString().ToLowerInvariant(),
            StartedBy = report.StartedBy,
            StartedUtc = report.StartedUtc,
            Duration = finished - report.StartedUtc,
            SizeBytes = report.Results.Where(r => r.Status is not (BackupStatus.Failed or BackupStatus.Skipped)).Sum(r => r.SizeBytes),
            FailureCode = CodeOf(report.Failure) ?? RetentionOnly(report),
            Units =
            [
                .. report.Results.Select(r => new NotificationUnit(r.Database, OutcomeOf(r.Status))
                {
                    BackupKind = r.BackupKind,
                    SizeBytes = r.Status is BackupStatus.Failed or BackupStatus.Skipped ? null : r.SizeBytes,
                    FailureCode = r.Status == BackupStatus.Success ? null : r.ErrorCode ?? r.Copies.FirstOrDefault(c => c.ErrorCode is not null)?.ErrorCode,
                }),
            ],
        };
    }

    public static NotificationSeverity SeverityOf(string kind) => kind switch
    {
        NotificationEventKinds.BackupFailed or NotificationEventKinds.RestoreFailed or NotificationEventKinds.BackupOverdue => NotificationSeverity.Critical,
        NotificationEventKinds.BackupPartial or NotificationEventKinds.RestorePartial or NotificationEventKinds.BackupMissed => NotificationSeverity.Warning,
        _ => NotificationSeverity.Information,
    };

    public static string? CodeOf(BackupRunFailure? failure) => failure switch
    {
        BackupRunFailure.ConnectionFailed => PreflightFindings.ConnectionFailed,
        BackupRunFailure.NoStorageTarget => BackupErrorCodes.NoStorageTarget,
        BackupRunFailure.DirectWriteUnavailable => BackupErrorCodes.DirectWriteUnavailable,
        BackupRunFailure.UnknownEngine => PreflightFindings.UnknownEngine,
        BackupRunFailure.BackupMethodUnsupported => EngineErrorCodes.CapabilityNotSupported,
        BackupRunFailure.NothingSelected => BackupErrorCodes.NothingSelected,
        BackupRunFailure.SecretUnavailable => BackupErrorCodes.SecretUnavailable,
        _ => null,
    };

    private static string? RetentionOnly(BackupRunReport report)
        => report.Failure is null && !report.Results.Any(r => r.Status is not (BackupStatus.Success or BackupStatus.Skipped)) ? report.RetentionErrorCode : null;

    private static string OutcomeOf(BackupStatus status) => status switch
    {
        BackupStatus.Success => NotificationOutcomes.Succeeded,
        BackupStatus.Partial => NotificationOutcomes.Partial,
        BackupStatus.Skipped => NotificationOutcomes.Skipped,
        _ => NotificationOutcomes.Failed,
    };
}
