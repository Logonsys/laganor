using System.Globalization;
using System.Text.Json.Nodes;
using Laganor.Core.Configuration;
using Laganor.Core.Diagnostics;
using Laganor.Core.Storage;

namespace Laganor.Storage.S3;

public enum S3Authentication
{
    AccessKey,
    Ambient,
}

public enum S3ServerSideEncryption
{
    None,
    S3Managed,
    Kms,
}

public enum S3ObjectLockMode
{
    None,
    Governance,
    Compliance,
}

public enum S3ChecksumMode
{
    Sha256,
    Md5,
}

public enum S3VersionedDelete
{
    AllVersions,
    DeleteMarker,
}

public sealed record S3Settings
{
    public const string EndpointSetting = "endpoint";
    public const string RegionSetting = "region";
    public const string BucketSetting = "bucket";
    public const string PrefixSetting = "prefix";
    public const string AuthenticationSetting = "authentication";
    public const string AccessKeyIdSetting = "accessKeyId";
    public const string ForcePathStyleSetting = "forcePathStyle";
    public const string VerifyTlsSetting = "verifyTls";
    public const string StorageClassSetting = "storageClass";
    public const string ServerSideEncryptionSetting = "serverSideEncryption";
    public const string KmsKeyIdSetting = "kmsKeyId";
    public const string PartSizeMiBSetting = "partSizeMiB";
    public const string UploadConcurrencySetting = "uploadConcurrency";
    public const string RequestTimeoutSecondsSetting = "requestTimeoutSeconds";
    public const string ObjectLockModeSetting = "objectLockMode";
    public const string ObjectLockDaysSetting = "objectLockDays";
    public const string ChecksumModeSetting = "checksumMode";
    public const string VersionedDeleteSetting = "versionedDelete";

    public const string SecretAccessKeySecret = "secret-access-key";
    public const string SessionTokenSecret = "session-token";

    public const string DefaultRegion = "us-east-1";
    public const int DefaultPartSizeMiB = 16;
    public const int MinPartSizeMiB = 5;
    public const int MaxPartSizeMiB = 2000;
    public const int DefaultUploadConcurrency = 4;
    public const int MaxUploadConcurrency = 16;
    public const int DefaultRequestTimeoutSeconds = 600;
    public const int MinRequestTimeoutSeconds = 10;
    public const int MaxRequestTimeoutSeconds = 86_400;
    public const int MaxObjectLockDays = 36_500;
    public const int MaxKeyPrefixLength = 512;

    private static readonly string[] _knownSettings =
    [
        EndpointSetting, RegionSetting, BucketSetting, PrefixSetting, AuthenticationSetting, AccessKeyIdSetting,
        ForcePathStyleSetting, VerifyTlsSetting, StorageClassSetting, ServerSideEncryptionSetting, KmsKeyIdSetting,
        PartSizeMiBSetting, UploadConcurrencySetting, RequestTimeoutSecondsSetting, ObjectLockModeSetting,
        ObjectLockDaysSetting, ChecksumModeSetting, VersionedDeleteSetting,
    ];

    public static IReadOnlyList<SettingDescriptor> Descriptors() =>
    [
        new(EndpointSetting, SettingType.Url),
        new(RegionSetting, SettingType.Text) { Default = DefaultRegion },
        new(BucketSetting, SettingType.Text) { Required = true },
        new(PrefixSetting, SettingType.Text),
        new(AuthenticationSetting, SettingType.Choice) { Default = "access-key", AllowedValues = [.. _authentications.Keys] },
        new(AccessKeyIdSetting, SettingType.Text),
        new(ForcePathStyleSetting, SettingType.Boolean) { Default = "false" },
        new(VerifyTlsSetting, SettingType.Boolean) { Default = "true" },
        new(StorageClassSetting, SettingType.Text),
        new(ServerSideEncryptionSetting, SettingType.Choice) { Default = "none", AllowedValues = [.. _encryptions.Keys] },
        new(KmsKeyIdSetting, SettingType.Text),
        new(PartSizeMiBSetting, SettingType.WholeNumber) { Default = "16", Minimum = MinPartSizeMiB, Maximum = MaxPartSizeMiB },
        new(UploadConcurrencySetting, SettingType.WholeNumber) { Default = "4", Minimum = 1, Maximum = MaxUploadConcurrency },
        new(RequestTimeoutSecondsSetting, SettingType.WholeNumber) { Default = "600", Minimum = MinRequestTimeoutSeconds, Maximum = MaxRequestTimeoutSeconds },
        new(ObjectLockModeSetting, SettingType.Choice) { Default = "none", AllowedValues = [.. _lockModes.Keys] },
        new(ObjectLockDaysSetting, SettingType.WholeNumber) { Minimum = 1, Maximum = MaxObjectLockDays },
        new(ChecksumModeSetting, SettingType.Choice) { Default = "sha256", AllowedValues = [.. _checksumModes.Keys] },
        new(VersionedDeleteSetting, SettingType.Choice) { Default = "all-versions", AllowedValues = [.. _versionedDeletes.Keys] },
    ];

    private static readonly Dictionary<string, S3Authentication> _authentications = new(StringComparer.Ordinal)
    {
        ["access-key"] = S3Authentication.AccessKey,
        ["ambient"] = S3Authentication.Ambient,
    };

    private static readonly Dictionary<string, S3ServerSideEncryption> _encryptions = new(StringComparer.Ordinal)
    {
        ["none"] = S3ServerSideEncryption.None,
        ["sse-s3"] = S3ServerSideEncryption.S3Managed,
        ["sse-kms"] = S3ServerSideEncryption.Kms,
    };

    private static readonly Dictionary<string, S3ObjectLockMode> _lockModes = new(StringComparer.Ordinal)
    {
        ["none"] = S3ObjectLockMode.None,
        ["governance"] = S3ObjectLockMode.Governance,
        ["compliance"] = S3ObjectLockMode.Compliance,
    };

    private static readonly Dictionary<string, S3ChecksumMode> _checksumModes = new(StringComparer.Ordinal)
    {
        ["sha256"] = S3ChecksumMode.Sha256,
        ["md5"] = S3ChecksumMode.Md5,
    };

    private static readonly Dictionary<string, S3VersionedDelete> _versionedDeletes = new(StringComparer.Ordinal)
    {
        ["all-versions"] = S3VersionedDelete.AllVersions,
        ["delete-marker"] = S3VersionedDelete.DeleteMarker,
    };

    public Uri? Endpoint { get; init; }

    public string Region { get; init; } = DefaultRegion;

    public string Bucket { get; init; } = "";

    public string KeyPrefix { get; init; } = "";

    public S3Authentication Authentication { get; init; } = S3Authentication.AccessKey;

    public string? AccessKeyId { get; init; }

    public bool ForcePathStyle { get; init; }

    public bool VerifyTls { get; init; } = true;

    public string? StorageClass { get; init; }

    public S3ServerSideEncryption ServerSideEncryption { get; init; } = S3ServerSideEncryption.None;

    public string? KmsKeyId { get; init; }

    public int PartSizeMiB { get; init; } = DefaultPartSizeMiB;

    public int UploadConcurrency { get; init; } = DefaultUploadConcurrency;

    public TimeSpan RequestTimeout { get; init; } = TimeSpan.FromSeconds(DefaultRequestTimeoutSeconds);

    public S3ObjectLockMode ObjectLockMode { get; init; } = S3ObjectLockMode.None;

    public int ObjectLockDays { get; init; }

    public S3ChecksumMode ChecksumMode { get; init; } = S3ChecksumMode.Sha256;

    public S3VersionedDelete VersionedDelete { get; init; } = S3VersionedDelete.AllVersions;

    public long PartSizeBytes => PartSizeMiB * S3PartPlan.MiB;

    public TimeSpan? ObjectLockPeriod => ObjectLockMode == S3ObjectLockMode.None ? null : TimeSpan.FromDays(ObjectLockDays);

    public static S3SettingsResult Read(StorageTarget target)
    {
        ArgumentNullException.ThrowIfNull(target);
        var reader = new Reader(target.Settings);
        foreach (var (name, _) in target.Settings)
        {
            if (!_knownSettings.Contains(name, StringComparer.Ordinal))
            {
                reader.Error(S3Codes.UnknownSetting, name);
            }
        }

        var endpoint = reader.Endpoint();
        var region = reader.Text(RegionSetting);
        if (region is null && endpoint is null && !reader.Has(RegionSetting))
        {
            reader.Error(S3Codes.RegionRequired, RegionSetting);
        }
        else if (region is not null && !IsValidRegion(region))
        {
            reader.Error(S3Codes.SettingInvalid, RegionSetting);
        }

        var bucket = reader.Text(BucketSetting);
        if (bucket is null)
        {
            if (!reader.Has(BucketSetting))
            {
                reader.Error(S3Codes.BucketRequired, BucketSetting);
            }
        }
        else if (!IsValidBucket(bucket))
        {
            reader.Error(S3Codes.SettingInvalid, BucketSetting);
        }

        var prefix = reader.Text(PrefixSetting);
        string? keyPrefix = "";
        if (prefix is not null)
        {
            keyPrefix = NormalizePrefix(prefix);
            if (keyPrefix is null)
            {
                reader.Error(S3Codes.SettingInvalid, PrefixSetting);
            }
        }

        var authentication = reader.Choice(AuthenticationSetting, _authentications, S3Authentication.AccessKey);
        var accessKeyId = reader.Text(AccessKeyIdSetting);
        if (accessKeyId is not null && !IsPrintableToken(accessKeyId, 128))
        {
            reader.Error(S3Codes.SettingInvalid, AccessKeyIdSetting);
        }

        if (authentication == S3Authentication.AccessKey && accessKeyId is null && !reader.Has(AccessKeyIdSetting))
        {
            reader.Error(S3Codes.AccessKeyIdRequired, AccessKeyIdSetting);
        }
        else if (authentication == S3Authentication.Ambient && reader.Has(AccessKeyIdSetting))
        {
            reader.Error(S3Codes.AccessKeyIdNotAllowed, AccessKeyIdSetting);
        }

        var forcePathStyle = reader.Flag(ForcePathStyleSetting, endpoint is not null);
        var verifyTls = reader.Flag(VerifyTlsSetting, true);
        if (!verifyTls)
        {
            reader.Warning(S3Codes.TlsVerificationDisabled, VerifyTlsSetting);
        }

        if (endpoint is not null && endpoint.Scheme == Uri.UriSchemeHttp)
        {
            reader.Warning(S3Codes.EndpointNotEncrypted, EndpointSetting);
        }

        var storageClass = reader.Text(StorageClassSetting);
        if (storageClass is not null && !IsStorageClass(storageClass))
        {
            reader.Error(S3Codes.SettingInvalid, StorageClassSetting);
        }

        var encryption = reader.Choice(ServerSideEncryptionSetting, _encryptions, S3ServerSideEncryption.None);
        var kmsKeyId = reader.Text(KmsKeyIdSetting);
        if (kmsKeyId is not null && !IsPrintableToken(kmsKeyId, 2048))
        {
            reader.Error(S3Codes.SettingInvalid, KmsKeyIdSetting);
        }

        if (encryption == S3ServerSideEncryption.Kms && kmsKeyId is null && !reader.Has(KmsKeyIdSetting))
        {
            reader.Error(S3Codes.KmsKeyIdRequired, KmsKeyIdSetting);
        }
        else if (encryption != S3ServerSideEncryption.Kms && reader.Has(KmsKeyIdSetting))
        {
            reader.Error(S3Codes.KmsKeyIdNotAllowed, KmsKeyIdSetting);
        }

        var partSize = reader.Number(PartSizeMiBSetting, DefaultPartSizeMiB, MinPartSizeMiB, MaxPartSizeMiB);
        var concurrency = reader.Number(UploadConcurrencySetting, DefaultUploadConcurrency, 1, MaxUploadConcurrency);
        var timeout = reader.Number(RequestTimeoutSecondsSetting, DefaultRequestTimeoutSeconds, MinRequestTimeoutSeconds, MaxRequestTimeoutSeconds);
        var lockMode = reader.Choice(ObjectLockModeSetting, _lockModes, S3ObjectLockMode.None);
        var lockDays = reader.Number(ObjectLockDaysSetting, 0, 1, MaxObjectLockDays);
        if (lockMode != S3ObjectLockMode.None && !reader.Has(ObjectLockDaysSetting))
        {
            reader.Error(S3Codes.ObjectLockDaysRequired, ObjectLockDaysSetting);
        }
        else if (lockMode == S3ObjectLockMode.None && reader.Has(ObjectLockDaysSetting))
        {
            reader.Error(S3Codes.ObjectLockDaysNotAllowed, ObjectLockDaysSetting);
        }

        var checksum = reader.Choice(ChecksumModeSetting, _checksumModes, S3ChecksumMode.Sha256);
        var versionedDelete = reader.Choice(VersionedDeleteSetting, _versionedDeletes, S3VersionedDelete.AllVersions);

        if (reader.Errors.Count > 0)
        {
            return new S3SettingsResult(null, reader.Errors, reader.Warnings);
        }

        var settings = new S3Settings
        {
            Endpoint = endpoint,
            Region = region ?? DefaultRegion,
            Bucket = bucket!,
            KeyPrefix = keyPrefix!,
            Authentication = authentication,
            AccessKeyId = accessKeyId,
            ForcePathStyle = forcePathStyle,
            VerifyTls = verifyTls,
            StorageClass = storageClass,
            ServerSideEncryption = encryption,
            KmsKeyId = kmsKeyId,
            PartSizeMiB = partSize,
            UploadConcurrency = concurrency,
            RequestTimeout = TimeSpan.FromSeconds(timeout),
            ObjectLockMode = lockMode,
            ObjectLockDays = lockDays,
            ChecksumMode = checksum,
            VersionedDelete = versionedDelete,
        };
        return new S3SettingsResult(settings, reader.Errors, reader.Warnings);
    }

    public static string? NormalizePrefix(string prefix)
    {
        ArgumentNullException.ThrowIfNull(prefix);
        if (prefix.Length == 0)
        {
            return "";
        }

        var trimmed = prefix.EndsWith(StorageKey.Separator) ? prefix[..^1] : prefix;
        return trimmed.Length > 0 && trimmed.Length <= MaxKeyPrefixLength && StorageKey.IsValid(trimmed)
            ? trimmed + StorageKey.Separator
            : null;
    }

    public static bool IsValidBucket(string bucket)
    {
        ArgumentNullException.ThrowIfNull(bucket);
        return bucket.Length is >= 3 and <= 63
               && char.IsAsciiLetterOrDigit(bucket[0])
               && char.IsAsciiLetterOrDigit(bucket[^1])
               && bucket.All(c => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c is '.' or '-' or '_')
               && !bucket.Contains("..", StringComparison.Ordinal);
    }

    private static bool IsValidRegion(string region)
        => region.Length is > 0 and <= 64 && region.All(c => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c == '-');

    private static bool IsStorageClass(string value)
        => value.Length is > 0 and <= 64 && value.All(c => char.IsAsciiLetterUpper(c) || char.IsAsciiDigit(c) || c == '_');

    private static bool IsPrintableToken(string value, int maxLength)
        => value.Length > 0 && value.Length <= maxLength && value.All(c => c is > ' ' and < (char)127);

    private sealed class Reader(JsonObject settings)
    {
        public List<StorageDiagnostic> Errors { get; } = [];

        public List<StorageDiagnostic> Warnings { get; } = [];

        public bool Has(string name) => settings.ContainsKey(name);

        public void Error(string code, string name) => Errors.Add(new StorageDiagnostic(code, Field(name)));

        public void Warning(string code, string name) => Warnings.Add(new StorageDiagnostic(code, Field(name), DiagnosticSeverity.Warning));

        public string? Text(string name)
        {
            if (!settings.TryGetPropertyValue(name, out var node))
            {
                return null;
            }

            if (node is JsonValue value && value.TryGetValue<string>(out var text) && !string.IsNullOrWhiteSpace(text) && text == text.Trim())
            {
                return text;
            }

            Error(S3Codes.SettingInvalid, name);
            return null;
        }

        public bool Flag(string name, bool fallback)
        {
            if (!settings.TryGetPropertyValue(name, out var node))
            {
                return fallback;
            }

            if (node is JsonValue value && value.TryGetValue<bool>(out var flag))
            {
                return flag;
            }

            Error(S3Codes.SettingInvalid, name);
            return fallback;
        }

        public int Number(string name, int fallback, int min, int max)
        {
            if (!settings.TryGetPropertyValue(name, out var node))
            {
                return fallback;
            }

            if (node is JsonValue value
                && value.GetValueKind() == System.Text.Json.JsonValueKind.Number
                && long.TryParse(value.ToJsonString(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var number)
                && number >= min
                && number <= max)
            {
                return (int)number;
            }

            Error(S3Codes.SettingInvalid, name);
            return fallback;
        }

        public T Choice<T>(string name, Dictionary<string, T> choices, T fallback)
        {
            if (!settings.TryGetPropertyValue(name, out var node))
            {
                return fallback;
            }

            if (node is JsonValue value && value.TryGetValue<string>(out var text) && choices.TryGetValue(text, out var choice))
            {
                return choice;
            }

            Error(S3Codes.SettingInvalid, name);
            return fallback;
        }

        public Uri? Endpoint()
        {
            var text = Text(EndpointSetting);
            if (text is null)
            {
                return null;
            }

            if (Uri.TryCreate(text, UriKind.Absolute, out var uri)
                && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp)
                && string.IsNullOrEmpty(uri.UserInfo)
                && string.IsNullOrEmpty(uri.Query)
                && string.IsNullOrEmpty(uri.Fragment)
                && uri.AbsolutePath == "/")
            {
                return uri;
            }

            Error(S3Codes.SettingInvalid, EndpointSetting);
            return null;
        }

        private static string Field(string name) => string.Create(CultureInfo.InvariantCulture, $"settings.{name}");
    }
}

public sealed record S3SettingsResult(
    S3Settings? Settings,
    IReadOnlyList<StorageDiagnostic> Errors,
    IReadOnlyList<StorageDiagnostic> Warnings);
