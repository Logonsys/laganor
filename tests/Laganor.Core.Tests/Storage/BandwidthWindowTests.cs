using Laganor.Core.Storage;
using Laganor.Storage.Contract;
using Xunit;

namespace Laganor.Core.Tests.Storage;

public sealed class BandwidthWindowTests
{
    private static readonly TimeZoneInfo _istanbul = TimeZoneInfo.CreateCustomTimeZone("plus-three", TimeSpan.FromHours(3), "plus-three", "plus-three");

    [Theory]
    [InlineData("2026-12-07T05:00:00Z", true)]
    [InlineData("2026-12-07T04:59:00Z", false)]
    [InlineData("2026-12-07T14:59:00Z", true)]
    [InlineData("2026-12-07T15:00:00Z", false)]
    [InlineData("2026-12-05T08:00:00Z", false)]
    public void WorkingHoursAreReadInTheScheduleTimeZone(string instant, bool inside)
        => Assert.Equal(inside, BandwidthWindow.WorkingHours().Contains(DateTimeOffset.Parse(instant, System.Globalization.CultureInfo.InvariantCulture), _istanbul));

    [Fact]
    public void AWindowOverMidnightBelongsToTheDayItStarts()
    {
        var window = new BandwidthWindow { Days = [DayOfWeek.Friday], From = new TimeOnly(22, 0), To = new TimeOnly(6, 0) };
        Assert.True(window.Contains(new DateTimeOffset(2026, 12, 4, 23, 0, 0, TimeSpan.Zero), TimeZoneInfo.Utc));
        Assert.True(window.Contains(new DateTimeOffset(2026, 12, 5, 5, 0, 0, TimeSpan.Zero), TimeZoneInfo.Utc));
        Assert.False(window.Contains(new DateTimeOffset(2026, 12, 5, 23, 0, 0, TimeSpan.Zero), TimeZoneInfo.Utc));
        Assert.False(window.Contains(new DateTimeOffset(2026, 12, 4, 5, 0, 0, TimeSpan.Zero), TimeZoneInfo.Utc));
    }

    [Fact]
    public void InvalidWindowsAreNeverActive()
    {
        Assert.False(new BandwidthWindow { Days = [], From = new TimeOnly(8, 0), To = new TimeOnly(18, 0) }.IsValid);
        Assert.False(new BandwidthWindow { Days = [DayOfWeek.Monday, DayOfWeek.Monday], From = new TimeOnly(8, 0), To = new TimeOnly(18, 0) }.IsValid);
        var same = new BandwidthWindow { Days = [DayOfWeek.Monday], From = new TimeOnly(8, 0), To = new TimeOnly(8, 0) };
        Assert.False(same.IsValid);
        Assert.False(same.Contains(new DateTimeOffset(2026, 12, 7, 8, 0, 0, TimeSpan.Zero), TimeZoneInfo.Utc));
    }

    [Fact]
    public async Task TheLimitAppliesOnlyInsideTheWindowAndStartsWhenTheWindowOpens()
    {
        var time = new TestTimeProvider(new DateTimeOffset(2026, 12, 7, 4, 59, 0, TimeSpan.Zero));
        var throttle = new ScheduledThrottle(new TokenBucket(1000, time), BandwidthWindow.WorkingHours(), _istanbul, time);

        Assert.False(throttle.IsActive);
        var outside = throttle.ConsumeAsync(50_000, TestContext.Current.CancellationToken);
        Assert.True(outside.IsCompleted);
        await outside;

        time.Advance(TimeSpan.FromMinutes(1));
        Assert.True(throttle.IsActive);
        await throttle.ConsumeAsync(1000, TestContext.Current.CancellationToken);
        var limited = throttle.ConsumeAsync(1000, TestContext.Current.CancellationToken).AsTask();
        Assert.False(limited.IsCompleted);
        time.Advance(TimeSpan.FromSeconds(1));
        await limited.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
    }

    [Fact]
    public void ThrottlesAreReusedOnlyForTheSameLimitWindowAndZone()
    {
        var time = new TestTimeProvider(DateTimeOffset.UnixEpoch);
        var throttle = new ScheduledThrottle(new TokenBucket(1000, time), BandwidthWindow.WorkingHours(), _istanbul, time);
        Assert.True(throttle.SameAs(1000, BandwidthWindow.WorkingHours(), _istanbul));
        Assert.False(throttle.SameAs(2000, BandwidthWindow.WorkingHours(), _istanbul));
        Assert.False(throttle.SameAs(1000, BandwidthWindow.WorkingHours(), TimeZoneInfo.Utc));
        Assert.False(throttle.SameAs(1000, null, _istanbul));
        var weekend = BandwidthWindow.WorkingHours();
        weekend.Days = [DayOfWeek.Saturday];
        Assert.False(throttle.SameAs(1000, weekend, _istanbul));
    }

    [Fact]
    public void ATargetWithAWindowNeedsALimit()
    {
        var target = new StorageTarget { Id = "t", Name = "t", Kind = "x", BandwidthWindow = BandwidthWindow.WorkingHours() };
        Assert.Contains(StorageTargetRules.Validate(target), d => d.Field == "bandwidthWindow");
        target.BandwidthLimitBytesPerSecond = 40_000_000;
        Assert.DoesNotContain(StorageTargetRules.Validate(target), d => d.Field == "bandwidthWindow");
        Assert.Equal(target.BandwidthWindow.Days, target.Clone().BandwidthWindow!.Days);
    }
}
