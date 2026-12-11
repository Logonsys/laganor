using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using Laganor.Server.Time;
using Xunit;

namespace Laganor.Server.Tests;

public sealed class ClockTests
{
    private static readonly DateTimeOffset _now = new(2026, 12, 1, 14, 32, 7, TimeSpan.Zero);

    internal static byte[] Answer(byte[] request, DateTimeOffset serverReceived, DateTimeOffset serverTransmitted, byte mode = 4, byte stratum = 2, int leap = 0)
    {
        var answer = new byte[SntpPacket.Length];
        answer[0] = (byte)((leap << 6) | (4 << 3) | mode);
        answer[1] = stratum;
        request.AsSpan(40, 8).CopyTo(answer.AsSpan(24, 8));
        SntpPacket.WriteTimestamp(answer.AsSpan(32, 8), serverReceived);
        SntpPacket.WriteTimestamp(answer.AsSpan(40, 8), serverTransmitted);
        return answer;
    }

    [Fact]
    public void TimestampsRoundTripInBothNtpEras()
    {
        var buffer = new byte[8];
        foreach (var value in new[] { _now, new DateTimeOffset(2040, 1, 1, 0, 0, 0, TimeSpan.Zero), new DateTimeOffset(1999, 12, 31, 23, 59, 59, TimeSpan.Zero) })
        {
            SntpPacket.WriteTimestamp(buffer, value);
            var read = SntpPacket.ReadTimestamp(buffer)!.Value;
            Assert.True((read - value).Duration() < TimeSpan.FromMilliseconds(1), value.ToString("O", System.Globalization.CultureInfo.InvariantCulture));
        }
    }

    [Fact]
    public void TheOffsetIsTheMeanOfBothLegs()
    {
        var request = SntpPacket.CreateRequest(_now);
        var answer = Answer(request, _now.AddSeconds(2.1), _now.AddSeconds(2.1));

        var offset = SntpPacket.Offset(answer, request, _now, _now.AddMilliseconds(200));

        Assert.Equal(4, request[0] >> 3 & 7);
        Assert.Equal(3, request[0] & 7);
        Assert.Equal(2.0, offset.TotalSeconds, 3);
    }

    [Fact]
    public void InvalidAnswersAreRefused()
    {
        var request = SntpPacket.CreateRequest(_now);
        var other = SntpPacket.CreateRequest(_now.AddSeconds(1));

        Assert.Throws<SntpException>(() => SntpPacket.Offset(new byte[20], request, _now, _now));
        Assert.Throws<SntpException>(() => SntpPacket.Offset(Answer(request, _now, _now, mode: 3), request, _now, _now));
        Assert.Throws<SntpException>(() => SntpPacket.Offset(Answer(request, _now, _now, stratum: 0), request, _now, _now));
        Assert.Throws<SntpException>(() => SntpPacket.Offset(Answer(request, _now, _now, leap: 3), request, _now, _now));
        Assert.Throws<SntpException>(() => SntpPacket.Offset(Answer(other, _now, _now), request, _now, _now));
    }

    [Fact]
    public async Task TheClientMeasuresAgainstAUdpServer()
    {
        using var server = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var port = ((IPEndPoint)server.Client.LocalEndPoint!).Port;
        var serving = Task.Run(
            async () =>
        {
            var received = await server.ReceiveAsync(TestContext.Current.CancellationToken);
            var serverTime = TimeProvider.System.GetUtcNow().AddSeconds(30);
            await server.SendAsync(Answer(received.Buffer, serverTime, serverTime), received.RemoteEndPoint, TestContext.Current.CancellationToken);
        },
            TestContext.Current.CancellationToken);

        var offset = await new SntpClient(TimeProvider.System).QueryOffsetAsync("127.0.0.1", port, TestContext.Current.CancellationToken);
        await serving;

        Assert.InRange(offset.TotalSeconds, 29, 31);
    }

    [Fact]
    public async Task ASilentServerTimesOut()
    {
        using var silent = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var port = ((IPEndPoint)silent.Client.LocalEndPoint!).Port;
        var watch = System.Diagnostics.Stopwatch.StartNew();

        await Assert.ThrowsAsync<SntpException>(() => new SntpClient(TimeProvider.System).QueryOffsetAsync("127.0.0.1", port, TestContext.Current.CancellationToken));

        Assert.InRange(watch.Elapsed, SntpClient.Timeout - TimeSpan.FromMilliseconds(200), SntpClient.Timeout + TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task TheEndpointCachesResultsAndReportsEveryState()
    {
        await using var factory = new LaganorFactory();
        using var admin = await factory.CompleteSetupAsync();

        var first = await admin.JsonAsync("/api/v1/system/clock");
        var cached = await admin.JsonAsync("/api/v1/system/clock");
        factory.Time.Advance(ClockService.CacheDuration + TimeSpan.FromSeconds(1));
        factory.Sntp.Offset = TimeSpan.FromSeconds(-12);
        var skewed = await admin.JsonAsync("/api/v1/system/clock");
        var overview = await admin.JsonAsync("/api/v1/overview");
        var settings = await admin.GetAsync("/api/v1/settings/clock");
        using (var changed = await admin.PutAsync("/api/v1/settings/clock", new { enabled = true, server = "127.0.0.1:40123" }, settings.ETag()))
        {
            Assert.Equal(HttpStatusCode.OK, changed.StatusCode);
        }

        factory.Sntp.Unreachable = true;
        var unreachable = await admin.JsonAsync("/api/v1/system/clock");
        var calls = factory.Sntp.Calls;
        settings = await admin.GetAsync("/api/v1/settings/clock");
        using (var off = await admin.PutAsync("/api/v1/settings/clock", new { enabled = false, server = "127.0.0.1:40123" }, settings.ETag()))
        {
            Assert.Equal(HttpStatusCode.OK, off.StatusCode);
        }

        var disabled = await admin.JsonAsync("/api/v1/system/clock");
        var quietOverview = await admin.JsonAsync("/api/v1/overview");
        settings = await admin.GetAsync("/api/v1/settings/clock");
        using var invalid = await admin.PutAsync("/api/v1/settings/clock", new { enabled = true, server = "not a host" }, settings.ETag());

        Assert.Equal("synchronised", first.GetProperty("state").GetString());
        Assert.Equal(0.2, first.GetProperty("offsetSeconds").GetDouble(), 3);
        Assert.Equal("pool.ntp.org", first.GetProperty("server").GetString());
        Assert.Equal(5, first.GetProperty("skewThresholdSeconds").GetDouble());
        Assert.Equal("synchronised", cached.GetProperty("state").GetString());
        Assert.Equal("skewed", skewed.GetProperty("state").GetString());
        Assert.Contains(overview.GetProperty("warnings").EnumerateArray(), w => w.GetProperty("code").GetString() == "overview.clock-skewed");
        Assert.Equal("unreachable", unreachable.GetProperty("state").GetString());
        Assert.Equal("127.0.0.1", factory.Sntp.LastHost);
        Assert.Equal(40123, factory.Sntp.LastPort);
        Assert.Equal("disabled", disabled.GetProperty("state").GetString());
        Assert.Equal(calls, factory.Sntp.Calls);
        Assert.Equal(3, calls);
        Assert.DoesNotContain(quietOverview.GetProperty("warnings").EnumerateArray(), w => w.GetProperty("code").GetString() == "overview.clock-skewed");
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
    }

    [Fact]
    public async Task TheOverviewNeverContactsTheTimeServer()
    {
        await using var factory = new LaganorFactory();
        using var admin = await factory.CompleteSetupAsync();

        var overview = await admin.JsonAsync("/api/v1/overview");

        Assert.Equal(0, factory.Sntp.Calls);
        Assert.DoesNotContain(overview.GetProperty("warnings").EnumerateArray(), w => w.GetProperty("code").GetString() == "overview.clock-skewed");
    }

    [Fact]
    public void TheRequestPacketCarriesTheTransmitTime()
    {
        var request = SntpPacket.CreateRequest(_now);

        Assert.Equal(48, request.Length);
        Assert.NotEqual(0u, BinaryPrimitives.ReadUInt32BigEndian(request.AsSpan(40)));
        Assert.Equal(_now, SntpPacket.ReadTimestamp(request.AsSpan(40, 8))!.Value, TimeSpan.FromMilliseconds(1));
    }
}
