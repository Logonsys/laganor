using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Laganor.Core.Configuration;
using Laganor.Core.Storage;

namespace Laganor.Storage.AzureBlob;

public enum AzureBlobAuthentication
{
    SharedKey,
    Sas,
    ManagedIdentity,
    WorkloadIdentity,
    ClientSecret,
}

public enum AzureBlobAccessTier
{
    Hot,
    Cool,
    Cold,
    Archive,
}

public enum AzureBlobImmutability
{
    None,
    Unlocked,
    Locked,
}

public sealed record AzureBlobSettings
{
    public const string AccountNameSetting = "accountName";
    public const string EndpointSuffixSetting = "endpointSuffix";
    public const string ServiceUrlSetting = "serviceUrl";
    public const string AllowInsecureHttpSetting = "allowInsecureHttp";
    public const string ContainerSetting = "container";
    public const string PrefixSetting = "prefix";
    public const string AuthenticationSetting = "authentication";
    public const string TenantIdSetting = "tenantId";
    public const string ClientIdSetting = "clientId";
    public const string AuthorityHostSetting = "authorityHost";
    public const string AccessTierSetting = "accessTier";
    public const string BlockSizeBytesSetting = "blockSizeBytes";
    public const string UploadConcurrencySetting = "uploadConcurrency";
    public const string RequestTimeoutSecondsSetting = "requestTimeoutSeconds";
    public const string ImmutabilitySetting = "immutability";
    public const string ImmutabilityDaysSetting = "immutabilityDays";
    public const string EncryptionScopeSetting = "encryptionScope";

    public const string PublicEndpointSuffix = "core.windows.net";
    public const long DefaultBlockSizeBytes = 8L * 1024 * 1024;
    public const long MinBlockSizeBytes = 64L * 1024;
    public const long MaxBlockSizeBytes = 256L * 1024 * 1024;
    public const int DefaultUploadConcurrency = 4;
    public const int MaxUploadConcurrency = 32;
    public const int DefaultRequestTimeoutSeconds = 300;
    public const int MinRequestTimeoutSeconds = 5;
    public const int MaxRequestTimeoutSeconds = 3600;
    public const int MaxImmutabilityDays = 146_000;

    private static readonly string[] _knownSettings =
    [
        AccountNameSetting, EndpointSuffixSetting, ServiceUrlSetting, AllowInsecureHttpSetting, ContainerSetting, PrefixSetting,
        AuthenticationSetting, TenantIdSetting, ClientIdSetting, AuthorityHostSetting, AccessTierSetting, BlockSizeBytesSetting,
        UploadConcurrencySetting, RequestTimeoutSecondsSetting, ImmutabilitySetting, ImmutabilityDaysSetting, EncryptionScopeSetting,
    ];

    public static IReadOnlyList<SettingDescriptor> Descriptors() =>
    [
        new(AccountNameSetting, SettingType.Text),
        new(EndpointSuffixSetting, SettingType.Text),
        new(ServiceUrlSetting, SettingType.Url),
        new(AllowInsecureHttpSetting, SettingType.Boolean) { Default = "false" },
        new(ContainerSetting, SettingType.Text) { Required = true },
        new(PrefixSetting, SettingType.Text),
        new(AuthenticationSetting, SettingType.Choice) { Required = true, AllowedValues = [.. _authentications.Keys] },
        new(TenantIdSetting, SettingType.Text),
        new(ClientIdSetting, SettingType.Text),
        new(AuthorityHostSetting, SettingType.Url),
        new(AccessTierSetting, SettingType.Choice) { AllowedValues = [.. _tiers.Keys] },
        new(BlockSizeBytesSetting, SettingType.WholeNumber) { Default = "8388608", Minimum = MinBlockSizeBytes, Maximum = MaxBlockSizeBytes },
        new(UploadConcurrencySetting, SettingType.WholeNumber) { Default = "4", Minimum = 1, Maximum = MaxUploadConcurrency },
        new(RequestTimeoutSecondsSetting, SettingType.WholeNumber) { Default = "300", Minimum = MinRequestTimeoutSeconds, Maximum = MaxRequestTimeoutSeconds },
        new(ImmutabilitySetting, SettingType.Choice) { Default = "none", AllowedValues = [.. _immutabilities.Keys] },
        new(ImmutabilityDaysSetting, SettingType.WholeNumber) { Minimum = 1, Maximum = MaxImmutabilityDays },
        new(EncryptionScopeSetting, SettingType.Text),
    ];

    private static readonly Dictionary<string, AzureBlobAuthentication> _authentications = new(StringComparer.Ordinal)
    {
        ["shared-key"] = AzureBlobAuthentication.SharedKey,
        ["sas"] = AzureBlobAuthentication.Sas,
        ["managed-identity"] = AzureBlobAuthentication.ManagedIdentity,
        ["workload-identity"] = AzureBlobAuthentication.WorkloadIdentity,
        ["client-secret"] = AzureBlobAuthentication.ClientSecret,
    };

    private static readonly Dictionary<string, AzureBlobAccessTier> _tiers = new(StringComparer.Ordinal)
    {
        ["hot"] = AzureBlobAccessTier.Hot,
        ["cool"] = AzureBlobAccessTier.Cool,
        ["cold"] = AzureBlobAccessTier.Cold,
        ["archive"] = AzureBlobAccessTier.Archive,
    };

    private static readonly Dictionary<string, AzureBlobImmutability> _immutabilities = new(StringComparer.Ordinal)
    {
        ["none"] = AzureBlobImmutability.None,
        ["unlocked"] = AzureBlobImmutability.Unlocked,
        ["locked"] = AzureBlobImmutability.Locked,
    };

    public string? AccountName { get; init; }

    public string EndpointSuffix { get; init; } = PublicEndpointSuffix;

    public Uri? ServiceUrl { get; init; }

    public bool AllowInsecureHttp { get; init; }

    public string Container { get; init; } = "";

    public string Prefix { get; init; } = "";

    public AzureBlobAuthentication Authentication { get; init; }

    public string? TenantId { get; init; }

    public string? ClientId { get; init; }

    public Uri? AuthorityHost { get; init; }

    public AzureBlobAccessTier? AccessTier { get; init; }

    public long BlockSizeBytes { get; init; } = DefaultBlockSizeBytes;

    public int UploadConcurrency { get; init; } = DefaultUploadConcurrency;

    public TimeSpan RequestTimeout { get; init; } = TimeSpan.FromSeconds(DefaultRequestTimeoutSeconds);

    public AzureBlobImmutability Immutability { get; init; }

    public int? ImmutabilityDays { get; init; }

    public string? EncryptionScope { get; init; }

    public Uri ServiceUri => ServiceUrl ?? new UriBuilder(Uri.UriSchemeHttps, $"{AccountName}.blob.{EndpointSuffix}").Uri;

    public long MemoryBoundBytes => BlockSizeBytes * UploadConcurrency;

    public static string AuthenticationName(AzureBlobAuthentication authentication)
        => _authentications.First(pair => pair.Value == authentication).Key;

    public static string AccessTierName(AzureBlobAccessTier tier) => _tiers.First(pair => pair.Value == tier).Key;

    public static string ImmutabilityName(AzureBlobImmutability immutability)
        => _immutabilities.First(pair => pair.Value == immutability).Key;

    public static IReadOnlyList<StorageDiagnostic> Validate(JsonObject settings)
    {
        Parse(settings, out var diagnostics);
        return diagnostics;
    }

    public static AzureBlobSettings? Parse(JsonObject settings, out IReadOnlyList<StorageDiagnostic> diagnostics)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var reader = new Reader(settings);
        foreach (var (name, _) in settings)
        {
            if (string.Equals(name, "connectionString", StringComparison.OrdinalIgnoreCase))
            {
                reader.Fail(AzureBlobCodes.ConnectionStringNotAllowed, name);
            }
            else if (!_knownSettings.Contains(name, StringComparer.Ordinal))
            {
                reader.Fail(AzureBlobCodes.UnknownSetting, name);
            }
        }

        var accountName = reader.String(AccountNameSetting);
        var endpointSuffix = reader.String(EndpointSuffixSetting);
        var serviceUrlText = reader.String(ServiceUrlSetting);
        var allowInsecureHttp = reader.Boolean(AllowInsecureHttpSetting) ?? false;
        var authentication = reader.Choice(AuthenticationSetting, _authentications, AzureBlobCodes.AuthenticationInvalid);

        if (accountName is not null && !IsValidAccountName(accountName))
        {
            reader.Fail(AzureBlobCodes.AccountInvalid, AccountNameSetting);
        }

        if (endpointSuffix is not null && !IsValidHostName(endpointSuffix))
        {
            reader.Fail(AzureBlobCodes.EndpointSuffixInvalid, EndpointSuffixSetting);
        }

        Uri? serviceUrl = null;
        if (serviceUrlText is not null)
        {
            serviceUrl = ReadServiceUrl(serviceUrlText, allowInsecureHttp, reader);
        }
        else if (accountName is null && !reader.Has(AccountNameSetting))
        {
            reader.Fail(AzureBlobCodes.AccountRequired, AccountNameSetting);
        }

        if (serviceUrlText is not null && endpointSuffix is not null)
        {
            reader.Fail(AzureBlobCodes.EndpointSuffixInvalid, EndpointSuffixSetting);
        }

        var container = reader.String(ContainerSetting);
        if (container is null)
        {
            if (!reader.Has(ContainerSetting))
            {
                reader.Fail(AzureBlobCodes.ContainerRequired, ContainerSetting);
            }
        }
        else if (!IsValidContainerName(container))
        {
            reader.Fail(AzureBlobCodes.ContainerInvalid, ContainerSetting);
        }

        var prefix = reader.String(PrefixSetting);
        var normalizedPrefix = prefix is null ? "" : NormalizePrefix(prefix);
        if (normalizedPrefix is null)
        {
            reader.Fail(AzureBlobCodes.PrefixInvalid, PrefixSetting);
        }

        if (!reader.Has(AuthenticationSetting))
        {
            reader.Fail(AzureBlobCodes.AuthenticationRequired, AuthenticationSetting);
        }

        var tenantId = reader.String(TenantIdSetting);
        var clientId = reader.String(ClientIdSetting);
        if (tenantId is not null && !IsValidTenant(tenantId))
        {
            reader.Fail(AzureBlobCodes.TenantInvalid, TenantIdSetting);
        }

        if (clientId is not null && !Guid.TryParseExact(clientId, "D", out _))
        {
            reader.Fail(AzureBlobCodes.ClientIdInvalid, ClientIdSetting);
        }

        switch (authentication)
        {
            case AzureBlobAuthentication.SharedKey when accountName is null && !reader.Has(AccountNameSetting):
                reader.Fail(AzureBlobCodes.AccountRequired, AccountNameSetting);
                break;
            case AzureBlobAuthentication.WorkloadIdentity or AzureBlobAuthentication.ClientSecret:
                if (!reader.Has(TenantIdSetting))
                {
                    reader.Fail(AzureBlobCodes.TenantRequired, TenantIdSetting);
                }

                if (!reader.Has(ClientIdSetting))
                {
                    reader.Fail(AzureBlobCodes.ClientIdRequired, ClientIdSetting);
                }

                break;
            case AzureBlobAuthentication.SharedKey or AzureBlobAuthentication.Sas:
                if (reader.Has(TenantIdSetting))
                {
                    reader.Fail(AzureBlobCodes.ClientIdNotApplicable, TenantIdSetting);
                }

                if (reader.Has(ClientIdSetting))
                {
                    reader.Fail(AzureBlobCodes.ClientIdNotApplicable, ClientIdSetting);
                }

                break;
        }

        Uri? authorityHost = null;
        var authorityText = reader.String(AuthorityHostSetting);
        if (authorityText is not null)
        {
            if (Uri.TryCreate(authorityText, UriKind.Absolute, out var parsed)
                && parsed.Scheme == Uri.UriSchemeHttps
                && string.IsNullOrEmpty(parsed.UserInfo)
                && string.IsNullOrEmpty(parsed.Query)
                && string.IsNullOrEmpty(parsed.Fragment))
            {
                authorityHost = parsed;
            }
            else
            {
                reader.Fail(AzureBlobCodes.AuthorityHostInvalid, AuthorityHostSetting);
            }
        }

        var tier = reader.Choice(AccessTierSetting, _tiers, AzureBlobCodes.AccessTierInvalid);

        var blockSize = reader.Integer(BlockSizeBytesSetting, AzureBlobCodes.BlockSizeInvalid, MinBlockSizeBytes, MaxBlockSizeBytes);
        var concurrency = reader.Integer(UploadConcurrencySetting, AzureBlobCodes.UploadConcurrencyInvalid, 1, MaxUploadConcurrency);
        var timeout = reader.Integer(
            RequestTimeoutSecondsSetting, AzureBlobCodes.RequestTimeoutInvalid, MinRequestTimeoutSeconds, MaxRequestTimeoutSeconds);

        var immutability = reader.Choice(ImmutabilitySetting, _immutabilities, AzureBlobCodes.ImmutabilityInvalid) ?? AzureBlobImmutability.None;
        var days = reader.Integer(ImmutabilityDaysSetting, AzureBlobCodes.ImmutabilityDaysInvalid, 1, MaxImmutabilityDays);
        if (immutability != AzureBlobImmutability.None && !reader.Has(ImmutabilityDaysSetting))
        {
            reader.Fail(AzureBlobCodes.ImmutabilityDaysRequired, ImmutabilityDaysSetting);
        }
        else if (immutability == AzureBlobImmutability.None && reader.Has(ImmutabilityDaysSetting))
        {
            reader.Fail(AzureBlobCodes.ImmutabilityDaysInvalid, ImmutabilityDaysSetting);
        }

        var encryptionScope = reader.String(EncryptionScopeSetting);
        if (encryptionScope is not null && !IsValidEncryptionScope(encryptionScope))
        {
            reader.Fail(AzureBlobCodes.EncryptionScopeInvalid, EncryptionScopeSetting);
        }

        diagnostics = reader.Diagnostics;
        if (diagnostics.Count > 0)
        {
            return null;
        }

        return new AzureBlobSettings
        {
            AccountName = accountName,
            EndpointSuffix = endpointSuffix ?? PublicEndpointSuffix,
            ServiceUrl = serviceUrl,
            AllowInsecureHttp = allowInsecureHttp,
            Container = container!,
            Prefix = normalizedPrefix!,
            Authentication = authentication!.Value,
            TenantId = tenantId,
            ClientId = clientId,
            AuthorityHost = authorityHost,
            AccessTier = tier,
            BlockSizeBytes = blockSize ?? DefaultBlockSizeBytes,
            UploadConcurrency = (int)(concurrency ?? DefaultUploadConcurrency),
            RequestTimeout = TimeSpan.FromSeconds(timeout ?? DefaultRequestTimeoutSeconds),
            Immutability = immutability,
            ImmutabilityDays = (int?)days,
            EncryptionScope = encryptionScope,
        };
    }

    public static bool IsValidAccountName(string name)
        => name.Length is >= 3 and <= 24 && name.All(c => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c));

    public static bool IsValidContainerName(string name)
    {
        if (name.Length is < 3 or > 63 || name == "$root")
        {
            return name == "$root";
        }

        return name.All(c => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c == '-')
               && name[0] != '-'
               && name[^1] != '-'
               && !name.Contains("--", StringComparison.Ordinal);
    }

    public static bool IsValidEncryptionScope(string name)
        => name.Length is >= 3 and <= 63 && name.All(char.IsAsciiLetterOrDigit);

    public static string? NormalizePrefix(string prefix)
    {
        ArgumentNullException.ThrowIfNull(prefix);
        var trimmed = prefix.EndsWith(StorageKey.Separator) ? prefix[..^1] : prefix;
        if (trimmed.Length == 0)
        {
            return prefix.Length == 0 ? "" : null;
        }

        return StorageKey.IsValid(trimmed) && AzureBlobNames.IsSupportedKey(trimmed) ? trimmed : null;
    }

    private static Uri? ReadServiceUrl(string text, bool allowInsecureHttp, Reader reader)
    {
        if (!Uri.TryCreate(text, UriKind.Absolute, out var url) || (url.Scheme != Uri.UriSchemeHttps && url.Scheme != Uri.UriSchemeHttp))
        {
            reader.Fail(AzureBlobCodes.ServiceUrlInvalid, ServiceUrlSetting);
            return null;
        }

        if (!string.IsNullOrEmpty(url.UserInfo) || !string.IsNullOrEmpty(url.Query) || text.Contains('?', StringComparison.Ordinal))
        {
            reader.Fail(AzureBlobCodes.ServiceUrlHasCredentials, ServiceUrlSetting);
            return null;
        }

        if (!string.IsNullOrEmpty(url.Fragment))
        {
            reader.Fail(AzureBlobCodes.ServiceUrlInvalid, ServiceUrlSetting);
            return null;
        }

        if (url.Scheme == Uri.UriSchemeHttp && !allowInsecureHttp)
        {
            reader.Fail(AzureBlobCodes.InsecureEndpoint, ServiceUrlSetting);
            return null;
        }

        return url;
    }

    private static bool IsValidHostName(string host)
        => host.Length is > 0 and <= 253
           && Uri.CheckHostName(host) == UriHostNameType.Dns
           && !host.StartsWith('.')
           && !host.EndsWith('.');

    private static bool IsValidTenant(string tenant)
        => Guid.TryParseExact(tenant, "D", out _) || (IsValidHostName(tenant) && tenant.Contains('.', StringComparison.Ordinal));

    private sealed class Reader(JsonObject settings)
    {
        private readonly List<StorageDiagnostic> _diagnostics = [];

        public IReadOnlyList<StorageDiagnostic> Diagnostics => _diagnostics;

        public void Fail(string code, string setting)
        {
            var field = $"settings.{setting}";
            if (!_diagnostics.Any(d => d.Field == field))
            {
                _diagnostics.Add(new StorageDiagnostic(code, field));
            }
        }

        public bool Has(string setting) => settings.TryGetPropertyValue(setting, out var node) && node is not null;

        public string? String(string setting)
        {
            if (!settings.TryGetPropertyValue(setting, out var node) || node is null)
            {
                return null;
            }

            if (node is JsonValue value && value.GetValueKind() == JsonValueKind.String && value.GetValue<string>() is { } text)
            {
                if (!string.IsNullOrWhiteSpace(text) && text.Trim() == text)
                {
                    return text;
                }
            }

            Fail(AzureBlobCodes.SettingInvalid, setting);
            return null;
        }

        public bool? Boolean(string setting)
        {
            if (!settings.TryGetPropertyValue(setting, out var node) || node is null)
            {
                return null;
            }

            if (node is JsonValue value && value.GetValueKind() is JsonValueKind.True or JsonValueKind.False)
            {
                return value.GetValue<bool>();
            }

            Fail(AzureBlobCodes.SettingInvalid, setting);
            return null;
        }

        public long? Integer(string setting, string code, long minimum, long maximum)
        {
            if (!settings.TryGetPropertyValue(setting, out var node) || node is null)
            {
                return null;
            }

            if (node is JsonValue value
                && value.GetValueKind() == JsonValueKind.Number
                && long.TryParse(value.ToJsonString(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var number)
                && number >= minimum
                && number <= maximum)
            {
                return number;
            }

            Fail(code, setting);
            return null;
        }

        public T? Choice<T>(string setting, Dictionary<string, T> choices, string code)
            where T : struct
        {
            if (!settings.TryGetPropertyValue(setting, out var node) || node is null)
            {
                return null;
            }

            if (node is JsonValue value
                && value.GetValueKind() == JsonValueKind.String
                && choices.TryGetValue(value.GetValue<string>(), out var choice))
            {
                return choice;
            }

            Fail(code, setting);
            return null;
        }
    }
}

internal static class AzureBlobNames
{
    public const int MaxBlobNameLength = 1024;

    public static bool IsSupportedKey(string key)
        => key.Split(StorageKey.Separator).All(segment => !segment.EndsWith('.'));
}
