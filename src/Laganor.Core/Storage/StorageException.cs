namespace Laganor.Core.Storage;

public enum StorageErrorKind
{
    Transient,
    Permanent,
    Authentication,
    NotFound,
    ImmutableRefused,
}

public static class StorageErrorCodes
{
    public const string Unspecified = "storage.failed";
    public const string InvalidKey = "storage.invalid-key";
    public const string NotFound = "storage.not-found";
    public const string Unavailable = "storage.unavailable";
    public const string AccessDenied = "storage.access-denied";
    public const string AuthenticationFailed = "storage.authentication-failed";
    public const string ObjectImmutable = "storage.object-immutable";
    public const string ObjectTooLarge = "storage.object-too-large";
    public const string IntegrityMismatch = "storage.integrity-mismatch";
    public const string RangeNotSupported = "storage.range-not-supported";
    public const string InvalidSettings = "storage.invalid-settings";
    public const string SettingRequired = "storage.setting-required";
    public const string SettingInvalid = "storage.setting-invalid";
    public const string SecretValueNotAllowed = "storage.secret-value-not-allowed";
    public const string SecretMissing = "storage.secret-missing";
    public const string UnknownProvider = "storage.unknown-provider";
    public const string TargetNotFound = "storage.target-not-found";
    public const string TargetDisabled = "storage.target-disabled";
    public const string ProbeFailed = "storage.probe-failed";
    public const string TargetDeleted = "storage.target-deleted";
}

public sealed class StorageException : Exception
{
    public StorageException()
    {
    }

    public StorageException(string message)
        : base(message)
    {
    }

    public StorageException(string message, Exception innerException)
        : base(message, innerException)
    {
    }

    public StorageException(
        StorageErrorKind kind,
        string code,
        string message,
        Exception? innerException = null,
        DateTimeOffset? retainUntilUtc = null)
        : base(message, innerException)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(code);
        Kind = kind;
        Code = code;
        RetainUntilUtc = retainUntilUtc;
    }

    public StorageErrorKind Kind { get; } = StorageErrorKind.Permanent;

    public string Code { get; } = StorageErrorCodes.Unspecified;

    public DateTimeOffset? RetainUntilUtc { get; }

    public bool IsTransient => Kind == StorageErrorKind.Transient;

    public static StorageException Classify(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        return exception switch
        {
            StorageException storage => storage,
            FileNotFoundException or DirectoryNotFoundException => new StorageException(
                StorageErrorKind.NotFound, StorageErrorCodes.NotFound, exception.Message, exception),
            UnauthorizedAccessException => new StorageException(
                StorageErrorKind.Authentication, StorageErrorCodes.AccessDenied, exception.Message, exception),
            IOException or TimeoutException or HttpRequestException or OperationCanceledException => new StorageException(
                StorageErrorKind.Transient, StorageErrorCodes.Unavailable, exception.Message, exception),
            _ => new StorageException(StorageErrorKind.Permanent, StorageErrorCodes.Unspecified, exception.Message, exception),
        };
    }
}
