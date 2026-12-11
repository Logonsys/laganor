using System.Globalization;
using Laganor.Server.Hosting;
using Microsoft.Extensions.Configuration;
using Serilog.Events;

namespace Laganor.Server.Logging;

public enum ConsoleLogFormat
{
    Auto,
    Text,
    Json,
    Systemd,
    Off,
}

public sealed record LoggingSettings
{
    public const long DefaultMaxFileSizeBytes = 10 * 1024 * 1024;
    public const int DefaultRetainedFileCount = 31;
    public const int DefaultRetainedDays = 30;

    public LogEventLevel Level { get; init; } = LogEventLevel.Information;

    public IReadOnlyDictionary<string, LogEventLevel> Overrides { get; init; } = new Dictionary<string, LogEventLevel>();

    public ConsoleLogFormat ConsoleFormat { get; init; } = ConsoleLogFormat.Auto;

    public bool FileEnabled { get; init; } = true;

    public long MaxFileSizeBytes { get; init; } = DefaultMaxFileSizeBytes;

    public int RetainedFileCount { get; init; } = DefaultRetainedFileCount;

    public int RetainedDays { get; init; } = DefaultRetainedDays;

    public bool? EventLogEnabled { get; init; }

    public LogEventLevel EventLogLevel { get; init; } = LogEventLevel.Warning;

    public string? SyslogHost { get; init; }

    public int SyslogPort { get; init; } = SyslogMessage.DefaultPort;

    public SyslogProtocol SyslogProtocol { get; init; } = SyslogProtocol.Udp;

    public int SyslogFacility { get; init; } = SyslogMessage.DefaultFacility;

    public LogEventLevel SyslogLevel { get; init; } = LogEventLevel.Information;

    public static LoggingSettings Load(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);

        var overrides = new Dictionary<string, LogEventLevel>(StringComparer.Ordinal);
        foreach (var child in configuration.GetSection("Logging:Overrides").GetChildren())
        {
            overrides[child.Key] = ParseLevel($"Logging:Overrides:{child.Key}", child.Value);
        }

        return new LoggingSettings
        {
            Level = configuration["Logging:Level"] is { Length: > 0 } level ? ParseLevel("Logging:Level", level) : LogEventLevel.Information,
            Overrides = overrides,
            ConsoleFormat = ParseFormat(configuration["Logging:Console:Format"]),
            FileEnabled = ParseBool("Logging:File:Enabled", configuration["Logging:File:Enabled"], true),
            MaxFileSizeBytes = ParseLong("Logging:File:MaxFileSizeBytes", configuration["Logging:File:MaxFileSizeBytes"], DefaultMaxFileSizeBytes, 64 * 1024, 1024L * 1024 * 1024),
            RetainedFileCount = (int)ParseLong("Logging:File:RetainedFileCount", configuration["Logging:File:RetainedFileCount"], DefaultRetainedFileCount, 1, 1000),
            RetainedDays = (int)ParseLong("Logging:File:RetainedDays", configuration["Logging:File:RetainedDays"], DefaultRetainedDays, 1, 3650),
            EventLogEnabled = string.IsNullOrWhiteSpace(configuration["Logging:EventLog:Enabled"]) ? null : ParseBool("Logging:EventLog:Enabled", configuration["Logging:EventLog:Enabled"], false),
            EventLogLevel = configuration["Logging:EventLog:Level"] is { Length: > 0 } eventLevel ? ParseLevel("Logging:EventLog:Level", eventLevel) : LogEventLevel.Warning,
            SyslogHost = ParseHost(configuration["Logging:Syslog:Host"]),
            SyslogPort = (int)ParseLong("Logging:Syslog:Port", configuration["Logging:Syslog:Port"], SyslogMessage.DefaultPort, 1, 65535),
            SyslogProtocol = ParseProtocol(configuration["Logging:Syslog:Protocol"]),
            SyslogFacility = ParseFacility(configuration["Logging:Syslog:Facility"]),
            SyslogLevel = configuration["Logging:Syslog:Level"] is { Length: > 0 } syslogLevel ? ParseLevel("Logging:Syslog:Level", syslogLevel) : LogEventLevel.Information,
        };
    }

    private static LogEventLevel ParseLevel(string key, string? value)
        => Enum.TryParse<LogEventLevel>(value?.Trim(), ignoreCase: true, out var level) && Enum.IsDefined(level)
            ? level
            : throw Invalid(key, "one of Verbose, Debug, Information, Warning, Error, Fatal");

    private static ConsoleLogFormat ParseFormat(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        null or "" or "auto" => ConsoleLogFormat.Auto,
        "text" => ConsoleLogFormat.Text,
        "json" => ConsoleLogFormat.Json,
        "systemd" => ConsoleLogFormat.Systemd,
        "off" => ConsoleLogFormat.Off,
        _ => throw Invalid("Logging:Console:Format", "auto, text, json, systemd or off"),
    };

    private static string? ParseHost(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var host = value.Trim();
        return Uri.CheckHostName(host) != UriHostNameType.Unknown ? host : throw Invalid("Logging:Syslog:Host", "a host name or an IP address");
    }

    private static SyslogProtocol ParseProtocol(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        null or "" or "udp" => SyslogProtocol.Udp,
        "tcp" => SyslogProtocol.Tcp,
        _ => throw Invalid("Logging:Syslog:Protocol", "udp or tcp"),
    };

    private static int ParseFacility(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return SyslogMessage.DefaultFacility;
        }

        return SyslogMessage.FacilityOf(value.Trim()) ?? throw Invalid("Logging:Syslog:Facility", "one of " + string.Join(", ", SyslogMessage.FacilityNames));
    }

    private static bool ParseBool(string key, string? value, bool fallback)
        => string.IsNullOrWhiteSpace(value) ? fallback : bool.TryParse(value.Trim(), out var parsed) ? parsed : throw Invalid(key, "true or false");

    private static long ParseLong(string key, string? value, long fallback, long min, long max)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return fallback;
        }

        return long.TryParse(value.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var parsed) && parsed >= min && parsed <= max
            ? parsed
            : throw Invalid(key, string.Create(CultureInfo.InvariantCulture, $"a whole number from {min} to {max}"));
    }

    private static StartupException Invalid(string key, string expected)
        => new(StartupStage.Bootstrap, ServerErrors.BootstrapValueInvalid, $"The bootstrap setting {key} must be {expected}.");
}
