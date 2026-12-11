using System.Diagnostics.CodeAnalysis;
using System.Text.Json.Nodes;
using Laganor.Core.Configuration;

namespace Laganor.Core.Secrets.External;

public sealed class SecretSource
{
    public const int MaxIdLength = 32;
    public const int MaxNameLength = 128;
    public const int MaxKindLength = 32;
    public const int DefaultRefreshMinutes = 15;
    public const int MinRefreshMinutes = 1;
    public const int MaxRefreshMinutes = 1440;
    public const int DefaultMaxStaleHours = 24;
    public const int MaxMaxStaleHours = 720;

    public string Id { get; set; } = "";

    public string Name { get; set; } = "";

    public string Kind { get; set; } = "";

    public JsonObject Settings { get; set; } = [];

    public bool Enabled { get; set; } = true;

    public int RefreshMinutes { get; set; } = DefaultRefreshMinutes;

    public int MaxStaleHours { get; set; } = DefaultMaxStaleHours;

    public string DisplayName => string.IsNullOrWhiteSpace(Name) ? Id : Name;

    public TimeSpan RefreshInterval => TimeSpan.FromMinutes(RefreshMinutes);

    public TimeSpan MaxStale => TimeSpan.FromHours(MaxStaleHours);

    public static bool IsValidId([NotNullWhen(true)] string? id) => id is not null && ServerProfile.IsValidId(id) && id.Length <= MaxIdLength;

    public string? GetString(string setting)
        => Settings.TryGetPropertyValue(setting, out var node) && node is JsonValue value && value.TryGetValue<string>(out var text) && !string.IsNullOrWhiteSpace(text)
            ? text.Trim()
            : null;

    public bool? GetBoolean(string setting)
        => Settings.TryGetPropertyValue(setting, out var node) && node is JsonValue value && value.TryGetValue<bool>(out var flag)
            ? flag
            : null;

    public SecretSource Clone() => new()
    {
        Id = Id,
        Name = Name,
        Kind = Kind,
        Settings = (JsonObject)Settings.DeepClone(),
        Enabled = Enabled,
        RefreshMinutes = RefreshMinutes,
        MaxStaleHours = MaxStaleHours,
    };
}

public enum SecretSourceFieldKind
{
    Text,
    Url,
    Secret,
    SecretText,
    Choice,
    Switch,
    Certificate,
}

public sealed record SecretSourceField(string Name, SecretSourceFieldKind Kind)
{
    public bool Required { get; init; }

    public string? Default { get; init; }

    public IReadOnlyList<string> Choices { get; init; } = [];

    public bool Advanced { get; init; }

    public string? VisibleWhen { get; init; }

    public bool IsSecret => Kind is SecretSourceFieldKind.Secret or SecretSourceFieldKind.SecretText;

    public bool IsVisible(Func<string, string?> value)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (VisibleWhen is null)
        {
            return true;
        }

        var cut = VisibleWhen.IndexOf('=', StringComparison.Ordinal);
        if (cut <= 0)
        {
            return true;
        }

        var current = value(VisibleWhen[..cut]);
        return VisibleWhen[(cut + 1)..].Split('|').Contains(current ?? "", StringComparer.Ordinal);
    }
}

public sealed record SecretSourceDescription
{
    public int DisplayOrder { get; init; } = 1000;

    public IReadOnlyList<SecretSourceField> Fields { get; init; } = [];

    public bool PathHasVersion { get; init; }

    public bool FieldRequired { get; init; }
}

public sealed record SecretSourceDiagnostic(string Code, string? Field = null);

public sealed record FetchedSecret(byte[] Value, string? Version);

public interface ISecretSourceCredentials
{
    string? GetString(string name);
}

public interface ISecretSourceProvider
{
    string Kind { get; }

    SecretSourceDescription Description { get; }

    IReadOnlyList<string> SecretNames => [.. Description.Fields.Where(f => f.IsSecret).Select(f => f.Name)];

    IReadOnlyList<SecretSourceDiagnostic> Validate(SecretSource source);

    SecretSourceDiagnostic? ValidatePath(string path) => null;

    Task<FetchedSecret> FetchAsync(
        SecretSource source,
        string path,
        ISecretSourceCredentials credentials,
        CancellationToken cancellationToken = default);
}

public static class SecretSourceErrors
{
    public const string Namespace = "secrets";
    public const string Denied = "secrets.access-denied";
    public const string NotFound = "secrets.secret-not-found";
    public const string Unreachable = "secrets.source-unreachable";
    public const string InvalidResponse = "secrets.invalid-response";
    public const string FieldNotFound = "secrets.field-not-found";
    public const string FieldRequired = "secrets.field-required";
    public const string NotText = "secrets.value-not-text";
    public const string TooLarge = "secrets.value-too-large";
    public const string Unavailable = "secrets.value-unavailable";
    public const string SourceDisabled = "secrets.source-disabled";
    public const string SourceUnknown = "secrets.source-unknown";
    public const string SourceInUse = "secrets.source-in-use";
    public const string ReadOnly = "secrets.reference-read-only";
    public const string UnknownKind = "secrets.unknown-kind";
    public const string SettingRequired = "secrets.setting-required";
    public const string SettingInvalid = "secrets.setting-invalid";
    public const string InsecureAddress = "secrets.insecure-address";
    public const string SecretValueNotAllowed = "secrets.secret-value-not-allowed";
    public const string PathInvalid = "secrets.path-invalid";
    public const string Failed = "secrets.failed";
}

public enum SecretFetchFailure
{
    Denied,
    NotFound,
    Unreachable,
    Invalid,
}

public sealed class SecretSourceException : Exception
{
    public SecretSourceException()
    {
    }

    public SecretSourceException(string message)
        : base(message)
    {
    }

    public SecretSourceException(string message, Exception innerException)
        : base(message, innerException)
    {
    }

    public SecretSourceException(SecretFetchFailure failure, string code, string message, Exception? innerException = null)
        : base(message, innerException)
    {
        Failure = failure;
        Code = code;
    }

    public SecretFetchFailure Failure { get; } = SecretFetchFailure.Invalid;

    public string Code { get; } = SecretSourceErrors.Failed;

    public bool IsAuthoritative => Failure is SecretFetchFailure.Denied or SecretFetchFailure.NotFound;
}

public static class SecretSourceSecretNames
{
    public const string Prefix = "secretsrc-";

    public static string For(string sourceId, string field)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceId);
        ArgumentException.ThrowIfNullOrWhiteSpace(field);
        return Prefix + sourceId + "-" + field.ToLowerInvariant();
    }
}

public static class SecretSourceAddresses
{
    public static bool TryParse(string? value, [NotNullWhen(true)] out Uri? address)
    {
        address = null;
        if (string.IsNullOrWhiteSpace(value) || !Uri.TryCreate(value.Trim(), UriKind.Absolute, out var parsed))
        {
            return false;
        }

        if (parsed.Scheme != Uri.UriSchemeHttps && parsed.Scheme != Uri.UriSchemeHttp)
        {
            return false;
        }

        address = parsed;
        return true;
    }

    public static bool IsSecure(Uri address)
    {
        ArgumentNullException.ThrowIfNull(address);
        return address.Scheme == Uri.UriSchemeHttps || address.IsLoopback;
    }

    public static SecretSourceDiagnostic? Check(string? value, string field, bool required)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return required ? new SecretSourceDiagnostic(SecretSourceErrors.SettingRequired, field) : null;
        }

        if (!TryParse(value, out var address))
        {
            return new SecretSourceDiagnostic(SecretSourceErrors.SettingInvalid, field);
        }

        return IsSecure(address) ? null : new SecretSourceDiagnostic(SecretSourceErrors.InsecureAddress, field);
    }
}
