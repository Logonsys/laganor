namespace Laganor.Storage.S3;

public static class S3Codes
{
    public const string UnknownSetting = "s3.unknown-setting";
    public const string SettingInvalid = "s3.setting-invalid";
    public const string BucketRequired = "s3.bucket-required";
    public const string RegionRequired = "s3.region-required";
    public const string AccessKeyIdRequired = "s3.access-key-id-required";
    public const string AccessKeyIdNotAllowed = "s3.access-key-id-not-allowed";
    public const string KmsKeyIdRequired = "s3.kms-key-id-required";
    public const string KmsKeyIdNotAllowed = "s3.kms-key-id-not-allowed";
    public const string ObjectLockDaysRequired = "s3.object-lock-days-required";
    public const string ObjectLockDaysNotAllowed = "s3.object-lock-days-not-allowed";
    public const string TlsVerificationDisabled = "s3.tls-verification-disabled";
    public const string EndpointNotEncrypted = "s3.endpoint-not-encrypted";
    public const string BucketNotFound = "s3.bucket-not-found";
    public const string RequestFailed = "s3.request-failed";
    public const string InvalidRequest = "s3.invalid-request";
    public const string Throttled = "s3.throttled";
    public const string CredentialsUnavailable = "s3.credentials-unavailable";
    public const string ObjectLockNotEnabled = "s3.object-lock-not-enabled";
    public const string ClockSkew = "s3.clock-skew";
    public const string TooManyParts = "s3.too-many-parts";
}
