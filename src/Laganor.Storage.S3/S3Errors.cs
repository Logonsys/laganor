using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text.RegularExpressions;
using Amazon.Runtime;
using Laganor.Core.Storage;

namespace Laganor.Storage.S3;

public static partial class S3Errors
{
    private const string Redacted = "[redacted]";

    private static readonly HashSet<string> _transientCodes = new(StringComparer.OrdinalIgnoreCase)
    {
        "SlowDown", "Throttling", "ThrottlingException", "ThrottledException", "RequestThrottled", "RequestThrottledException",
        "TooManyRequests", "TooManyRequestsException", "RequestLimitExceeded", "BandwidthLimitExceeded", "ProvisionedThroughputExceededException",
        "RequestTimeout", "RequestTimeoutException", "InternalError", "ServiceUnavailable", "OperationAborted",
        "RequestTimeTooSkewed", "XMinioServerNotInitialized", "XMinioStorageFull", "ConnectionReset", "Busy",
    };

    private static readonly HashSet<string> _integrityCodes = new(StringComparer.OrdinalIgnoreCase)
    {
        "BadDigest", "InvalidDigest", "XAmzContentSHA256Mismatch", "XAmzContentChecksumMismatch", "InvalidChecksum", "IncompleteBody",
    };

    private static readonly HashSet<string> _signatureCodes = new(StringComparer.OrdinalIgnoreCase)
    {
        "SignatureDoesNotMatch", "InvalidAccessKeyId", "ExpiredToken", "InvalidToken", "TokenRefreshRequired", "InvalidSecurity",
        "AuthorizationHeaderMalformed", "AuthorizationQueryParametersError", "MissingSecurityHeader", "AccountProblem",
        "InvalidClientTokenId", "UnrecognizedClientException",
    };

    private static readonly HashSet<string> _accessCodes = new(StringComparer.OrdinalIgnoreCase)
    {
        "AccessDenied", "AllAccessDisabled", "Forbidden", "InvalidPayer", "NotSignedUp",
    };

    private static readonly HashSet<string> _lockCodes = new(StringComparer.OrdinalIgnoreCase)
    {
        "ObjectLocked", "ObjectLockedException", "InvalidRetentionPeriod",
    };

    public static StorageException Map(Exception exception, string operation, S3Redactor redactor)
    {
        ArgumentNullException.ThrowIfNull(exception);
        ArgumentNullException.ThrowIfNull(redactor);
        return exception switch
        {
            StorageException storage => storage,
            AmazonServiceException service => MapService(service, operation, redactor),
            AmazonClientException client when FindTransport(client) is { } transport
                => Transient(StorageErrorCodes.Unavailable, operation, transport, redactor),
            AmazonClientException client when Mentions(client, "credential")
                => new StorageException(
                    StorageErrorKind.Authentication,
                    S3Codes.CredentialsUnavailable,
                    Describe(operation, "no usable credentials were found", client, redactor)),
            AmazonClientException client => new StorageException(
                StorageErrorKind.Permanent,
                S3Codes.RequestFailed,
                Describe(operation, "the request could not be made", client, redactor)),
            HttpRequestException or IOException or SocketException or TimeoutException or WebException
                => Transient(StorageErrorCodes.Unavailable, operation, exception, redactor),
            OperationCanceledException => Transient(StorageErrorCodes.Unavailable, operation, exception, redactor),
            _ => new StorageException(
                StorageErrorKind.Permanent,
                S3Codes.RequestFailed,
                Describe(operation, "the request failed", exception, redactor)),
        };
    }

    public static bool IsNotFound(AmazonServiceException exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        return exception.StatusCode == HttpStatusCode.NotFound
               && !string.Equals(exception.ErrorCode, "NoSuchBucket", StringComparison.OrdinalIgnoreCase)
               && !string.Equals(exception.ErrorCode, "NoSuchUpload", StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsMissingBucket(AmazonServiceException exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        return string.Equals(exception.ErrorCode, "NoSuchBucket", StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsLockRefusal(AmazonServiceException exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        return _lockCodes.Contains(exception.ErrorCode ?? "")
               || ((_accessCodes.Contains(exception.ErrorCode ?? "") || exception.StatusCode == HttpStatusCode.Forbidden)
                   && Mentions(exception, "lock", "worm", "retention", "protected"));
    }

    public static bool IsInvalidRange(AmazonServiceException exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        return exception.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable
               || string.Equals(exception.ErrorCode, "InvalidRange", StringComparison.OrdinalIgnoreCase);
    }

    private static StorageException MapService(AmazonServiceException exception, string operation, S3Redactor redactor)
    {
        var code = exception.ErrorCode ?? "";
        var status = (int)exception.StatusCode;
        if (status == 0 && FindTransport(exception) is { } transport)
        {
            return Transient(StorageErrorCodes.Unavailable, operation, transport, redactor);
        }

        if (IsMissingBucket(exception))
        {
            return Build(StorageErrorKind.Permanent, S3Codes.BucketNotFound, operation, exception, redactor);
        }

        if (IsLockRefusal(exception))
        {
            return Build(StorageErrorKind.ImmutableRefused, StorageErrorCodes.ObjectImmutable, operation, exception, redactor);
        }

        if (_integrityCodes.Contains(code))
        {
            return Build(StorageErrorKind.Transient, StorageErrorCodes.IntegrityMismatch, operation, exception, redactor);
        }

        if (string.Equals(code, "SlowDown", StringComparison.OrdinalIgnoreCase)
            || code.Contains("Throttl", StringComparison.OrdinalIgnoreCase)
            || status == 429
            || string.Equals(code, "TooManyRequests", StringComparison.OrdinalIgnoreCase)
            || string.Equals(code, "RequestLimitExceeded", StringComparison.OrdinalIgnoreCase))
        {
            return Build(StorageErrorKind.Transient, S3Codes.Throttled, operation, exception, redactor);
        }

        if (_transientCodes.Contains(code) || status >= 500 || status == 408)
        {
            return Build(StorageErrorKind.Transient, StorageErrorCodes.Unavailable, operation, exception, redactor);
        }

        if (_signatureCodes.Contains(code) || status == 401)
        {
            return Build(StorageErrorKind.Authentication, StorageErrorCodes.AuthenticationFailed, operation, exception, redactor);
        }

        if (_accessCodes.Contains(code) || status == 403)
        {
            return Build(StorageErrorKind.Authentication, StorageErrorCodes.AccessDenied, operation, exception, redactor);
        }

        if (string.Equals(code, "EntityTooLarge", StringComparison.OrdinalIgnoreCase))
        {
            return Build(StorageErrorKind.Permanent, StorageErrorCodes.ObjectTooLarge, operation, exception, redactor);
        }

        if (IsNotFound(exception) || string.Equals(code, "NoSuchKey", StringComparison.OrdinalIgnoreCase))
        {
            return Build(StorageErrorKind.NotFound, StorageErrorCodes.NotFound, operation, exception, redactor);
        }

        if (string.Equals(code, "InvalidRequest", StringComparison.OrdinalIgnoreCase)
            || string.Equals(code, "InvalidArgument", StringComparison.OrdinalIgnoreCase)
            || string.Equals(code, "NotImplemented", StringComparison.OrdinalIgnoreCase)
            || string.Equals(code, "InvalidStorageClass", StringComparison.OrdinalIgnoreCase))
        {
            return Build(StorageErrorKind.Permanent, S3Codes.InvalidRequest, operation, exception, redactor);
        }

        return Build(StorageErrorKind.Permanent, S3Codes.RequestFailed, operation, exception, redactor);
    }

    private static StorageException Build(
        StorageErrorKind kind,
        string code,
        string operation,
        AmazonServiceException exception,
        S3Redactor redactor)
    {
        var detail = string.Create(
            CultureInfo.InvariantCulture,
            $"the service answered {(string.IsNullOrEmpty(exception.ErrorCode) ? "without an error code" : exception.ErrorCode)} (HTTP {(int)exception.StatusCode}{(string.IsNullOrEmpty(exception.RequestId) ? "" : ", request id " + exception.RequestId)})");
        return new StorageException(kind, code, Describe(operation, detail, exception, redactor));
    }

    private static StorageException Transient(string code, string operation, Exception exception, S3Redactor redactor)
        => new(StorageErrorKind.Transient, code, Describe(operation, "the service could not be reached", exception, redactor));

    private static string Describe(string operation, string what, Exception exception, S3Redactor redactor)
    {
        var message = redactor.Redact(exception.Message);
        return string.Create(
            CultureInfo.InvariantCulture,
            $"S3 {operation} failed: {what}. {exception.GetType().Name}: {message}");
    }

    private static Exception? FindTransport(Exception exception)
    {
        for (var current = exception.InnerException; current is not null; current = current.InnerException)
        {
            if (current is HttpRequestException or IOException or SocketException or TimeoutException or WebException or TaskCanceledException)
            {
                return current;
            }
        }

        return null;
    }

    private static bool Mentions(Exception exception, params string[] words)
        => words.Any(w => exception.Message.Contains(w, StringComparison.OrdinalIgnoreCase));

    [GeneratedRegex(@"(?i)(X-Amz-(Signature|Credential|Security-Token)=)[^&\s""'<]+")]
    internal static partial Regex QueryCredential();

    [GeneratedRegex(@"(?i)(Authorization|x-amz-security-token)(\s*[:=]\s*)[^\r\n""'<]+")]
    internal static partial Regex HeaderCredential();

    [GeneratedRegex(@"(?i)\b(Signature|Credential)=[^\s&,""'<]+")]
    internal static partial Regex KeyValueCredential();

    [GeneratedRegex(@"\b(AKIA|ASIA|AROA|AIDA)[A-Z0-9]{12,}\b")]
    internal static partial Regex AwsAccessKeyId();

    [GeneratedRegex(@"(?i)<(StringToSign|StringToSignBytes|CanonicalRequest|CanonicalRequestBytes|SignatureProvided|AWSAccessKeyId)>[^<]*</")]
    internal static partial Regex ErrorDocumentCredential();

    [GeneratedRegex(@"(?i)https?:\S*\?\S*")]
    internal static partial Regex SignedUrl();

    internal static string RedactPatterns(string text)
    {
        var redacted = SignedUrl().Replace(text, Redacted);
        redacted = QueryCredential().Replace(redacted, "$1" + Redacted);
        redacted = HeaderCredential().Replace(redacted, "$1$2" + Redacted);
        redacted = KeyValueCredential().Replace(redacted, "$1=" + Redacted);
        redacted = ErrorDocumentCredential().Replace(redacted, "<$1>" + Redacted + "</");
        return AwsAccessKeyId().Replace(redacted, Redacted);
    }
}

public sealed class S3Redactor
{
    private readonly string[] _secrets;

    public S3Redactor(params IEnumerable<string?> secrets)
    {
        _secrets = [.. secrets.Where(s => !string.IsNullOrEmpty(s) && s.Length >= 4).Select(s => s!).Distinct(StringComparer.Ordinal).OrderByDescending(s => s.Length)];
    }

    public static S3Redactor None { get; } = new();

    public string Redact(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return "";
        }

        var redacted = text;
        foreach (var secret in _secrets)
        {
            redacted = redacted.Replace(secret, "[redacted]", StringComparison.Ordinal);
        }

        return S3Errors.RedactPatterns(redacted);
    }
}
