using System.Net.Sockets;
using Azure;
using Azure.Identity;
using Laganor.Core.Storage;
using Xunit;

namespace Laganor.Storage.AzureBlob.Tests;

public sealed class AzureBlobErrorsTests
{
    [Theory]
    [InlineData(404, "ContainerNotFound", StorageErrorKind.Permanent, AzureBlobCodes.ContainerNotFound)]
    [InlineData(404, "BlobNotFound", StorageErrorKind.NotFound, StorageErrorCodes.NotFound)]
    [InlineData(404, null, StorageErrorKind.NotFound, StorageErrorCodes.NotFound)]
    [InlineData(409, "BlobImmutableDueToPolicy", StorageErrorKind.ImmutableRefused, StorageErrorCodes.ObjectImmutable)]
    [InlineData(409, "BlobImmutableDueToLegalHold", StorageErrorKind.ImmutableRefused, StorageErrorCodes.ObjectImmutable)]
    [InlineData(409, "ContainerImmutableStorageWithVersioningNotEnabled", StorageErrorKind.Permanent, AzureBlobCodes.ImmutabilityNotEnabled)]
    [InlineData(409, "BlobArchived", StorageErrorKind.Permanent, AzureBlobCodes.BlobArchived)]
    [InlineData(409, "BlobBeingRehydrated", StorageErrorKind.Permanent, AzureBlobCodes.BlobArchived)]
    [InlineData(400, "InvalidBlockList", StorageErrorKind.Transient, AzureBlobCodes.BlockListConflict)]
    [InlineData(400, "Md5Mismatch", StorageErrorKind.Transient, StorageErrorCodes.IntegrityMismatch)]
    [InlineData(400, "Crc64Mismatch", StorageErrorKind.Transient, StorageErrorCodes.IntegrityMismatch)]
    [InlineData(409, "EncryptionScopeDisabled", StorageErrorKind.Permanent, AzureBlobCodes.EncryptionScopeUnavailable)]
    [InlineData(413, "RequestBodyTooLarge", StorageErrorKind.Permanent, StorageErrorCodes.ObjectTooLarge)]
    [InlineData(403, "AuthenticationFailed", StorageErrorKind.Authentication, StorageErrorCodes.AuthenticationFailed)]
    [InlineData(401, "InvalidAuthenticationInfo", StorageErrorKind.Authentication, StorageErrorCodes.AuthenticationFailed)]
    [InlineData(401, null, StorageErrorKind.Authentication, StorageErrorCodes.AuthenticationFailed)]
    [InlineData(403, "AuthorizationPermissionMismatch", StorageErrorKind.Authentication, StorageErrorCodes.AccessDenied)]
    [InlineData(403, "KeyBasedAuthenticationNotPermitted", StorageErrorKind.Authentication, StorageErrorCodes.AccessDenied)]
    [InlineData(403, null, StorageErrorKind.Authentication, StorageErrorCodes.AccessDenied)]
    [InlineData(429, null, StorageErrorKind.Transient, AzureBlobCodes.Throttled)]
    [InlineData(503, "ServerBusy", StorageErrorKind.Transient, AzureBlobCodes.Throttled)]
    [InlineData(500, "InternalError", StorageErrorKind.Transient, StorageErrorCodes.Unavailable)]
    [InlineData(500, "OperationTimedOut", StorageErrorKind.Transient, StorageErrorCodes.Unavailable)]
    [InlineData(502, null, StorageErrorKind.Transient, StorageErrorCodes.Unavailable)]
    [InlineData(504, null, StorageErrorKind.Transient, StorageErrorCodes.Unavailable)]
    [InlineData(408, null, StorageErrorKind.Transient, StorageErrorCodes.Unavailable)]
    [InlineData(412, "ConditionNotMet", StorageErrorKind.Transient, StorageErrorCodes.Unavailable)]
    [InlineData(400, "InvalidHeaderValue", StorageErrorKind.Permanent, AzureBlobCodes.RequestRefused)]
    [InlineData(409, "LeaseIdMissing", StorageErrorKind.Permanent, AzureBlobCodes.RequestRefused)]
    public void ResponsesAreClassified(int status, string? errorCode, StorageErrorKind kind, string code)
    {
        Assert.Equal((kind, code), AzureBlobErrors.Classify(status, errorCode));
        var mapped = AzureBlobErrors.Map(new RequestFailedException(status, "failed", errorCode, null), CancellationToken.None);
        Assert.Equal(kind, mapped.Kind);
        Assert.Equal(code, mapped.Code);
    }

    [Fact]
    public void AnImmutableRefusalCarriesTheRetainUntilDate()
    {
        var until = new DateTimeOffset(2027, 6, 1, 0, 0, 0, TimeSpan.Zero);

        var refused = AzureBlobErrors.FromResponse(409, "BlobImmutableDueToPolicy", null, until);
        var other = AzureBlobErrors.FromResponse(500, null, null, until);

        Assert.Equal(until, refused.RetainUntilUtc);
        Assert.Null(other.RetainUntilUtc);
    }

    [Fact]
    public void AMissingContainerHasAClearMessage()
    {
        var ex = AzureBlobErrors.FromResponse(404, "ContainerNotFound", "req-1");

        Assert.Contains("container does not exist", ex.Message, StringComparison.Ordinal);
        Assert.Contains("req-1", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AnArchivedBlobExplainsRehydration()
    {
        var ex = AzureBlobErrors.FromResponse(409, "BlobArchived", null);

        Assert.Contains("rehydrated", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void TheSdkMessageAndInnerExceptionAreNeverCarriedOver()
    {
        var url = Urls.Https($"laganortest.blob.core.windows.net/backups/x?{Mock.SasToken}");
        var sdk = new RequestFailedException(403, $"Server failed to authenticate the request. RequestUri: {url}", "AuthenticationFailed", null);

        var mapped = AzureBlobErrors.Map(sdk, CancellationToken.None);

        Assert.Null(mapped.InnerException);
        Assert.DoesNotContain(Mock.SasSignature, mapped.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("sig=", mapped.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void ErrorCodesThatAreNotPlainTokensAreLeftOutOfTheMessage()
    {
        var ex = AzureBlobErrors.FromResponse(400, "Bad?sig=" + Mock.SasSignature, "x y");

        Assert.DoesNotContain(Mock.SasSignature, ex.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("x y", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ANetworkFailureIsTransient()
    {
        var transport = new RequestFailedException(0, "connection refused", null, new HttpRequestException("refused", new SocketException(10061)));

        Assert.Equal(StorageErrorKind.Transient, AzureBlobErrors.Map(transport, CancellationToken.None).Kind);
        Assert.Equal(StorageErrorKind.Transient, AzureBlobErrors.Map(new HttpRequestException("x"), CancellationToken.None).Kind);
        Assert.Equal(StorageErrorKind.Transient, AzureBlobErrors.Map(new IOException("x"), CancellationToken.None).Kind);
        Assert.Equal(StorageErrorKind.Transient, AzureBlobErrors.Map(new AggregateException(new IOException("x")), CancellationToken.None).Kind);
    }

    [Fact]
    public void ATimeoutIsTransientButACallerCancellationIsNot()
    {
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();

        var timeout = AzureBlobErrors.Map(new TaskCanceledException("timed out"), CancellationToken.None);
        var cancellation = AzureBlobErrors.Map(new TaskCanceledException("cancelled"), cancelled.Token);

        Assert.Equal(StorageErrorKind.Transient, timeout.Kind);
        Assert.NotEqual(StorageErrorKind.Transient, cancellation.Kind);
    }

    [Fact]
    public void EntraSignInFailuresAreAuthenticationErrorsWithoutTheirMessage()
    {
        var failed = AzureBlobErrors.Map(new AuthenticationFailedException("AADSTS7000215: Invalid client secret provided: client-secret-value"), CancellationToken.None);
        var unavailable = AzureBlobErrors.Map(new CredentialUnavailableException("no managed identity endpoint"), CancellationToken.None);

        Assert.Equal(StorageErrorKind.Authentication, failed.Kind);
        Assert.Equal(StorageErrorCodes.AuthenticationFailed, failed.Code);
        Assert.DoesNotContain("client-secret-value", failed.ToString(), StringComparison.Ordinal);
        Assert.Equal(StorageErrorKind.Authentication, unavailable.Kind);
    }

    [Fact]
    public void OtherExceptionsArePermanent()
    {
        var mapped = AzureBlobErrors.Map(new InvalidOperationException("odd"), CancellationToken.None);

        Assert.Equal(StorageErrorKind.Permanent, mapped.Kind);
        Assert.Equal(StorageErrorCodes.Unspecified, mapped.Code);
    }

    [Fact]
    public void RedactionRemovesSasQueriesSignaturesKeysAndAuthorizationValues()
    {
        var text = $"GET {Urls.Https("a.blob.core.windows.net/c/b?" + Mock.SasToken)} failed; "
                   + $"sig={Mock.SasSignature}&se=2027 AccountKey={Mock.AccountKey}; "
                   + "Authorization: SharedKey laganortest:c2lnbmF0dXJl; Bearer eyJ0eXAi.abc.def";

        var redacted = AzureBlobErrors.Redact(text);

        Assert.DoesNotContain(Mock.SasSignature, redacted, StringComparison.Ordinal);
        Assert.DoesNotContain(Mock.AccountKey, redacted, StringComparison.Ordinal);
        Assert.DoesNotContain("c2lnbmF0dXJl", redacted, StringComparison.Ordinal);
        Assert.DoesNotContain("eyJ0eXAi", redacted, StringComparison.Ordinal);
        Assert.DoesNotContain("2027", redacted, StringComparison.Ordinal);
        Assert.Contains("a.blob.core.windows.net/c/b?REDACTED", redacted, StringComparison.Ordinal);
        Assert.Equal("", AzureBlobErrors.Redact(null));
    }
}
