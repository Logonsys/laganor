using System.Globalization;
using System.Resources;
using System.Text.Json.Serialization;
using Laganor.Core.Identity;
using Laganor.Persistence;
using Laganor.Persistence.Identity;

namespace Laganor.Server.Api;

public static class ApiCodes
{
    public const string ValidationFailed = "api.validation-failed";
    public const string RequestInvalid = "api.request-invalid";
    public const string RequestBodyInvalid = "api.request-body-invalid";
    public const string UnsupportedMediaType = "api.unsupported-media-type";
    public const string RequestTooLarge = "api.request-too-large";
    public const string NotFound = "api.not-found";
    public const string MethodNotAllowed = "api.method-not-allowed";
    public const string PreconditionRequired = "api.precondition-required";
    public const string PreconditionFailed = "api.precondition-failed";
    public const string PagingInvalid = "api.paging-invalid";
    public const string RateLimited = "api.rate-limited";
    public const string InternalError = "server.internal-error";
    public const string Unavailable = "server.unavailable";
    public const string SetupRequired = "server.setup-required";
    public const string AuthenticationRequired = "auth.authentication-required";
    public const string Forbidden = "auth.forbidden";
    public const string InvalidCredentials = "auth.invalid-credentials";
    public const string CsrfTokenInvalid = "auth.csrf-token-invalid";
    public const string CrossSiteRequest = "auth.cross-site-request";
    public const string CurrentPasswordInvalid = "auth.current-password-invalid";
    public const string SetupTokenInvalid = "setup.token-invalid";
    public const string AlreadyExists = "persistence.already-exists";
    public const string DuplicateName = "persistence.duplicate-name";
    public const string ImportTargetNotEmpty = "persistence.import-target-not-empty";
    public const string ImportDocumentInvalid = "persistence.import-document-invalid";
    public const string ImportVersionUnsupported = "persistence.import-version-unsupported";
    public const string ServerStopping = "server.stopping";
    public const string RunAlreadyRunning = "run.already-running";
    public const string OperationConflict = "operation.conflict";
    public const string OperationFinished = "operation.already-finished";
    public const string TargetHasCopies = "storage-target.has-copies";
    public const string NewestArtifactProtected = "catalog.newest-artifact-protected";
    public const string CopyImmutable = "catalog.copy-immutable";
    public const string ArtifactHeld = "catalog.artifact-held";
    public const string CopyDeleteFailed = "catalog.copy-delete-failed";
    public const string GlobalsRestoreUnsupported = "restore.globals-unsupported";
    public const string ArtifactNotRestorable = "restore.artifact-not-restorable";
    public const string StorageFailed = "storage.failed";
    public const string EngineFailed = "core.unspecified";
    public const string ConfirmationRequired = "api.confirmation-required";
    public const string SecretUnknown = "api.secret-unknown";
    public const string ValueNotAllowed = "api.value-not-allowed";
    public const string DiagnosticUnknown = "diagnostic.unknown";
    public const string SecondFactorAlreadyEnabled = "auth.second-factor-already-enabled";
    public const string SecondFactorNotEnabled = "auth.second-factor-not-enabled";
    public const string PasswordChangeRequired = "auth.password-change-required";
    public const string SecondFactorEnrolmentRequired = "auth.second-factor-enrolment-required";
    public const string ConsoleSignInDisabled = "identity.console-sign-in-disabled";
    public const string UserSignsInWithSso = "identity.user-signs-in-with-sso";
    public const string TokenLifetimeTooLong = "identity.token-lifetime-too-long";
    public const string TokenExpiryRequired = "identity.token-expiry-required";
    public const string TokenOwnerInvalid = "identity.token-owner-invalid";
    public const string KeyStillNeeded = "key.still-needed";

    public static IReadOnlyList<string> ProblemCodes { get; } =
    [
        ValidationFailed, RequestInvalid, RequestBodyInvalid, UnsupportedMediaType, RequestTooLarge, NotFound, MethodNotAllowed,
        PreconditionRequired, PreconditionFailed, PagingInvalid, RateLimited, InternalError, Unavailable, SetupRequired,
        AuthenticationRequired, Forbidden, InvalidCredentials, CsrfTokenInvalid, CrossSiteRequest, CurrentPasswordInvalid,
        SetupTokenInvalid, IdentityErrors.SetupAlreadyCompleted, IdentityErrors.UserNameTaken, IdentityErrors.LastAdministrator,
        IdentityErrors.TooManyTokens, AlreadyExists, DuplicateName, ImportTargetNotEmpty, ImportDocumentInvalid,
        ImportVersionUnsupported, ServerStopping, RunAlreadyRunning, OperationConflict, OperationFinished, TargetHasCopies,
        NewestArtifactProtected, CopyImmutable, ArtifactHeld, CopyDeleteFailed, GlobalsRestoreUnsupported, ArtifactNotRestorable, StorageFailed,
        EngineFailed, DiagnosticUnknown, SecondFactorAlreadyEnabled, SecondFactorNotEnabled, IdentityErrors.SetupAlreadyFinished,
        PasswordChangeRequired, SecondFactorEnrolmentRequired, ConsoleSignInDisabled, KeyStillNeeded,
        SetupEndpoints.StepsOpen, .. SourceDraftCodes.All, .. TargetDraftCodes.All, .. SourceCodes.All, .. JobCodes.ProblemCodes,
        Laganor.Core.Chains.ChainCodes.NoRestorePoint, .. RestoreApiCodes.ProblemCodes,
    ];

    public static IReadOnlyList<string> FieldCodes { get; } =
    [
        IdentityCodes.PasswordRequired, IdentityCodes.PasswordTooShort, IdentityCodes.PasswordTooLong,
        IdentityCodes.PasswordMatchesUserName, IdentityCodes.PasswordInvalidCharacters, IdentityCodes.UserNameInvalid,
        IdentityCodes.DisplayNameInvalid, ValidationCodes.Required, ValidationCodes.TooLong, ValidationCodes.OutOfRange,
        ValidationCodes.InvalidFormat, ValidationCodes.TooMany, ValidationCodes.Duplicate, ValidationCodes.SecretValueNotAllowed,
        ValidationCodes.Immutable, ConfirmationRequired, SecretUnknown, ValueNotAllowed, IdentityCodes.PasswordCompromised,
        IdentityCodes.SecondFactorCodeInvalid, Network.NetworkCodes.AddressNotLocal, Network.NetworkCodes.PortInUse,
        Network.NetworkCodes.ProxyRequired, Network.NetworkCodes.ValueLocked, Hosting.ServerErrors.ListenAddressInvalid,
        Hosting.ServerErrors.TlsNoneNotAllowed, Hosting.ServerErrors.TlsCertificateMissing, Hosting.ServerErrors.TlsCertificateInvalid,
        Hosting.ServerErrors.ProxyAddressInvalid, Hosting.ServerErrors.BootstrapValueInvalid, Hosting.ServerErrors.TlsModeInvalid,
        SourceCodes.StorageTargetUnknown, TokenLifetimeTooLong, TokenExpiryRequired, TokenOwnerInvalid, .. JobCodes.FieldCodes, .. RestoreApiCodes.FieldCodes,
        .. Laganor.Engines.SqlServer.SqlServerRestoreCodes.All,
    ];
}

public static class ApiText
{
    private static readonly ResourceManager _resources = new("Laganor.Server.Resources.ApiText", typeof(ApiText).Assembly);

    public static string Get(string code, CultureInfo? culture = null)
    {
        ArgumentNullException.ThrowIfNull(code);
        return _resources.GetString(code, culture ?? CultureInfo.CurrentUICulture)
               ?? _resources.GetString(ApiCodes.RequestInvalid, culture ?? CultureInfo.CurrentUICulture)
               ?? code;
    }

    public static string? Find(string code, CultureInfo? culture = null)
    {
        ArgumentNullException.ThrowIfNull(code);
        return _resources.GetString(code, culture ?? CultureInfo.CurrentUICulture);
    }

    public static bool Has(string code, CultureInfo culture)
    {
        ArgumentNullException.ThrowIfNull(code);
        ArgumentNullException.ThrowIfNull(culture);
        return _resources.GetResourceSet(culture, createIfNotExists: true, tryParents: false)?.GetString(code) is not null;
    }
}

public sealed record FieldError(
    [property: JsonPropertyName("field")] string Field,
    [property: JsonPropertyName("code")] string Code,
    [property: JsonPropertyName("message")] string Message);

public sealed class ApiException : Exception
{
    public ApiException()
    {
    }

    public ApiException(string message)
        : base(message)
    {
    }

    public ApiException(string message, Exception innerException)
        : base(message, innerException)
    {
    }

    public ApiException(int status, string code, IReadOnlyList<(string Field, string Code)>? errors = null)
        : base($"The request failed with {code}.")
    {
        Status = status;
        Code = code;
        Errors = errors ?? [];
    }

    public int Status { get; } = StatusCodes.Status400BadRequest;

    public string Code { get; } = ApiCodes.RequestInvalid;

    public IReadOnlyList<(string Field, string Code)> Errors { get; } = [];

    public IReadOnlyList<DiagnosticDto>? Diagnostics { get; init; }

    public DateTimeOffset? RetainUntilUtc { get; init; }

    public static ApiException Validation(string field, string code)
        => new(StatusCodes.Status400BadRequest, ApiCodes.ValidationFailed, [(field, code)]);
}

public static class ApiProblems
{
    public const string ContentType = "application/problem+json";

    public static ProblemBody Create(HttpContext context, int status, string code, IEnumerable<(string Field, string Code)>? errors = null)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(code);
        var fieldErrors = errors?.Select(e => new FieldError(e.Field, e.Code, DiagnosticText.Message(e.Code))).ToList();
        return new ProblemBody(
            "urn:laganor:problem:" + code,
            DiagnosticText.Message(code),
            status,
            code,
            context.TraceIdentifier,
            fieldErrors is { Count: > 0 } ? fieldErrors : null);
    }

    public static IResult Result(HttpContext context, int status, string code, IEnumerable<(string Field, string Code)>? errors = null)
        => Results.Json(Create(context, status, code, errors), ApiJson.Options, ContentType, status);

    public static Task WriteAsync(HttpContext context, int status, string code, IEnumerable<(string Field, string Code)>? errors = null)
        => WriteBodyAsync(context, Create(context, status, code, errors));

    public static Task WriteAsync(HttpContext context, ApiException exception)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(exception);
        return WriteBodyAsync(context, Create(context, exception.Status, exception.Code, exception.Errors) with
        {
            Diagnostics = exception.Diagnostics is { Count: > 0 } diagnostics ? diagnostics : null,
            RetainUntilUtc = exception.RetainUntilUtc,
        });
    }

    private static async Task WriteBodyAsync(HttpContext context, ProblemBody body)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (context.Response.HasStarted)
        {
            return;
        }

        context.Response.StatusCode = body.Status;
        context.Response.ContentType = ContentType;
        await context.Response.WriteAsJsonAsync(body, ApiJson.Options, ContentType, context.RequestAborted)
            .ConfigureAwait(false);
    }

    public static (int Status, string Code) Map(PersistenceException exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        return exception.Code switch
        {
            PersistenceErrors.ValidationFailed => (StatusCodes.Status400BadRequest, ApiCodes.ValidationFailed),
            PersistenceErrors.NotFound => (StatusCodes.Status404NotFound, ApiCodes.NotFound),
            PersistenceErrors.ConcurrencyConflict => (StatusCodes.Status412PreconditionFailed, ApiCodes.PreconditionFailed),
            PersistenceErrors.DatabaseBusy => (StatusCodes.Status503ServiceUnavailable, ApiCodes.Unavailable),
            IdentityErrors.UserNameTaken => (StatusCodes.Status409Conflict, IdentityErrors.UserNameTaken),
            IdentityErrors.LastAdministrator => (StatusCodes.Status409Conflict, IdentityErrors.LastAdministrator),
            IdentityErrors.SetupAlreadyCompleted => (StatusCodes.Status409Conflict, IdentityErrors.SetupAlreadyCompleted),
            IdentityErrors.TooManyTokens => (StatusCodes.Status409Conflict, IdentityErrors.TooManyTokens),
            IdentityErrors.SetupAlreadyFinished => (StatusCodes.Status409Conflict, IdentityErrors.SetupAlreadyFinished),
            PersistenceErrors.AlreadyExists => (StatusCodes.Status409Conflict, ApiCodes.AlreadyExists),
            PersistenceErrors.DuplicateName => (StatusCodes.Status409Conflict, ApiCodes.DuplicateName),
            PersistenceErrors.ImportTargetNotEmpty => (StatusCodes.Status409Conflict, ApiCodes.ImportTargetNotEmpty),
            PersistenceErrors.ImportDocumentInvalid => (StatusCodes.Status400BadRequest, ApiCodes.ImportDocumentInvalid),
            PersistenceErrors.ImportVersionUnsupported => (StatusCodes.Status400BadRequest, ApiCodes.ImportVersionUnsupported),
            _ => (StatusCodes.Status500InternalServerError, ApiCodes.InternalError),
        };
    }
}

public sealed record ProblemBody(
    [property: JsonPropertyName("type")] string Type,
    [property: JsonPropertyName("title")] string Title,
    [property: JsonPropertyName("status")] int Status,
    [property: JsonPropertyName("code")] string Code,
    [property: JsonPropertyName("traceId")] string TraceId,
    [property: JsonPropertyName("errors")] IReadOnlyList<FieldError>? Errors)
{
    [JsonPropertyName("diagnostics")]
    public IReadOnlyList<DiagnosticDto>? Diagnostics { get; init; }

    [JsonPropertyName("retainUntilUtc")]
    public DateTimeOffset? RetainUntilUtc { get; init; }
}
