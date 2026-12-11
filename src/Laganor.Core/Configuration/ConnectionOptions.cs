namespace Laganor.Core.Configuration;

public sealed class ConnectionOptions
{
    public string Host { get; set; } = "localhost";

    public int? Port { get; set; }

    public string? UserName { get; set; }

    public string? PasswordSecretName { get; set; }

    public int ConnectTimeoutSeconds { get; set; } = 15;

    public ConnectionOptions Clone() => (ConnectionOptions)MemberwiseClone();
}
