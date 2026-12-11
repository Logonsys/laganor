namespace Laganor.Storage.AzureBlob;

public static class AzureBlobCodes
{
    public const string UnknownSetting = "azure-blob.unknown-setting";
    public const string ConnectionStringNotAllowed = "azure-blob.connection-string-not-allowed";
    public const string SettingInvalid = "azure-blob.setting-invalid";
    public const string AccountRequired = "azure-blob.account-required";
    public const string AccountInvalid = "azure-blob.account-invalid";
    public const string EndpointSuffixInvalid = "azure-blob.endpoint-suffix-invalid";
    public const string ServiceUrlInvalid = "azure-blob.service-url-invalid";
    public const string ServiceUrlHasCredentials = "azure-blob.service-url-has-credentials";
    public const string InsecureEndpoint = "azure-blob.insecure-endpoint";
    public const string ContainerRequired = "azure-blob.container-required";
    public const string ContainerInvalid = "azure-blob.container-invalid";
    public const string PrefixInvalid = "azure-blob.prefix-invalid";
    public const string AuthenticationRequired = "azure-blob.authentication-required";
    public const string AuthenticationInvalid = "azure-blob.authentication-invalid";
    public const string TenantRequired = "azure-blob.tenant-required";
    public const string TenantInvalid = "azure-blob.tenant-invalid";
    public const string ClientIdRequired = "azure-blob.client-id-required";
    public const string ClientIdInvalid = "azure-blob.client-id-invalid";
    public const string ClientIdNotApplicable = "azure-blob.client-id-not-applicable";
    public const string AuthorityHostInvalid = "azure-blob.authority-host-invalid";
    public const string AccessTierInvalid = "azure-blob.access-tier-invalid";
    public const string BlockSizeInvalid = "azure-blob.block-size-invalid";
    public const string UploadConcurrencyInvalid = "azure-blob.upload-concurrency-invalid";
    public const string RequestTimeoutInvalid = "azure-blob.request-timeout-invalid";
    public const string ImmutabilityInvalid = "azure-blob.immutability-invalid";
    public const string ImmutabilityDaysRequired = "azure-blob.immutability-days-required";
    public const string ImmutabilityDaysInvalid = "azure-blob.immutability-days-invalid";
    public const string EncryptionScopeInvalid = "azure-blob.encryption-scope-invalid";

    public const string ContainerNotFound = "azure-blob.container-not-found";
    public const string BlobArchived = "azure-blob.blob-archived";
    public const string Throttled = "azure-blob.throttled";
    public const string BlockListConflict = "azure-blob.block-list-conflict";
    public const string NameTooLong = "azure-blob.name-too-long";
    public const string UnsupportedKey = "azure-blob.unsupported-key";
    public const string ImmutabilityNotEnabled = "azure-blob.immutability-not-enabled";
    public const string EncryptionScopeUnavailable = "azure-blob.encryption-scope-unavailable";
    public const string ClockSkew = "azure-blob.clock-skew";
    public const string RequestRefused = "azure-blob.request-refused";
}
