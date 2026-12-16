using System.Text.Json.Serialization;

namespace Laganor.Core.Configuration;

public sealed class MailServerOptions
{
    public const string PasswordSecretName = "mail-server-password";
    public const int DefaultPort = 587;
    public const int MaxHostLength = 255;
    public const int MaxAddressLength = 320;
    public const string SecurityStartTls = "starttls";
    public const string SecurityTls = "tls";
    public const string SecurityNone = "none";

    public static IReadOnlyList<string> SecurityModes { get; } = [SecurityStartTls, SecurityTls, SecurityNone];

    public string? Host { get; set; }

    public int Port { get; set; } = DefaultPort;

    public string Security { get; set; } = SecurityStartTls;

    public string? User { get; set; }

    public string? From { get; set; }

    [JsonIgnore]
    public bool IsConfigured => !string.IsNullOrWhiteSpace(Host) && !string.IsNullOrWhiteSpace(From);
}
