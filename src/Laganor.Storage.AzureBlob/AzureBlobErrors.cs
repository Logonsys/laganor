using System.Globalization;
using System.Net.Sockets;
using System.Text.RegularExpressions;
using Azure;
using Azure.Identity;
using Laganor.Core.Storage;

namespace Laganor.Storage.AzureBlob;

internal static partial class AzureBlobErrors
{
    private const string Redacted = "REDACTED";

    private static readonly string[] _accessDeniedCodes =
    [
        "AuthorizationFailure", "AuthorizationPermissionMismatch", "AuthorizationResourceTypeMismatch", "AuthorizationProtocolMismatch",
        "AuthorizationSourceIPMismatch", "AuthorizationServiceMismatch", "InsufficientAccountPermissions", "KeyBasedAuthenticationNotPermitted",
        "AccountIsDisabled",
    ];

    private static readonly string[] _authenticationCodes =
    [
        "AuthenticationFailed", "InvalidAuthenticationInfo", "NoAuthenticationInformation",
    ];

    public static StorageException Map(Exception exception, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(exception);
        return exception switch
        {
            StorageException storage => storage,
            RequestFailedException { Status: 0 } failed => Transient(
                StorageErrorCodes.Unavailable, $"Azure Blob Storage could not be reached ({Describe(failed.InnerException ?? failed)})."),
            RequestFailedException failed => FromResponse(failed.Status, failed.ErrorCode, RequestIdOf(failed)),
            AuthenticationFailedException or CredentialUnavailableException => new StorageException(
                StorageErrorKind.Authentication,
                StorageErrorCodes.AuthenticationFailed,
                $"Signing in to Microsoft Entra ID failed ({exception.GetType().Name})."),
            OperationCanceledException when !cancellationToken.IsCancellationRequested => Transient(
                StorageErrorCodes.Unavailable, "An Azure Blob Storage request timed out."),
            AggregateException { InnerExceptions.Count: > 0 } aggregate => Map(aggregate.InnerExceptions[0], cancellationToken),
            HttpRequestException or IOException or TimeoutException or SocketException => Transient(
                StorageErrorCodes.Unavailable, $"Azure Blob Storage could not be reached ({Describe(exception)})."),
            _ => new StorageException(
                StorageErrorKind.Permanent, StorageErrorCodes.Unspecified, $"An Azure Blob Storage operation failed ({exception.GetType().Name})."),
        };
    }

    public static (StorageErrorKind Kind, string Code) Classify(int status, string? errorCode)
    {
        var code = errorCode ?? "";
        if (code == "ContainerNotFound")
        {
            return (StorageErrorKind.Permanent, AzureBlobCodes.ContainerNotFound);
        }

        if (code == "BlobNotFound")
        {
            return (StorageErrorKind.NotFound, StorageErrorCodes.NotFound);
        }

        if (code.Contains("WithVersioning", StringComparison.Ordinal) || code.Contains("VersionLevelWorm", StringComparison.Ordinal))
        {
            return (StorageErrorKind.Permanent, AzureBlobCodes.ImmutabilityNotEnabled);
        }

        if (code.StartsWith("BlobImmutable", StringComparison.Ordinal) || code.StartsWith("ContainerImmutable", StringComparison.Ordinal))
        {
            return (StorageErrorKind.ImmutableRefused, StorageErrorCodes.ObjectImmutable);
        }

        if (code is "BlobArchived" or "BlobBeingRehydrated")
        {
            return (StorageErrorKind.Permanent, AzureBlobCodes.BlobArchived);
        }

        if (code == "InvalidBlockList")
        {
            return (StorageErrorKind.Transient, AzureBlobCodes.BlockListConflict);
        }

        if (code is "Md5Mismatch" or "Crc64Mismatch")
        {
            return (StorageErrorKind.Transient, StorageErrorCodes.IntegrityMismatch);
        }

        if (code.Contains("EncryptionScope", StringComparison.Ordinal))
        {
            return (StorageErrorKind.Permanent, AzureBlobCodes.EncryptionScopeUnavailable);
        }

        if (code is "RequestBodyTooLarge" or "BlockCountExceedsLimit" or "BlockListTooLong")
        {
            return (StorageErrorKind.Permanent, StorageErrorCodes.ObjectTooLarge);
        }

        if (_authenticationCodes.Contains(code, StringComparer.Ordinal))
        {
            return (StorageErrorKind.Authentication, StorageErrorCodes.AuthenticationFailed);
        }

        if (_accessDeniedCodes.Contains(code, StringComparer.Ordinal))
        {
            return (StorageErrorKind.Authentication, StorageErrorCodes.AccessDenied);
        }

        if (code == "ServerBusy" || status is 429 or 503)
        {
            return (StorageErrorKind.Transient, AzureBlobCodes.Throttled);
        }

        return status switch
        {
            401 => (StorageErrorKind.Authentication, StorageErrorCodes.AuthenticationFailed),
            403 => (StorageErrorKind.Authentication, StorageErrorCodes.AccessDenied),
            404 => (StorageErrorKind.NotFound, StorageErrorCodes.NotFound),
            408 or 412 or 500 or 502 or 504 => (StorageErrorKind.Transient, StorageErrorCodes.Unavailable),
            >= 500 => (StorageErrorKind.Transient, StorageErrorCodes.Unavailable),
            _ => (StorageErrorKind.Permanent, AzureBlobCodes.RequestRefused),
        };
    }

    public static StorageException FromResponse(int status, string? errorCode, string? requestId, DateTimeOffset? retainUntilUtc = null)
    {
        var (kind, code) = Classify(status, errorCode);
        var safeCode = SafeToken(errorCode);
        var safeRequest = SafeToken(requestId);
        var message = string.Create(
            CultureInfo.InvariantCulture,
            $"Azure Blob Storage refused the request (status {status}{(safeCode is null ? "" : $", {safeCode}")}{(safeRequest is null ? "" : $", request {safeRequest}")}).");
        if (code == AzureBlobCodes.ContainerNotFound)
        {
            message = "The Azure Blob Storage container does not exist. Laganor does not create containers; create it first. " + message;
        }
        else if (code == AzureBlobCodes.BlobArchived)
        {
            message = "The blob is in the archive tier and must be rehydrated to the hot, cool or cold tier before it can be read. " + message;
        }

        return new StorageException(kind, code, message, null, kind == StorageErrorKind.ImmutableRefused ? retainUntilUtc : null);
    }

    public static string Redact(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return "";
        }

        var redacted = QueryString().Replace(text, "?" + Redacted);
        redacted = SignatureParameter().Replace(redacted, m => m.Groups[1].Value + "=" + Redacted);
        redacted = KeyValue().Replace(redacted, m => m.Groups[1].Value + "=" + Redacted);
        return SharedKeyHeader().Replace(redacted, m => m.Groups[1].Value + " " + Redacted);
    }

    private static StorageException Transient(string code, string message)
        => new(StorageErrorKind.Transient, code, message);

    private static string Describe(Exception exception)
        => exception is SocketException socket
            ? $"{nameof(SocketException)} {socket.SocketErrorCode}"
            : exception.GetType().Name;

    private static string? RequestIdOf(RequestFailedException exception)
    {
        var response = exception.GetRawResponse();
        return response is not null && response.Headers.TryGetValue("x-ms-request-id", out var value) ? value : null;
    }

    private static string? SafeToken(string? value)
        => value is { Length: > 0 and <= 128 } && value.All(c => char.IsAsciiLetterOrDigit(c) || c == '-') ? value : null;

    [GeneratedRegex(@"\?[^\s""'<>]*", RegexOptions.CultureInvariant)]
    private static partial Regex QueryString();

    [GeneratedRegex(@"(?i)\b(sig|se|st|sp|sv|skoid|sktid|skt|ske|sks|skv|saoid|suoid)=[^&\s""'<>;]*", RegexOptions.CultureInvariant)]
    private static partial Regex SignatureParameter();

    [GeneratedRegex(@"(?i)\b(AccountKey|SharedAccessSignature|SharedAccessKey|ClientSecret)=[^;\s""'<>]*", RegexOptions.CultureInvariant)]
    private static partial Regex KeyValue();

    [GeneratedRegex(@"(?i)\b(SharedKey|SharedKeyLite|Bearer)\s+[^\s""'<>,]+", RegexOptions.CultureInvariant)]
    private static partial Regex SharedKeyHeader();
}
