namespace Laganor.Core.Restore;

public static class RestoreFailures
{
    public const string DownloadFailed = "core.download-failed";
    public const string DecryptionFailed = "core.decryption-failed";
    public const string DecryptionWrongKey = "core.decryption-wrong-key";
    public const string DecryptionUnknownKey = "core.decryption-unknown-key";
    public const string BackupCorrupted = "core.backup-corrupted";
    public const string BackupTruncated = "core.backup-truncated";
    public const string BackupFormatUnsupported = "core.backup-format-unsupported";
    public const string VerificationFailed = "core.verification-failed";
    public const string RestoreFailed = "core.restore-failed";
    public const string TargetDatabaseExists = "core.target-database-exists";
    public const string UnknownEngine = "core.unknown-engine";
    public const string ArtifactNotSupported = "core.artifact-not-supported";
    public const string ArtifactNotFound = "core.artifact-not-found";
    public const string NoCopyAvailable = "core.no-copy-available";
    public const string HashMismatch = "core.hash-mismatch";
    public const string ChainInvalid = "core.chain-invalid";
    public const string Cancelled = "core.restore-cancelled";
}

public sealed class RestoreException : Exception
{
    public RestoreException()
    {
    }

    public RestoreException(string message)
        : base(message)
    {
    }

    public RestoreException(string message, Exception innerException)
        : base(message, innerException)
    {
    }

    public RestoreException(string failure, string message, Exception? innerException = null)
        : base(message, innerException)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(failure);
        Failure = failure;
    }

    public string Failure { get; } = RestoreFailures.RestoreFailed;

    public IReadOnlyList<RestoreCopyAttempt> Attempts { get; init; } = [];

    public RestoreTargetCondition? Condition { get; init; }
}
