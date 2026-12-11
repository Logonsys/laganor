namespace Laganor.Core.Storage;

public sealed class TokenBucket : IUploadThrottle
{
    private readonly TimeProvider _time;
    private readonly double _ratePerSecond;
    private readonly double _capacity;
    private readonly Lock _gate = new();
    private double _tokens;
    private long _lastTimestamp;

    public TokenBucket(long bytesPerSecond, TimeProvider time, long? burstBytes = null)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(bytesPerSecond, 1);
        ArgumentNullException.ThrowIfNull(time);
        _time = time;
        _ratePerSecond = bytesPerSecond;
        _capacity = Math.Max(1, burstBytes ?? bytesPerSecond);
        _tokens = _capacity;
        _lastTimestamp = time.GetTimestamp();
    }

    public long BytesPerSecond => (long)_ratePerSecond;

    public long BurstBytes => (long)_capacity;

    public async ValueTask ConsumeAsync(long bytes, CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(bytes);
        var remaining = (double)bytes;
        while (remaining > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            TimeSpan wait;
            lock (_gate)
            {
                Refill();
                var wanted = Math.Min(remaining, _capacity);
                if (_tokens >= wanted)
                {
                    _tokens -= wanted;
                    remaining -= wanted;
                    continue;
                }

                wait = TimeSpan.FromSeconds((wanted - _tokens) / _ratePerSecond);
            }

            if (wait < TimeSpan.FromMilliseconds(1))
            {
                wait = TimeSpan.FromMilliseconds(1);
            }

            await Task.Delay(wait, _time, cancellationToken).ConfigureAwait(false);
        }
    }

    private void Refill()
    {
        var now = _time.GetTimestamp();
        var elapsed = _time.GetElapsedTime(_lastTimestamp, now);
        _lastTimestamp = now;
        if (elapsed > TimeSpan.Zero)
        {
            _tokens = Math.Min(_capacity, _tokens + (elapsed.TotalSeconds * _ratePerSecond));
        }
    }
}
