using Laganor.Platform.Hosting;
using Serilog;
using Serilog.Core;
using Serilog.Events;
using Serilog.Extensions.Logging;
using Serilog.Formatting.Compact;

namespace Laganor.Server.Logging;

public sealed class LogPipeline : IDisposable
{
    public const string ConsoleTemplate = "[{Timestamp:u} {Level:u3}] {SourceContext}: {Message:lj}{NewLine}{Exception}";

    private static readonly (string Category, LogEventLevel Level)[] _defaultOverrides =
    [
        ("Microsoft", LogEventLevel.Warning),
        ("Microsoft.Hosting.Lifetime", LogEventLevel.Information),
        ("Microsoft.AspNetCore", LogEventLevel.Warning),
        ("Microsoft.EntityFrameworkCore", LogEventLevel.Warning),
        ("System.Net.Http", LogEventLevel.Warning),
        ("Quartz", LogEventLevel.Warning),
    ];

    private readonly Logger _targets;
    private readonly RedactingSink _redacting;

    public LogPipeline(
        LoggingSettings settings,
        HostRunMode runMode,
        IEnumerable<ILogEventSink>? additionalTargets = null,
        Laganor.Core.Platform.ISystemEventLog? eventLog = null)
    {
        ArgumentNullException.ThrowIfNull(settings);

        File = new DeferredFileSink(settings);
        var targets = new LoggerConfiguration().MinimumLevel.Verbose();
        switch (ResolveConsoleFormat(settings.ConsoleFormat, runMode))
        {
            case ConsoleLogFormat.Text:
                targets = targets.WriteTo.Console(outputTemplate: ConsoleTemplate, formatProvider: System.Globalization.CultureInfo.InvariantCulture);
                break;
            case ConsoleLogFormat.Json:
                targets = targets.WriteTo.Console(new RenderedCompactJsonFormatter());
                break;
            case ConsoleLogFormat.Systemd:
                targets = targets.WriteTo.Console(new SystemdTextFormatter());
                break;
        }

        targets = targets.WriteTo.Sink(File);
        if (eventLog is not null && (settings.EventLogEnabled ?? runMode == HostRunMode.WindowsService))
        {
            EventLogActive = true;
            targets = targets.WriteTo.Sink(new EventLogSink(eventLog, settings.EventLogLevel));
        }

        if (settings.SyslogHost is { } syslogHost)
        {
            Syslog = new SyslogSink(syslogHost, settings.SyslogPort, settings.SyslogProtocol, settings.SyslogFacility, settings.SyslogLevel);
            targets = targets.WriteTo.Sink(Syslog);
        }

        foreach (var sink in additionalTargets ?? [])
        {
            targets = targets.WriteTo.Sink(sink);
        }

        _targets = targets.CreateLogger();
        _redacting = new RedactingSink([_targets]);

        var configuration = new LoggerConfiguration().MinimumLevel.Is(settings.Level);
        foreach (var (category, level) in _defaultOverrides)
        {
            if (!settings.Overrides.ContainsKey(category))
            {
                configuration = configuration.MinimumLevel.Override(category, level);
            }
        }

        foreach (var (category, level) in settings.Overrides)
        {
            configuration = configuration.MinimumLevel.Override(category, level);
        }

        Logger = configuration.Enrich.FromLogContext().WriteTo.Sink(_redacting).CreateLogger();
    }

    public DeferredFileSink File { get; }

    public bool EventLogActive { get; }

    public SyslogSink? Syslog { get; }

    public Logger Logger { get; }

    public SerilogLoggerProvider CreateProvider() => new(Logger, dispose: false);

    public static ConsoleLogFormat ResolveConsoleFormat(ConsoleLogFormat configured, HostRunMode runMode)
    {
        if (configured != ConsoleLogFormat.Auto)
        {
            return configured;
        }

        return runMode switch
        {
            HostRunMode.WindowsService => ConsoleLogFormat.Off,
            HostRunMode.Systemd => ConsoleLogFormat.Systemd,
            _ => ConsoleLogFormat.Text,
        };
    }

    public void Dispose()
    {
        Logger.Dispose();
        _redacting.Dispose();
        File.Dispose();
    }
}
