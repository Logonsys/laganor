namespace Laganor.Core.Platform;

public enum SystemEventSeverity
{
    Information,
    Warning,
    Error,
}

public interface ISystemEventLog
{
    bool IsAvailable { get; }

    void Write(SystemEventSeverity severity, int eventId, string message);
}

public sealed class NoSystemEventLog : ISystemEventLog
{
    public bool IsAvailable => false;

    public void Write(SystemEventSeverity severity, int eventId, string message)
    {
    }
}
