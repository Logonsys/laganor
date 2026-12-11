namespace Laganor.Core.Backup;

public enum RunTrigger
{
    Manual,
    Scheduled,
    Missed,
}

public enum BackupRunFailure
{
    RunAlreadyInProgress,
    ConnectionFailed,
    UnknownEngine,
    BackupMethodUnsupported,
    NoStorageTarget,
    NothingSelected,
    SecretUnavailable,
    DirectWriteUnavailable,
}

public sealed record BackupRunReport(DateTimeOffset StartedUtc, IReadOnlyList<BackupResult> Results)
{
    public string ServerId { get; init; } = "";

    public string ServerName { get; init; } = "";

    public string EngineId { get; init; } = "";

    public DateTimeOffset? FinishedUtc { get; init; }

    public bool Cancelled { get; init; }

    public RunTrigger Trigger { get; init; } = RunTrigger.Manual;

    public BackupRunFailure? Failure { get; init; }

    public string? FailureDetail { get; init; }

    public string? StartedBy { get; init; }

    public string? RetentionErrorCode { get; init; }

    public string? JobId { get; init; }

    public string? JobName { get; init; }

    public string? JobKind { get; init; }

    public string? StopReason { get; init; }

    public bool AnyFailed => Failure is not null || Results.Any(r => r.Status is BackupStatus.Failed or BackupStatus.Partial);

    public int SuccessCount => Results.Count(r => r.Status == BackupStatus.Success);

    public int FailedCount => Results.Count(r => r.Status == BackupStatus.Failed);

    public int PartialCount => Results.Count(r => r.Status == BackupStatus.Partial);

    public int SkippedCount => Results.Count(r => r.Status == BackupStatus.Skipped);

    public bool NothingStored => Results.Count > 0 && Results.All(r => r.Status == BackupStatus.Failed);
}
