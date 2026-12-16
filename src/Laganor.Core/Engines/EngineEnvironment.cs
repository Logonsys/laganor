namespace Laganor.Core.Engines;

public enum ServerPlatform
{
    Unknown,
    Windows,
    Linux,
}

public sealed record EngineEnvironment
{
    public required string ProductVersion { get; init; }

    public string? Edition { get; init; }

    public string MachineName { get; init; } = "";

    public string LoginName { get; init; } = "";

    public bool IsAdministrator { get; init; }

    public string? ServiceAccount { get; init; }

    public string? Domain { get; init; }

    public ServerPlatform Platform { get; init; }

    public bool? InContainer { get; init; }

    public IReadOnlyDictionary<string, string> Details { get; init; } = new Dictionary<string, string>(StringComparer.Ordinal);
}

public static class EngineEnvironmentDetails
{
    public const string ServiceName = "serviceName";
    public const string ClientAddress = "clientAddress";
    public const string Clustered = "clustered";
}
