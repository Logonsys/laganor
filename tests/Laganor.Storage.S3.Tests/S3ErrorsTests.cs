using System.Net;
using System.Net.Sockets;
using Amazon.Runtime;
using Amazon.S3;
using Laganor.Core.Storage;
using Xunit;

namespace Laganor.Storage.S3.Tests;

public sealed class S3ErrorsTests
{
    public const string SecretKey = "wJalrXUtnFEMI/K7MDENG/bPxRfiCYEXAMPLEKEY";
    public const string SessionToken = "FwoGZXIvYXdzEXAMPLESESSIONTOKENvalue1234567890";
    public const string AccessKeyId = "AKIAIOSFODNN7EXAMPLE";

    private static readonly S3Redactor _redactor = new(SecretKey, SessionToken, AccessKeyId);

    public static TheoryData<string, int, StorageErrorKind, string> ServiceErrors => new()
    {
        { "SlowDown", 503, StorageErrorKind.Transient, S3Codes.Throttled },
        { "Throttling", 400, StorageErrorKind.Transient, S3Codes.Throttled },
        { "", 429, StorageErrorKind.Transient, S3Codes.Throttled },
        { "InternalError", 500, StorageErrorKind.Transient, StorageErrorCodes.Unavailable },
        { "ServiceUnavailable", 503, StorageErrorKind.Transient, StorageErrorCodes.Unavailable },
        { "", 502, StorageErrorKind.Transient, StorageErrorCodes.Unavailable },
        { "RequestTimeout", 400, StorageErrorKind.Transient, StorageErrorCodes.Unavailable },
        { "RequestTimeTooSkewed", 403, StorageErrorKind.Transient, StorageErrorCodes.Unavailable },
        { "BadDigest", 400, StorageErrorKind.Transient, StorageErrorCodes.IntegrityMismatch },
        { "XAmzContentSHA256Mismatch", 400, StorageErrorKind.Transient, StorageErrorCodes.IntegrityMismatch },
        { "AccessDenied", 403, StorageErrorKind.Authentication, StorageErrorCodes.AccessDenied },
        { "", 403, StorageErrorKind.Authentication, StorageErrorCodes.AccessDenied },
        { "SignatureDoesNotMatch", 403, StorageErrorKind.Authentication, StorageErrorCodes.AuthenticationFailed },
        { "InvalidAccessKeyId", 403, StorageErrorKind.Authentication, StorageErrorCodes.AuthenticationFailed },
        { "ExpiredToken", 400, StorageErrorKind.Authentication, StorageErrorCodes.AuthenticationFailed },
        { "NoSuchBucket", 404, StorageErrorKind.Permanent, S3Codes.BucketNotFound },
        { "NoSuchKey", 404, StorageErrorKind.NotFound, StorageErrorCodes.NotFound },
        { "", 404, StorageErrorKind.NotFound, StorageErrorCodes.NotFound },
        { "ObjectLocked", 400, StorageErrorKind.ImmutableRefused, StorageErrorCodes.ObjectImmutable },
        { "EntityTooLarge", 400, StorageErrorKind.Permanent, StorageErrorCodes.ObjectTooLarge },
        { "InvalidRequest", 400, StorageErrorKind.Permanent, S3Codes.InvalidRequest },
        { "MalformedXML", 400, StorageErrorKind.Permanent, S3Codes.RequestFailed },
    };

    [Theory]
    [MemberData(nameof(ServiceErrors))]
    public void ServiceErrorsMapToKindsAndCodes(string errorCode, int status, StorageErrorKind kind, string code)
    {
        var mapped = S3Errors.Map(Service("The service said no.", errorCode, status), "put", _redactor);

        Assert.Equal(kind, mapped.Kind);
        Assert.Equal(code, mapped.Code);
        Assert.Null(mapped.InnerException);
        Assert.StartsWith("S3 put failed", mapped.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AccessDeniedBecauseOfObjectLockIsAnImmutableRefusal()
    {
        var mapped = S3Errors.Map(Service("Access Denied because object protected by object lock.", "AccessDenied", 403), "delete", _redactor);

        Assert.Equal(StorageErrorKind.ImmutableRefused, mapped.Kind);
        Assert.Equal(StorageErrorCodes.ObjectImmutable, mapped.Code);
    }

    public static TheoryData<Exception> TransportErrors => new()
    {
        new HttpRequestException("connection refused"),
        new IOException("Unable to read data from the transport connection: Connection reset by peer."),
        new SocketException((int)SocketError.ConnectionReset),
        new TimeoutException("timed out"),
        new TaskCanceledException("The request was canceled due to the configured HttpClient.Timeout"),
        new AmazonClientException("request failed", new HttpRequestException("reset")),
        new AmazonServiceException("wrapped", new IOException("reset")),
    };

    [Theory]
    [MemberData(nameof(TransportErrors))]
    public void TransportFailuresAndTimeoutsAreTransient(Exception exception)
    {
        var mapped = S3Errors.Map(exception, "read", _redactor);

        Assert.Equal(StorageErrorKind.Transient, mapped.Kind);
    }

    [Fact]
    public void MissingAmbientCredentialsAreAnAuthenticationFailure()
    {
        var mapped = S3Errors.Map(new AmazonClientException("Failed to resolve AWS credentials. The credential providers used to search for credentials returned no result."), "put", _redactor);

        Assert.Equal(StorageErrorKind.Authentication, mapped.Kind);
        Assert.Equal(S3Codes.CredentialsUnavailable, mapped.Code);
    }

    [Fact]
    public void AStorageExceptionPassesThroughUnchanged()
    {
        var original = new StorageException(StorageErrorKind.NotFound, StorageErrorCodes.NotFound, "gone");

        Assert.Same(original, S3Errors.Map(original, "read", _redactor));
    }

    [Fact]
    public void MessagesNeverContainCredentialsSignaturesOrSignedUrls()
    {
        var hostile = string.Join(
            " ",
            $"secret {SecretKey} token {SessionToken} id {AccessKeyId}",
            "Authorization: AWS4-HMAC-SHA256 Credential=AKIAIOSFODNN7EXAMPLE/20261201/us-east-1/s3/aws4_request, SignedHeaders=host, Signature=fe5f80f77d5fa3beca038a248ff027d0445342fe2855ddc963176630326f1024",
            "url https:" + "/" + "/bucket.s3.amazonaws.com/key?X-Amz-Algorithm=AWS4-HMAC-SHA256&X-Amz-Credential=ASIAEXAMPLEEXAMPLE12%2F20261201&X-Amz-Signature=abcdef0123456789&X-Amz-Security-Token=tok",
            "x-amz-security-token: IQoJb3JpZ2luX2VjEXAMPLE",
            "<StringToSign>AWS4-HMAC-SHA256 20261201T000000Z</StringToSign><SignatureProvided>abc123</SignatureProvided><AWSAccessKeyId>AKIAIOSFODNN7EXAMPLE</AWSAccessKeyId>");
        var exceptions = new Exception[]
        {
            Service(hostile, "SignatureDoesNotMatch", 403),
            new AmazonClientException(hostile),
            new HttpRequestException(hostile),
            new InvalidOperationException(hostile),
        };

        foreach (var exception in exceptions)
        {
            var mapped = S3Errors.Map(exception, "put", _redactor);
            var text = mapped.ToString();

            Assert.DoesNotContain(SecretKey, text, StringComparison.Ordinal);
            Assert.DoesNotContain(SessionToken, text, StringComparison.Ordinal);
            Assert.DoesNotContain(AccessKeyId, text, StringComparison.Ordinal);
            Assert.DoesNotContain("ASIAEXAMPLE", text, StringComparison.Ordinal);
            Assert.DoesNotContain("fe5f80f77d5fa3be", text, StringComparison.Ordinal);
            Assert.DoesNotContain("abcdef0123456789", text, StringComparison.Ordinal);
            Assert.DoesNotContain("IQoJb3JpZ2luX2Vj", text, StringComparison.Ordinal);
            Assert.DoesNotContain("abc123", text, StringComparison.Ordinal);
            Assert.DoesNotContain("X-Amz-Signature=", text.Replace("X-Amz-Signature=[redacted]", "", StringComparison.Ordinal), StringComparison.Ordinal);
            Assert.Null(mapped.InnerException);
        }
    }

    [Fact]
    public void TheRedactorRemovesConfiguredSecretsAndKnownPatterns()
    {
        var redacted = _redactor.Redact($"a {SecretKey} b {AccessKeyId} c X-Amz-Signature=deadbeef d");

        Assert.Equal("a [redacted] b [redacted] c X-Amz-Signature=[redacted] d", redacted);
        Assert.Equal("", _redactor.Redact(null));
        Assert.Equal("plain text", S3Redactor.None.Redact("plain text"));
    }

    internal static AmazonS3Exception Service(string message, string errorCode, int status)
        => new(message, ErrorType.Sender, errorCode, "REQ123", (HttpStatusCode)status);
}
