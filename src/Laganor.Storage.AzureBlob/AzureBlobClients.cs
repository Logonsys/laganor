using Azure;
using Azure.Core;
using Azure.Identity;
using Azure.Storage;
using Azure.Storage.Blobs;
using Laganor.Core.Storage;

namespace Laganor.Storage.AzureBlob;

internal static class AzureBlobClients
{
    public const string AccountKeySecret = "account-key";
    public const string SasTokenSecret = "sas-token";
    public const string ClientSecretSecret = "client-secret";
    public const int TransactionalChecksumLimitBytes = 4 * 1024 * 1024;

    private const int CredentialRetries = 2;

    public static BlobClientOptions Options(AzureBlobSettings settings, Action<BlobClientOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var options = new BlobClientOptions();
        options.Retry.MaxRetries = 0;
        options.Retry.NetworkTimeout = settings.RequestTimeout;
        options.Diagnostics.IsLoggingEnabled = false;
        options.Diagnostics.IsLoggingContentEnabled = false;
        options.Diagnostics.IsTelemetryEnabled = false;
        options.Diagnostics.IsDistributedTracingEnabled = false;
        options.EncryptionScope = settings.EncryptionScope;
        options.TransferValidation.Upload.ChecksumAlgorithm = StorageChecksumAlgorithm.MD5;
        options.TransferValidation.Download.ChecksumAlgorithm = StorageChecksumAlgorithm.MD5;
        options.TransferValidation.Download.AutoValidateChecksum = true;
        configure?.Invoke(options);
        return options;
    }

    public static BlobServiceClient Service(AzureBlobSettings settings, IStorageSecretSource secrets, Action<BlobClientOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(secrets);
        var options = Options(settings, configure);
        var uri = settings.ServiceUri;
        return settings.Authentication switch
        {
            AzureBlobAuthentication.SharedKey => new BlobServiceClient(uri, SharedKey(settings, secrets), options),
            AzureBlobAuthentication.Sas => new BlobServiceClient(uri, new AzureSasCredential(SasToken(secrets)), options),
            _ => new BlobServiceClient(uri, TokenCredential(settings, secrets), options),
        };
    }

    public static TokenCredential TokenCredential(AzureBlobSettings settings, IStorageSecretSource secrets)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(secrets);
        var authority = AuthorityHostFor(settings);
        switch (settings.Authentication)
        {
            case AzureBlobAuthentication.ManagedIdentity:
                {
                    var options = new ManagedIdentityCredentialOptions(
                        settings.ClientId is null ? ManagedIdentityId.SystemAssigned : ManagedIdentityId.FromUserAssignedClientId(settings.ClientId));
                    Bound(options);
                    return new ManagedIdentityCredential(options);
                }

            case AzureBlobAuthentication.WorkloadIdentity:
                {
                    var options = new WorkloadIdentityCredentialOptions
                    {
                        TenantId = settings.TenantId,
                        ClientId = settings.ClientId,
                        AuthorityHost = authority,
                    };
                    Bound(options);
                    return new WorkloadIdentityCredential(options);
                }

            case AzureBlobAuthentication.ClientSecret:
                {
                    var options = new ClientSecretCredentialOptions { AuthorityHost = authority };
                    Bound(options);
                    return new ClientSecretCredential(settings.TenantId, settings.ClientId, RequiredSecret(secrets, ClientSecretSecret), options);
                }

            default:
                throw new ArgumentOutOfRangeException(nameof(settings), "The authentication method does not use Microsoft Entra ID.");
        }
    }

    public static Uri AuthorityHostFor(AzureBlobSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        if (settings.AuthorityHost is { } explicitHost)
        {
            return explicitHost;
        }

        var host = settings.ServiceUrl?.Host ?? settings.EndpointSuffix;
        if (host.EndsWith("chinacloudapi.cn", StringComparison.OrdinalIgnoreCase))
        {
            return AzureAuthorityHosts.AzureChina;
        }

        if (host.EndsWith("usgovcloudapi.net", StringComparison.OrdinalIgnoreCase))
        {
            return AzureAuthorityHosts.AzureGovernment;
        }

        return AzureAuthorityHosts.AzurePublicCloud;
    }

    public static string SasToken(IStorageSecretSource secrets)
    {
        var token = RequiredSecret(secrets, SasTokenSecret).Trim();
        return token.StartsWith('?') ? token[1..] : token;
    }

    private static StorageSharedKeyCredential SharedKey(AzureBlobSettings settings, IStorageSecretSource secrets)
    {
        var key = RequiredSecret(secrets, AccountKeySecret).Trim();
        Span<byte> scratch = new byte[key.Length];
        if (!Convert.TryFromBase64String(key, scratch, out _))
        {
            throw new StorageException(
                StorageErrorKind.Authentication,
                StorageErrorCodes.AuthenticationFailed,
                $"The secret '{AccountKeySecret}' of the storage target is not a valid account key.");
        }

        return new StorageSharedKeyCredential(settings.AccountName, key);
    }

    private static string RequiredSecret(IStorageSecretSource secrets, string name)
    {
        var value = secrets.GetString(name);
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new StorageException(
                StorageErrorKind.Authentication,
                StorageErrorCodes.SecretMissing,
                $"The secret '{name}' of the storage target is not set.");
        }

        return value;
    }

    private static void Bound(TokenCredentialOptions options)
    {
        options.Retry.MaxRetries = CredentialRetries;
        options.Diagnostics.IsLoggingEnabled = false;
        options.Diagnostics.IsLoggingContentEnabled = false;
        options.Diagnostics.IsAccountIdentifierLoggingEnabled = false;
        options.Diagnostics.IsTelemetryEnabled = false;
        options.Diagnostics.IsDistributedTracingEnabled = false;
    }
}
