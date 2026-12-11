using System.Globalization;
using System.Net.Sockets;
using System.Text;
using System.Threading.Channels;
using Laganor.Core.Platform;
using Serilog.Core;
using Serilog.Events;

namespace Laganor.Server.Logging;

public enum SyslogProtocol
{
    Udp,
    Tcp,
}

public static class SyslogMessage
{
    public const int DefaultPort = 514;
    public const int DefaultFacility = 3;
    public const int MaxBytes = 8192;
    public const string ApplicationName = "laganord";

    public static IReadOnlyList<string> FacilityNames { get; } =
    [
        "kern", "user", "mail", "daemon", "auth", "syslog", "lpr", "news", "uucp", "cron", "authpriv", "ftp",
        "ntp", "audit", "alert", "clock", "local0", "local1", "local2", "local3", "local4", "local5", "local6", "local7",
    ];

    public static int? FacilityOf(string name)
    {
        for (var i = 0; i < FacilityNames.Count; i++)
        {
            if (string.Equals(FacilityNames[i], name, StringComparison.OrdinalIgnoreCase))
            {
                return i;
            }
        }

        return null;
    }

    public static int Severity(LogEventLevel level) => level switch
    {
        LogEventLevel.Fatal => 2,
        LogEventLevel.Error => 3,
        LogEventLevel.Warning => 4,
        LogEventLevel.Information => 6,
        _ => 7,
    };

    public static byte[] Format(LogEvent logEvent, int facility, string hostName, int processId)
    {
        ArgumentNullException.ThrowIfNull(logEvent);
        var text = new StringBuilder();
        text.Append('<').Append(((facility * 8) + Severity(logEvent.Level)).ToString(CultureInfo.InvariantCulture)).Append(">1 ");
        text.Append(logEvent.Timestamp.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture)).Append(' ');
        text.Append(Header(hostName, 255)).Append(' ');
        text.Append(ApplicationName).Append(' ');
        text.Append(processId.ToString(CultureInfo.InvariantCulture)).Append(' ');
        text.Append(MessageId(logEvent)).Append(" - ");
        if (logEvent.Properties.TryGetValue("SourceContext", out var source) && source is ScalarValue { Value: string context })
        {
            text.Append(context).Append(": ");
        }

        text.Append(logEvent.RenderMessage(CultureInfo.InvariantCulture).ReplaceLineEndings(" "));
        if (logEvent.Exception is not null)
        {
            text.Append(" | ").Append(logEvent.Exception.ToString().ReplaceLineEndings(" | "));
        }

        return Truncate(Encoding.UTF8.GetBytes(text.ToString()), MaxBytes);
    }

    public static byte[] Truncate(byte[] bytes, int max)
    {
        ArgumentNullException.ThrowIfNull(bytes);
        if (bytes.Length <= max)
        {
            return bytes;
        }

        var length = max;
        while (length > 0 && (bytes[length] & 0xC0) == 0x80)
        {
            length--;
        }

        return bytes[..length];
    }

    public static byte[] Frame(byte[] message)
    {
        ArgumentNullException.ThrowIfNull(message);
        var prefix = Encoding.ASCII.GetBytes(message.Length.ToString(CultureInfo.InvariantCulture) + " ");
        var framed = new byte[prefix.Length + message.Length];
        prefix.CopyTo(framed, 0);
        message.CopyTo(framed, prefix.Length);
        return framed;
    }

    private static string MessageId(LogEvent logEvent)
    {
        if (logEvent.Properties.TryGetValue("EventId", out var value)
            && value is StructureValue structure
            && structure.Properties.FirstOrDefault(p => p.Name == "Id")?.Value is ScalarValue { Value: int id }
            && id != 0)
        {
            return id.ToString(CultureInfo.InvariantCulture);
        }

        return "-";
    }

    private static string Header(string value, int max)
    {
        var builder = new StringBuilder(value.Length);
        foreach (var c in value)
        {
            if (c is > (char)32 and < (char)127 && builder.Length < max)
            {
                builder.Append(c);
            }
        }

        return builder.Length == 0 ? "-" : builder.ToString();
    }
}

public sealed class SyslogSink : ILogEventSink, IDisposable
{
    public const int QueueLimit = 2000;
    private static readonly TimeSpan _reconnectDelay = TimeSpan.FromSeconds(5);

    private readonly string _host;
    private readonly int _port;
    private readonly SyslogProtocol _protocol;
    private readonly int _facility;
    private readonly LogEventLevel _level;
    private readonly string _hostName;
    private readonly Channel<byte[]> _queue;
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _pump;
    private long _failures;

    public SyslogSink(string host, int port, SyslogProtocol protocol, int facility, LogEventLevel level, string? hostName = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(host);
        _host = host;
        _port = port;
        _protocol = protocol;
        _facility = facility;
        _level = level;
        _hostName = hostName ?? Environment.MachineName;
        _queue = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(QueueLimit) { FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true });
        _pump = Task.Run(PumpAsync);
    }

    public long Failures => Interlocked.Read(ref _failures);

    public void Emit(LogEvent logEvent)
    {
        ArgumentNullException.ThrowIfNull(logEvent);
        if (logEvent.Level < _level)
        {
            return;
        }

        _queue.Writer.TryWrite(SyslogMessage.Format(logEvent, _facility, _hostName, Environment.ProcessId));
    }

    public void Dispose()
    {
        _queue.Writer.TryComplete();
        try
        {
            if (!_pump.Wait(TimeSpan.FromSeconds(2)))
            {
                _stop.Cancel();
                _pump.Wait(TimeSpan.FromSeconds(2));
            }
        }
        catch (AggregateException)
        {
        }

        _stop.Dispose();
    }

    private async Task PumpAsync()
    {
        Socket? socket = null;
        try
        {
            await foreach (var message in _queue.Reader.ReadAllAsync(_stop.Token).ConfigureAwait(false))
            {
                try
                {
                    socket ??= await ConnectAsync().ConfigureAwait(false);
                    await socket.SendAsync(_protocol == SyslogProtocol.Tcp ? SyslogMessage.Frame(message) : message, SocketFlags.None, _stop.Token).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is SocketException or IOException or ObjectDisposedException)
                {
                    Interlocked.Increment(ref _failures);
                    socket?.Dispose();
                    socket = null;
                    if (_protocol == SyslogProtocol.Tcp && !_queue.Reader.Completion.IsCompleted)
                    {
                        await Task.Delay(_reconnectDelay, _stop.Token).ConfigureAwait(false);
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            socket?.Dispose();
        }
    }

    private async Task<Socket> ConnectAsync()
    {
        var socket = _protocol == SyslogProtocol.Tcp
            ? new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true }
            : new Socket(SocketType.Dgram, ProtocolType.Udp);
        try
        {
            await socket.ConnectAsync(_host, _port, _stop.Token).ConfigureAwait(false);
            return socket;
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }
}

public sealed class EventLogSink : ILogEventSink
{
    private readonly ISystemEventLog _log;
    private readonly LogEventLevel _level;

    public EventLogSink(ISystemEventLog log, LogEventLevel level)
    {
        ArgumentNullException.ThrowIfNull(log);
        _log = log;
        _level = level;
    }

    public void Emit(LogEvent logEvent)
    {
        ArgumentNullException.ThrowIfNull(logEvent);
        if (logEvent.Level < _level || !_log.IsAvailable)
        {
            return;
        }

        var text = new StringBuilder();
        if (logEvent.Properties.TryGetValue("SourceContext", out var source) && source is ScalarValue { Value: string context })
        {
            text.Append(context).Append(": ");
        }

        text.Append(logEvent.RenderMessage(CultureInfo.InvariantCulture));
        if (logEvent.Exception is not null)
        {
            text.AppendLine().Append(logEvent.Exception);
        }

        var severity = logEvent.Level switch
        {
            >= LogEventLevel.Error => SystemEventSeverity.Error,
            LogEventLevel.Warning => SystemEventSeverity.Warning,
            _ => SystemEventSeverity.Information,
        };
        _log.Write(severity, EventIdOf(logEvent), text.ToString());
    }

    private static int EventIdOf(LogEvent logEvent)
        => logEvent.Properties.TryGetValue("EventId", out var value)
           && value is StructureValue structure
           && structure.Properties.FirstOrDefault(p => p.Name == "Id")?.Value is ScalarValue { Value: int id }
            ? id
            : 0;
}
