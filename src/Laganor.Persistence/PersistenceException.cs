namespace Laganor.Persistence;

public static class PersistenceErrors
{
    public const string Unspecified = "persistence.failed";
    public const string DatabaseNewerThanCode = "persistence.database-newer-than-code";
    public const string DatabaseNotInitialized = "persistence.database-not-initialized";
    public const string DatabaseBusy = "persistence.database-busy";
    public const string ValidationFailed = "persistence.validation-failed";
    public const string NotFound = "persistence.not-found";
    public const string AlreadyExists = "persistence.already-exists";
    public const string DuplicateName = "persistence.duplicate-name";
    public const string ConcurrencyConflict = "persistence.concurrency-conflict";
    public const string SettingsSchemaUnsupported = "persistence.settings-schema-unsupported";
    public const string SettingsDocumentInvalid = "persistence.settings-document-invalid";
    public const string AuditRecordImmutable = "persistence.audit-record-immutable";
    public const string ImportTargetNotEmpty = "persistence.import-target-not-empty";
    public const string ImportDocumentInvalid = "persistence.import-document-invalid";
    public const string ImportVersionUnsupported = "persistence.import-version-unsupported";
}

public class PersistenceException : Exception
{
    public PersistenceException()
    {
    }

    public PersistenceException(string message)
        : base(message)
    {
    }

    public PersistenceException(string message, Exception innerException)
        : base(message, innerException)
    {
    }

    public PersistenceException(string code, string message, Exception? innerException = null)
        : base(message, innerException)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(code);
        Code = code;
    }

    public string Code { get; } = PersistenceErrors.Unspecified;
}

public sealed record ValidationError(string Field, string Code);

public static class ValidationCodes
{
    public const string Required = "persistence.value-required";
    public const string TooLong = "persistence.value-too-long";
    public const string OutOfRange = "persistence.value-out-of-range";
    public const string InvalidFormat = "persistence.value-invalid-format";
    public const string TooMany = "persistence.too-many-values";
    public const string Duplicate = "persistence.value-duplicate";
    public const string SecretValueNotAllowed = "persistence.secret-value-not-allowed";
    public const string Immutable = "persistence.value-immutable";
}

public sealed class PersistenceValidationException : PersistenceException
{
    public PersistenceValidationException()
        : this([])
    {
    }

    public PersistenceValidationException(string message)
        : base(PersistenceErrors.ValidationFailed, message)
    {
        Errors = [];
    }

    public PersistenceValidationException(string message, Exception innerException)
        : base(PersistenceErrors.ValidationFailed, message, innerException)
    {
        Errors = [];
    }

    public PersistenceValidationException(IReadOnlyList<ValidationError> errors)
        : base(PersistenceErrors.ValidationFailed, Describe(errors))
    {
        Errors = errors;
    }

    public IReadOnlyList<ValidationError> Errors { get; }

    private static string Describe(IReadOnlyList<ValidationError> errors)
        => errors.Count == 0
            ? "The value is not valid."
            : $"The value is not valid: {string.Join(", ", errors.Select(e => $"{e.Field} ({e.Code})"))}.";
}
