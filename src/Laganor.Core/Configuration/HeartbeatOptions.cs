namespace Laganor.Core.Configuration;

public sealed class HeartbeatOptions
{
    public const string AddressSecretName = "heartbeat-url";
    public const int DefaultIntervalMinutes = 5;
    public const int MinIntervalMinutes = 1;
    public const int MaxIntervalMinutes = 1440;

    public bool Enabled { get; set; }

    public int IntervalMinutes { get; set; } = DefaultIntervalMinutes;

    public bool AllowHttp { get; set; }

    public bool WithholdOnAlarm { get; set; }
}
