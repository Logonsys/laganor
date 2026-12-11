namespace Laganor.Persistence;

public sealed class PersistenceOptions
{
    public static readonly TimeSpan DefaultBusyTimeout = TimeSpan.FromSeconds(10);

    public string? DatabasePath { get; set; }

    public TimeSpan BusyTimeout { get; set; } = DefaultBusyTimeout;
}
