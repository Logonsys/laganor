using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Laganor.Core.Storage;

namespace Laganor.Storage.Sftp;

public enum SftpAuthentication
{
    Password,
    PrivateKey,
}

public static class SftpCodes
{
    public const string UnknownSetting = "sftp.unknown-setting";
    public const string SettingInvalid = "sftp.setting-invalid";
    public const string HostRequired = "sftp.host-required";
    public const string UserNameRequired = "sftp.user-name-required";
    public const string RootRequired = "sftp.root-required";
    public const string RootNotAbsolute = "sftp.root-not-absolute";
    public const string HostKeyNotPinned = "sftp.host-key-not-pinned";
    public const string HostKeyInvalid = "sftp.host-key-invalid";
    public const string HostKeyMismatch = "sftp.host-key-mismatch";
    public const string AuthenticationFailed = "sftp.authentication-failed";
    public const string PrivateKeyInvalid = "sftp.private-key-invalid";
    public const string Unreachable = "sftp.unreachable";
    public const string RootMissing = "sftp.root-missing";
    public const string UnsupportedKey = "sftp.unsupported-key";
    public const string RequestFailed = "sftp.request-failed";
    public const string PermissionsBroad = "sftp.permissions-broad";
    public const string ReasonOthersWrite = "sftp.reason-others-write";
    public const string ReasonGroupWrite = "sftp.reason-group-write";
}

public sealed record SftpSettings
{
    public const string HostSetting = "host";
    public const string PortSetting = "port";
    public const string UserNameSetting = "userName";
    public const string AuthenticationSetting = "authentication";
    public const string RootSetting = "root";
    public const string HostKeyFingerprintSetting = "hostKeyFingerprint";
    public const string ConnectTimeoutSecondsSetting = "connectTimeoutSeconds";

    public const string PasswordSecret = "password";
    public const string PrivateKeySecret = "private-key";
    public const string PassphraseSecret = "passphrase";

    public const int DefaultPort = 22;
    public const int DefaultConnectTimeoutSeconds = 30;
    public const int MinConnectTimeoutSeconds = 5;
    public const int MaxConnectTimeoutSeconds = 300;
    public const int MaxRootLength = 1024;
    public const string FingerprintPrefix = "SHA256:";

    private static readonly string[] _known =
    [
        HostSetting, PortSetting, UserNameSetting, AuthenticationSetting, RootSetting, HostKeyFingerprintSetting, ConnectTimeoutSecondsSetting,
    ];

    private static readonly Dictionary<string, SftpAuthentication> _authentications = new(StringComparer.Ordinal)
    {
        ["password"] = SftpAuthentication.Password,
        ["private-key"] = SftpAuthentication.PrivateKey,
    };

    public string Host { get; init; } = "";

    public int Port { get; init; } = DefaultPort;

    public string UserName { get; init; } = "";

    public SftpAuthentication Authentication { get; init; }

    public string Root { get; init; } = "/";

    public string? HostKeyFingerprint { get; init; }

    public TimeSpan ConnectTimeout { get; init; } = TimeSpan.FromSeconds(DefaultConnectTimeoutSeconds);

    public static IReadOnlyList<string> AuthenticationNames => [.. _authentications.Keys];

    public static SftpSettings? Parse(JsonObject settings, out IReadOnlyList<StorageDiagnostic> diagnostics, bool requirePinnedKey = true)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var errors = new List<StorageDiagnostic>();
        void Fail(string code, string name)
        {
            var field = "settings." + name;
            if (!errors.Any(e => e.Field == field))
            {
                errors.Add(new StorageDiagnostic(code, field));
            }
        }

        foreach (var (name, _) in settings)
        {
            if (!_known.Contains(name, StringComparer.Ordinal))
            {
                Fail(SftpCodes.UnknownSetting, name);
            }
        }

        var host = Text(settings, HostSetting, Fail);
        if (host is null)
        {
            Fail(SftpCodes.HostRequired, HostSetting);
        }
        else if (Uri.CheckHostName(host) == UriHostNameType.Unknown || host.Length > 253)
        {
            Fail(SftpCodes.SettingInvalid, HostSetting);
        }

        var port = Number(settings, PortSetting, DefaultPort, 1, 65535, Fail);
        var user = Text(settings, UserNameSetting, Fail);
        if (user is null)
        {
            Fail(SftpCodes.UserNameRequired, UserNameSetting);
        }
        else if (user.Length > 256 || user.Any(char.IsControl))
        {
            Fail(SftpCodes.SettingInvalid, UserNameSetting);
        }

        var authentication = SftpAuthentication.Password;
        if (Text(settings, AuthenticationSetting, Fail) is { } authText)
        {
            if (_authentications.TryGetValue(authText, out var parsed))
            {
                authentication = parsed;
            }
            else
            {
                Fail(SftpCodes.SettingInvalid, AuthenticationSetting);
            }
        }

        var root = Text(settings, RootSetting, Fail);
        string? normalizedRoot = null;
        if (root is null)
        {
            Fail(SftpCodes.RootRequired, RootSetting);
        }
        else
        {
            normalizedRoot = NormalizeRoot(root);
            if (normalizedRoot is null)
            {
                Fail(SftpCodes.RootNotAbsolute, RootSetting);
            }
        }

        var fingerprint = Text(settings, HostKeyFingerprintSetting, Fail);
        if (fingerprint is null)
        {
            if (requirePinnedKey)
            {
                Fail(SftpCodes.HostKeyNotPinned, HostKeyFingerprintSetting);
            }
        }
        else if (NormalizeFingerprint(fingerprint) is null)
        {
            Fail(SftpCodes.HostKeyInvalid, HostKeyFingerprintSetting);
        }

        var timeout = Number(settings, ConnectTimeoutSecondsSetting, DefaultConnectTimeoutSeconds, MinConnectTimeoutSeconds, MaxConnectTimeoutSeconds, Fail);
        diagnostics = errors;
        if (errors.Count > 0)
        {
            return null;
        }

        return new SftpSettings
        {
            Host = host!,
            Port = port,
            UserName = user!,
            Authentication = authentication,
            Root = normalizedRoot!,
            HostKeyFingerprint = fingerprint is null ? null : NormalizeFingerprint(fingerprint),
            ConnectTimeout = TimeSpan.FromSeconds(timeout),
        };
    }

    public static string? NormalizeRoot(string root)
    {
        ArgumentNullException.ThrowIfNull(root);
        if (!root.StartsWith('/') || root.Length > MaxRootLength || root.Contains('\\', StringComparison.Ordinal) || root.Any(char.IsControl))
        {
            return null;
        }

        var segments = root.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Any(s => s is "." or ".."))
        {
            return null;
        }

        return "/" + string.Join('/', segments);
    }

    public static string? NormalizeFingerprint(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        var body = value.StartsWith(FingerprintPrefix, StringComparison.Ordinal) ? value[FingerprintPrefix.Length..] : value;
        body = body.TrimEnd('=');
        if (body.Length != 43 || !body.All(c => char.IsAsciiLetterOrDigit(c) || c is '+' or '/'))
        {
            return null;
        }

        return FingerprintPrefix + body;
    }

    private static string? Text(JsonObject settings, string name, Action<string, string> fail)
    {
        if (!settings.TryGetPropertyValue(name, out var node) || node is null)
        {
            return null;
        }

        if (node is JsonValue value && value.GetValueKind() == JsonValueKind.String && value.GetValue<string>() is { } text
            && !string.IsNullOrWhiteSpace(text) && text.Trim() == text)
        {
            return text;
        }

        fail(SftpCodes.SettingInvalid, name);
        return null;
    }

    private static int Number(JsonObject settings, string name, int fallback, int min, int max, Action<string, string> fail)
    {
        if (!settings.TryGetPropertyValue(name, out var node) || node is null)
        {
            return fallback;
        }

        if (node is JsonValue value
            && value.GetValueKind() == JsonValueKind.Number
            && long.TryParse(value.ToJsonString(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var number)
            && number >= min
            && number <= max)
        {
            return (int)number;
        }

        fail(SftpCodes.SettingInvalid, name);
        return fallback;
    }
}
