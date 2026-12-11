using System.Collections.Concurrent;
using Laganor.Core.Configuration;
using Laganor.Core.Scheduling;
using Microsoft.Extensions.Options;

namespace Laganor.Core.Storage;

public sealed class UploadThrottles
{
    private readonly ConcurrentDictionary<string, IUploadThrottle> _throttles = new(StringComparer.Ordinal);
    private readonly IOptionsMonitor<LaganorOptions> _options;
    private readonly TimeProvider _time;

    public UploadThrottles(IOptionsMonitor<LaganorOptions> options, TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(time);
        _options = options;
        _time = time;
    }

    public IUploadThrottle? For(StorageTarget target)
    {
        ArgumentNullException.ThrowIfNull(target);
        if (target.BandwidthLimitBytesPerSecond is not { } rate)
        {
            _throttles.TryRemove(target.Id, out _);
            return null;
        }

        var window = target.BandwidthWindow;
        var zone = ScheduleHelper.ResolveTimeZone(_options.CurrentValue.Schedule.TimeZone);
        return _throttles.AddOrUpdate(
            target.Id,
            _ => New(rate, window, zone),
            (_, existing) => Matches(existing, rate, window, zone) ? existing : New(rate, window, zone));
    }

    private IUploadThrottle New(long rate, BandwidthWindow? window, TimeZoneInfo zone)
        => window is null ? new TokenBucket(rate, _time) : new ScheduledThrottle(new TokenBucket(rate, _time), window, zone, _time);

    private static bool Matches(IUploadThrottle existing, long rate, BandwidthWindow? window, TimeZoneInfo zone) => existing switch
    {
        ScheduledThrottle scheduled => scheduled.SameAs(rate, window, zone),
        TokenBucket bucket => window is null && bucket.BytesPerSecond == rate,
        _ => false,
    };
}
