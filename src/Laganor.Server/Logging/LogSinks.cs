using System.Collections.Concurrent;
using System.Globalization;
using Serilog;
using Serilog.Core;
using Serilog.Events;
using Serilog.Formatting;
using Serilog.Formatting.Compact;

namespace Laganor.Server.Logging;

public sealed class RedactingSink : ILogEventSink, IDisposable
{
    private readonly IReadOnlyList<ILogEventSink> _targets;

    public RedactingSink(IReadOnlyList<ILogEventSink> targets)
    {
        ArgumentNullException.ThrowIfNull(targets);
        _targets = targets;
    }

    public void Emit(LogEvent logEvent)
    {
        ArgumentNullException.ThrowIfNull(logEvent);
        LogEvent redacted;
        try
        {
            redacted = LogRedactor.Redact(logEvent);
        }
        catch (ArgumentException)
        {
            return;
        }

        foreach (var target in _targets)
        {
            target.Emit(redacted);
        }
    }

    public void Dispose()
    {
        foreach (var target in _targets)
        {
            (target as IDisposable)?.Dispose();
        }
    }
}

public sealed class DeferredFileSink : ILogEventSink, IDisposable
{
    public const string FileNamePattern = "laganord-.log";
    private const int MaxBuffered = 2000;

    private readonly LoggingSettings _settings;
    private readonly ConcurrentQueue<LogEvent> _buffer = new();
    private readonly Lock _gate = new();
    private Logger? _file;
    private bool _disposed;

    public DeferredFileSink(LoggingSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        _settings = settings;
    }

    public string? FilePattern { get; private set; }

    public bool IsActive => Volatile.Read(ref _file) is not null;

    public void Emit(LogEvent logEvent)
    {
        var file = Volatile.Read(ref _file);
        if (file is not null)
        {
            file.Write(logEvent);
            return;
        }

        lock (_gate)
        {
            if (_file is not null)
            {
                _file.Write(logEvent);
                return;
            }

            if (_disposed || !_settings.FileEnabled)
            {
                return;
            }

            if (_buffer.Count < MaxBuffered)
            {
                _buffer.Enqueue(logEvent);
            }
        }
    }

    public void Activate(string directory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        lock (_gate)
        {
            if (_file is not null || _disposed || !_settings.FileEnabled)
            {
                return;
            }

            FilePattern = Path.Combine(directory, FileNamePattern);
            var file = new LoggerConfiguration()
                .MinimumLevel.Verbose()
                .WriteTo.File(
                    new RenderedCompactJsonFormatter(),
                    FilePattern,
                    fileSizeLimitBytes: _settings.MaxFileSizeBytes,
                    rollOnFileSizeLimit: true,
                    rollingInterval: RollingInterval.Day,
                    retainedFileCountLimit: _settings.RetainedFileCount,
                    retainedFileTimeLimit: TimeSpan.FromDays(_settings.RetainedDays),
                    flushToDiskInterval: TimeSpan.FromSeconds(2))
                .CreateLogger();
            while (_buffer.TryDequeue(out var buffered))
            {
                file.Write(buffered);
            }

            Volatile.Write(ref _file, file);
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
            _file?.Dispose();
            _file = null;
            _buffer.Clear();
        }
    }
}

public sealed class SystemdTextFormatter : ITextFormatter
{
    public void Format(LogEvent logEvent, TextWriter output)
    {
        ArgumentNullException.ThrowIfNull(logEvent);
        ArgumentNullException.ThrowIfNull(output);

        output.Write('<');
        output.Write(Priority(logEvent.Level).ToString(CultureInfo.InvariantCulture));
        output.Write('>');
        if (logEvent.Properties.TryGetValue("SourceContext", out var source) && source is ScalarValue { Value: string context })
        {
            output.Write(context);
            output.Write(": ");
        }

        output.Write(logEvent.RenderMessage(CultureInfo.InvariantCulture).ReplaceLineEndings(" "));
        if (logEvent.Exception is not null)
        {
            output.Write(" | ");
            output.Write(logEvent.Exception.ToString().ReplaceLineEndings(" | "));
        }

        output.WriteLine();
    }

    private static int Priority(LogEventLevel level) => level switch
    {
        LogEventLevel.Fatal => 2,
        LogEventLevel.Error => 3,
        LogEventLevel.Warning => 4,
        LogEventLevel.Information => 6,
        _ => 7,
    };
}
