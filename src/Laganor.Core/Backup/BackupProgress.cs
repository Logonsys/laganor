namespace Laganor.Core.Backup;

public enum BackupPhase
{
    Discovering,
    Queued,
    BackingUp,
    Verifying,
    Compressing,
    Hashing,
    Encrypting,
    Uploading,
    Done,
    Failed,
    Retention,
    Finished,
}

public enum BackupProgressCode
{
    None,
    RunAlreadyInProgress,
    ConnectionFailed,
    UnknownEngine,
    BackupMethodUnsupported,
    NoStorageTarget,
    NothingSelected,
    DatabaseFailed,
    DatabaseSkipped,
    CopyFailed,
    Completed,
    CompletedWithErrors,
    Cancelled,
    Retrying,
    ChainBroken,
    StopAfterReached,
    SecretUnavailable,
}

public sealed record BackupProgress(
    BackupPhase Phase,
    string Database = "",
    int Index = 0,
    int Total = 0,
    long SizeBytes = 0)
{
    public string ServerId { get; init; } = "";

    public string ServerName { get; init; } = "";

    public long TransferredBytes { get; init; }

    public int? Percent { get; init; }

    public BackupProgressCode Code { get; init; } = BackupProgressCode.None;

    public string? Detail { get; init; }

    public string? TargetId { get; init; }

    public string? JobId { get; init; }

    public string? JobName { get; init; }

    public string? Kind { get; init; }

    public int Attempt { get; init; }
}
