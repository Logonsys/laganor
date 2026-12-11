namespace Laganor.Core.Backup;

public enum BackupStatus
{
    Success,
    Failed,
    Partial,
    Skipped,
}

public enum BackupCopyStatus
{
    Committed,
    Failed,
}

public static class BackupErrorCodes
{
    public const string NoStorageTarget = "core.no-storage-target";
    public const string DirectWriteUnavailable = "core.direct-write-unavailable";
    public const string CopyFailed = "core.copy-failed";
    public const string Cancelled = "core.cancelled";
    public const string NothingSelected = "core.nothing-selected";
    public const string RetentionFailed = "core.retention-failed";
    public const string StopAfterReached = "core.stop-after-reached";
    public const string KindNotEligible = "core.kind-not-eligible";
    public const string SecretUnavailable = "core.secret-unavailable";
}

public sealed record BackupResult
{
    public required string Database { get; init; }

    public BackupStatus Status { get; init; }

    public string? BackupPath { get; init; }

    public string? EncryptedPath { get; init; }

    public string? PlainSha256 { get; init; }

    public string? StorageObjectId { get; init; }

    public string? StorageObjectName { get; init; }

    public long SizeBytes { get; init; }

    public TimeSpan Duration { get; init; }

    public BackupPhase? FailedPhase { get; init; }

    public string? ErrorCode { get; init; }

    public string? ErrorDetail { get; init; }

    public string? ArtifactId { get; init; }

    public string BackupKind { get; init; } = Catalog.ArtifactNames.FullBackup;

    public int Attempts { get; init; } = 1;

    public string? ChainCode { get; init; }

    public IReadOnlyList<BackupCopyResult> Copies { get; init; } = [];
}

public sealed record BackupCopyResult(string TargetId, BackupCopyStatus Status)
{
    public string? DataObjectKey { get; init; }

    public string? ManifestKey { get; init; }

    public long CiphertextSize { get; init; }

    public string? CiphertextSha256 { get; init; }

    public int Attempts { get; init; }

    public string? ErrorCode { get; init; }

    public string? ErrorDetail { get; init; }
}
