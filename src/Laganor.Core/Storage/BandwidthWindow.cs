namespace Laganor.Core.Storage;

public sealed class BandwidthWindow
{
    public List<DayOfWeek> Days { get; set; } = [];

    public TimeOnly From { get; set; }

    public TimeOnly To { get; set; }

    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsValid => Days.Count > 0 && Days.Count <= 7 && Days.Distinct().Count() == Days.Count && Days.All(Enum.IsDefined) && From != To;

    public static BandwidthWindow WorkingHours() => new()
    {
        Days = [DayOfWeek.Monday, DayOfWeek.Tuesday, DayOfWeek.Wednesday, DayOfWeek.Thursday, DayOfWeek.Friday],
        From = new TimeOnly(8, 0),
        To = new TimeOnly(18, 0),
    };

    public BandwidthWindow Clone() => new() { Days = [.. Days], From = From, To = To };

    public bool Contains(DateTimeOffset instant, TimeZoneInfo zone)
    {
        ArgumentNullException.ThrowIfNull(zone);
        if (!IsValid)
        {
            return false;
        }

        var local = TimeZoneInfo.ConvertTime(instant, zone);
        var time = TimeOnly.FromDateTime(local.DateTime);
        if (From < To)
        {
            return Days.Contains(local.DayOfWeek) && time >= From && time < To;
        }

        return (Days.Contains(local.DayOfWeek) && time >= From)
               || (Days.Contains(local.AddDays(-1).DayOfWeek) && time < To);
    }
}

public interface IUploadThrottle
{
    ValueTask ConsumeAsync(long bytes, CancellationToken cancellationToken = default);
}

public sealed class ScheduledThrottle : IUploadThrottle
{
    private readonly TokenBucket _bucket;
    private readonly BandwidthWindow _window;
    private readonly TimeZoneInfo _zone;
    private readonly TimeProvider _time;

    public ScheduledThrottle(TokenBucket bucket, BandwidthWindow window, TimeZoneInfo zone, TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(bucket);
        ArgumentNullException.ThrowIfNull(window);
        ArgumentNullException.ThrowIfNull(zone);
        ArgumentNullException.ThrowIfNull(time);
        _bucket = bucket;
        _window = window.Clone();
        _zone = zone;
        _time = time;
    }

    public long BytesPerSecond => _bucket.BytesPerSecond;

    public BandwidthWindow Window => _window.Clone();

    public TimeZoneInfo Zone => _zone;

    public bool IsActive => _window.Contains(_time.GetUtcNow(), _zone);

    public ValueTask ConsumeAsync(long bytes, CancellationToken cancellationToken = default)
        => IsActive ? _bucket.ConsumeAsync(bytes, cancellationToken) : ValueTask.CompletedTask;

    public bool SameAs(long bytesPerSecond, BandwidthWindow? window, TimeZoneInfo zone)
        => window is not null
           && bytesPerSecond == BytesPerSecond
           && _zone.Id == zone.Id
           && window.From == _window.From
           && window.To == _window.To
           && window.Days.Order().SequenceEqual(_window.Days.Order());
}
