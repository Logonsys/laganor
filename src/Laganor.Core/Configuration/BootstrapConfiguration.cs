using System.Collections;
using System.Globalization;
using System.Text.Json;

namespace Laganor.Core.Configuration;

public static class BootstrapErrors
{
    public const string FileUnreadable = "core.bootstrap-file-unreadable";
    public const string FileInvalid = "core.bootstrap-file-invalid";
    public const string UnknownKey = "core.bootstrap-unknown-key";
    public const string ValueInvalid = "core.bootstrap-value-invalid";
}

public sealed class BootstrapConfigurationException : Exception
{
    public BootstrapConfigurationException()
    {
    }

    public BootstrapConfigurationException(string message)
        : base(message)
    {
    }

    public BootstrapConfigurationException(string message, Exception innerException)
        : base(message, innerException)
    {
    }

    public BootstrapConfigurationException(string code, string message, string? key = null, Exception? innerException = null)
        : base(message, innerException)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(code);
        Code = code;
        Key = key;
    }

    public string Code { get; } = BootstrapErrors.FileInvalid;

    public string? Key { get; }
}

public static class BootstrapConfiguration
{
    public const string HomeKey = "Home";
    public const string HomeArgument = "--home";
    public const string EnvironmentPrefix = "LAGANOR_";
    public const string EnvironmentSeparator = "__";
    public const string ServerSection = "Server";
    public const string LoggingSection = "Logging";
    public const string SecretsSection = "Secrets";
    public const string PersistenceSection = "Persistence";
    public const string NetworkFileVersionKey = "Version";

    private const string AnySegment = "*";
    private const int MaxFileSize = 1024 * 1024;

    private static readonly string[][] _allowedKeys =
    [
        ["Server", "Listen", AnySegment],
        ["Server", "Tls", "Mode"],
        ["Server", "Tls", "HostNames", AnySegment],
        ["Server", "Tls", "CertificatePath"],
        ["Server", "Tls", "KeyPath"],
        ["Server", "Tls", "PasswordFile"],
        ["Server", "Proxy", "KnownProxies", AnySegment],
        ["Server", "Proxy", "KnownNetworks", AnySegment],
        ["Server", "ShutdownGracePeriod"],
        ["Logging", "Level"],
        ["Logging", "Overrides", AnySegment],
        ["Logging", "Console", "Format"],
        ["Logging", "File", "Enabled"],
        ["Logging", "File", "MaxFileSizeBytes"],
        ["Logging", "File", "RetainedFileCount"],
        ["Logging", "File", "RetainedDays"],
        ["Logging", "EventLog", "Enabled"],
        ["Logging", "EventLog", "Level"],
        ["Logging", "Syslog", "Host"],
        ["Logging", "Syslog", "Port"],
        ["Logging", "Syslog", "Protocol"],
        ["Logging", "Syslog", "Facility"],
        ["Logging", "Syslog", "Level"],
        ["Secrets", "Protector"],
        ["Secrets", "KeyFile"],
        ["Secrets", "LockTimeout"],
        ["Secrets", "PrivateDirectoryAccounts", AnySegment],
        ["Secrets", "KeyCacheMinutes"],
        ["Secrets", "AwsKms", "KeyId"],
        ["Secrets", "AwsKms", "Region"],
        ["Secrets", "AwsKms", "ServiceUrl"],
        ["Secrets", "AzureKeyVault", "KeyId"],
        ["Secrets", "AzureKeyVault", "Algorithm"],
        ["Secrets", "HashiCorpTransit", "Address"],
        ["Secrets", "HashiCorpTransit", "Namespace"],
        ["Secrets", "HashiCorpTransit", "Mount"],
        ["Secrets", "HashiCorpTransit", "KeyName"],
        ["Secrets", "HashiCorpTransit", "TokenFile"],
        ["Secrets", "HashiCorpTransit", "AuthMount"],
        ["Secrets", "HashiCorpTransit", "RoleId"],
        ["Secrets", "HashiCorpTransit", "SecretIdFile"],
        ["Secrets", "HashiCorpTransit", "CaFile"],
        ["Secrets", "GcpKms", "KeyName"],
        ["Persistence", "DatabasePath"],
        ["Persistence", "BusyTimeout"],
    ];

    private static readonly string[][] _networkFileKeys =
    [
        ["Server", "Listen", AnySegment],
        ["Server", "Tls", "Mode"],
        ["Server", "Tls", "HostNames", AnySegment],
        ["Server", "Tls", "CertificatePath"],
        ["Server", "Tls", "KeyPath"],
        ["Server", "Tls", "PasswordFile"],
        ["Server", "Proxy", "KnownProxies", AnySegment],
        ["Server", "Proxy", "KnownNetworks", AnySegment],
    ];

    public static IReadOnlyList<string> Sections { get; } = [ServerSection, LoggingSection, SecretsSection, PersistenceSection];

    public static bool IsNetworkFileKey(string key)
    {
        ArgumentNullException.ThrowIfNull(key);
        var segments = key.Split(':');
        return _networkFileKeys.Any(pattern => Matches(pattern, segments));
    }

    public static IReadOnlyDictionary<string, string?> ReadNetworkFile(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var values = ReadJson(path, "network configuration file");
        values.Remove(NetworkFileVersionKey);
        foreach (var (key, value) in values)
        {
            var segments = key.Split(':');
            var prefix = value is null && _networkFileKeys.Any(pattern => pattern.Length > segments.Length && Matches(pattern[..segments.Length], segments));
            if (!IsNetworkFileKey(key) && !prefix)
            {
                throw UnknownKey(key, path);
            }
        }

        return values;
    }

    public static bool IsAllowedKey(string key)
    {
        ArgumentNullException.ThrowIfNull(key);
        var segments = key.Split(':');
        return _allowedKeys.Any(pattern => Matches(pattern, segments));
    }

    public static bool IsSectionPrefix(string key)
    {
        ArgumentNullException.ThrowIfNull(key);
        var segments = key.Split(':');
        return _allowedKeys.Any(pattern => pattern.Length > segments.Length && Matches(pattern[..segments.Length], segments));
    }

    public static bool IsInKnownSection(string key)
    {
        ArgumentNullException.ThrowIfNull(key);
        var first = key.Split(':')[0];
        return Sections.Contains(first, StringComparer.OrdinalIgnoreCase);
    }

    public static IReadOnlyDictionary<string, string?> ReadFile(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var values = ReadJson(path, "bootstrap configuration file");
        foreach (var (key, value) in values)
        {
            if (!IsAllowedKey(key) && !(value is null && IsSectionPrefix(key)))
            {
                throw UnknownKey(key, path);
            }
        }

        return values;
    }

    private static Dictionary<string, string?> ReadJson(string path, string label)
    {
        byte[] content;
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists)
            {
                return new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
            }

            if (info.Length > MaxFileSize)
            {
                throw new BootstrapConfigurationException(
                    BootstrapErrors.FileInvalid,
                    $"The {label} {path} is larger than {MaxFileSize} bytes.");
            }

            content = File.ReadAllBytes(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new BootstrapConfigurationException(
                BootstrapErrors.FileUnreadable,
                $"The {label} {path} cannot be read ({ex.GetType().Name}).",
                innerException: ex);
        }

        var values = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        try
        {
            using var document = JsonDocument.Parse(content, new JsonDocumentOptions
            {
                CommentHandling = JsonCommentHandling.Skip,
                AllowTrailingCommas = true,
                MaxDepth = 16,
            });
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                throw new BootstrapConfigurationException(
                    BootstrapErrors.FileInvalid,
                    $"The {label} {path} must contain one JSON object.");
            }

            Flatten(document.RootElement, null, values);
        }
        catch (JsonException ex)
        {
            throw new BootstrapConfigurationException(
                BootstrapErrors.FileInvalid,
                $"The {label} {path} is not valid JSON (line {ex.LineNumber + 1}).",
                innerException: ex);
        }

        return values;
    }

    public static IReadOnlyDictionary<string, string?> ReadEnvironment(IDictionary variables)
    {
        ArgumentNullException.ThrowIfNull(variables);

        var values = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        foreach (DictionaryEntry entry in variables)
        {
            if (entry.Key is not string name || !name.StartsWith(EnvironmentPrefix, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var rest = name[EnvironmentPrefix.Length..];
            if (rest.Equals(HomeKey, StringComparison.OrdinalIgnoreCase))
            {
                values[HomeKey] = entry.Value as string;
                continue;
            }

            if (!rest.Contains(EnvironmentSeparator, StringComparison.Ordinal))
            {
                continue;
            }

            var key = rest.Replace(EnvironmentSeparator, ":", StringComparison.Ordinal);
            if (!IsAllowedKey(key))
            {
                throw UnknownKey(key, $"environment variable {name}");
            }

            values[key] = entry.Value as string;
        }

        return values;
    }

    public static void ValidateArguments(IReadOnlyList<string> arguments)
    {
        ArgumentNullException.ThrowIfNull(arguments);

        for (var i = 0; i < arguments.Count; i++)
        {
            var token = arguments[i];
            if (!token.StartsWith("--", StringComparison.Ordinal))
            {
                continue;
            }

            var equals = token.IndexOf('=', StringComparison.Ordinal);
            var key = equals < 0 ? token[2..] : token[2..equals];
            if (IsInKnownSection(key) && !IsAllowedKey(key) && !IsSectionPrefix(key))
            {
                throw UnknownKey(key, "the command line");
            }
        }
    }

    public static TimeSpan? ParseDuration(string key, string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        if (TimeSpan.TryParse(value.Trim(), CultureInfo.InvariantCulture, out var parsed) && parsed > TimeSpan.Zero)
        {
            return parsed;
        }

        throw new BootstrapConfigurationException(
            BootstrapErrors.ValueInvalid,
            $"The bootstrap setting {key} must be a positive duration such as 00:00:30.",
            key);
    }

    public static int ParseMinutes(string key, string? value, int max)
    {
        if (int.TryParse(value?.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var minutes) && minutes >= 0 && minutes <= max)
        {
            return minutes;
        }

        throw new BootstrapConfigurationException(
            BootstrapErrors.ValueInvalid,
            $"The bootstrap setting {key} must be a whole number of minutes from 0 to {max}.",
            key);
    }

    private static BootstrapConfigurationException UnknownKey(string key, string source)
        => new(
            BootstrapErrors.UnknownKey,
            $"The bootstrap setting '{key}' in {source} is not known; see docs/configuration.md for the supported keys.",
            key);

    private static bool Matches(string[] pattern, string[] segments)
    {
        if (pattern.Length != segments.Length)
        {
            return false;
        }

        for (var i = 0; i < pattern.Length; i++)
        {
            if (pattern[i] == AnySegment)
            {
                if (segments[i].Length == 0)
                {
                    return false;
                }

                continue;
            }

            if (!pattern[i].Equals(segments[i], StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        return true;
    }

    private static void Flatten(JsonElement element, string? prefix, Dictionary<string, string?> values)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                if (prefix is not null && !element.EnumerateObject().Any())
                {
                    values[prefix] = null;
                }

                foreach (var property in element.EnumerateObject())
                {
                    Flatten(property.Value, prefix is null ? property.Name : $"{prefix}:{property.Name}", values);
                }

                break;
            case JsonValueKind.Array:
                if (prefix is not null && element.GetArrayLength() == 0)
                {
                    values[prefix] = null;
                }

                var index = 0;
                foreach (var item in element.EnumerateArray())
                {
                    Flatten(item, $"{prefix}:{index.ToString(CultureInfo.InvariantCulture)}", values);
                    index++;
                }

                break;
            case JsonValueKind.Null:
                values[prefix ?? ""] = null;
                break;
            case JsonValueKind.String:
                values[prefix ?? ""] = element.GetString();
                break;
            default:
                values[prefix ?? ""] = element.GetRawText();
                break;
        }
    }
}
