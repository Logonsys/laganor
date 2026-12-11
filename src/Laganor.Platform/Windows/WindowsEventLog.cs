using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.Versioning;
using System.Security;
using Laganor.Core.Platform;

namespace Laganor.Platform.Windows;

[SupportedOSPlatform("windows")]
public sealed class WindowsEventLog : ISystemEventLog
{
    public const string SourceName = "Laganor";
    public const string LogName = "Application";
    public const int MaxMessageLength = 31000;

    private readonly Lazy<bool> _available;
    private readonly string _source;

    public WindowsEventLog()
        : this(SourceName)
    {
    }

    internal WindowsEventLog(string source)
    {
        _source = source;
        _available = new Lazy<bool>(EnsureSource, LazyThreadSafetyMode.ExecutionAndPublication);
    }

    public bool IsAvailable => _available.Value;

    public void Write(SystemEventSeverity severity, int eventId, string message)
    {
        ArgumentNullException.ThrowIfNull(message);
        if (!_available.Value)
        {
            return;
        }

        var text = message.Length > MaxMessageLength ? message[..MaxMessageLength] : message;
        var type = severity switch
        {
            SystemEventSeverity.Error => EventLogEntryType.Error,
            SystemEventSeverity.Warning => EventLogEntryType.Warning,
            _ => EventLogEntryType.Information,
        };
        try
        {
            EventLog.WriteEntry(_source, text, type, Math.Clamp(eventId, 0, ushort.MaxValue));
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or SecurityException or ArgumentException)
        {
        }
    }

    private bool EnsureSource()
    {
        try
        {
            if (EventLog.SourceExists(_source))
            {
                return true;
            }

            EventLog.CreateEventSource(new EventSourceCreationData(_source, LogName));
            return true;
        }
        catch (Exception ex) when (ex is SecurityException or InvalidOperationException or Win32Exception or UnauthorizedAccessException or ArgumentException)
        {
            return false;
        }
    }
}
