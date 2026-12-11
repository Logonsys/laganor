using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using Laganor.Core.Configuration;
using Microsoft.Extensions.Options;

namespace Laganor.Server.Time;

public static class ClockStates
{
    public const string Synchronised = "synchronised";
    public const string Skewed = "skewed";
    public const string Unreachable = "unreachable";
    public const string Disabled = "disabled";
}

public sealed record ClockStatus(string State, DateTimeOffset ServerUtc, double? OffsetSeconds, DateTimeOffset? CheckedUtc, string? Server);

public sealed class SntpException : Exception
{
    public SntpException()
    {
    }

    public SntpException(string message)
        : base(message)
    {
    }

    public SntpException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

public static class SntpPacket
{
    public const int Length = 48;
    public const byte ClientMode = 3;
    public const byte ServerMode = 4;
    public const byte Version = 4;

    private static readonly DateTimeOffset _era0 = new(1900, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset _era1 = new(2036, 2, 7, 6, 28, 16, TimeSpan.Zero);

    public static byte[] CreateRequest(DateTimeOffset transmitUtc)
    {
        var packet = new byte[Length];
        packet[0] = (Version << 3) | ClientMode;
        WriteTimestamp(packet.AsSpan(40, 8), transmitUtc);
        return packet;
    }

    public static TimeSpan Offset(ReadOnlySpan<byte> response, ReadOnlySpan<byte> request, DateTimeOffset sentUtc, DateTimeOffset receivedUtc)
    {
        if (response.Length < Length || request.Length < Length)
        {
            throw new SntpException("The time server answer is too short.");
        }

        var leap = response[0] >> 6;
        var version = (response[0] >> 3) & 0x07;
        var mode = response[0] & 0x07;
        var stratum = response[1];
        if (mode != ServerMode || version is < 3 or > 4)
        {
            throw new SntpException("The time server answer has the wrong mode or version.");
        }

        if (leap == 3 || stratum is 0 or > 15)
        {
            throw new SntpException("The time server is not synchronised.");
        }

        if (!response.Slice(24, 8).SequenceEqual(request.Slice(40, 8)))
        {
            throw new SntpException("The time server answer does not belong to the request.");
        }

        var serverReceived = ReadTimestamp(response.Slice(32, 8));
        var serverTransmitted = ReadTimestamp(response.Slice(40, 8));
        if (serverReceived is null || serverTransmitted is null)
        {
            throw new SntpException("The time server answer has no timestamps.");
        }

        return ((serverReceived.Value - sentUtc) + (serverTransmitted.Value - receivedUtc)) / 2;
    }

    public static void WriteTimestamp(Span<byte> target, DateTimeOffset value)
    {
        var era = value >= _era1 ? _era1 : _era0;
        var elapsed = value - era;
        var seconds = (ulong)Math.Floor(elapsed.TotalSeconds);
        var fraction = (ulong)(elapsed.Ticks % TimeSpan.TicksPerSecond) * (1UL << 32) / (ulong)TimeSpan.TicksPerSecond;
        BinaryPrimitives.WriteUInt32BigEndian(target, (uint)seconds);
        BinaryPrimitives.WriteUInt32BigEndian(target[4..], (uint)fraction);
    }

    public static DateTimeOffset? ReadTimestamp(ReadOnlySpan<byte> source)
    {
        var seconds = BinaryPrimitives.ReadUInt32BigEndian(source);
        var fraction = BinaryPrimitives.ReadUInt32BigEndian(source[4..]);
        if (seconds == 0 && fraction == 0)
        {
            return null;
        }

        var era = (seconds & 0x80000000) == 0 ? _era1 : _era0;
        return era.AddSeconds(seconds).AddTicks((long)(fraction * (ulong)TimeSpan.TicksPerSecond >> 32));
    }
}

public interface ISntpClient
{
    Task<TimeSpan> QueryOffsetAsync(string host, int port, CancellationToken cancellationToken);
}

public sealed class SntpClient : ISntpClient
{
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(3);

    private readonly TimeProvider _time;

    public SntpClient(TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(time);
        _time = time;
    }

    public async Task<TimeSpan> QueryOffsetAsync(string host, int port, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(host);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(Timeout);
        try
        {
            var addresses = IPAddress.TryParse(host, out var literal)
                ? [literal]
                : await Dns.GetHostAddressesAsync(host, timeout.Token).ConfigureAwait(false);
            var address = addresses.FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork) ?? addresses.FirstOrDefault()
                ?? throw new SntpException("The time server name has no address.");
            using var socket = new Socket(address.AddressFamily, SocketType.Dgram, ProtocolType.Udp);
            await socket.ConnectAsync(new IPEndPoint(address, port), timeout.Token).ConfigureAwait(false);
            var sent = _time.GetUtcNow();
            var request = SntpPacket.CreateRequest(sent);
            await socket.SendAsync(request, SocketFlags.None, timeout.Token).ConfigureAwait(false);
            var buffer = new byte[SntpPacket.Length * 2];
            var received = await socket.ReceiveAsync(buffer, SocketFlags.None, timeout.Token).ConfigureAwait(false);
            return SntpPacket.Offset(buffer.AsSpan(0, received), request, sent, _time.GetUtcNow());
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            throw new SntpException("The time server did not answer in time.", ex);
        }
        catch (SocketException ex)
        {
            throw new SntpException("The time server cannot be reached.", ex);
        }
    }
}

public sealed partial class ClockService : IDisposable
{
    public static readonly TimeSpan CacheDuration = TimeSpan.FromMinutes(1);
    public static readonly TimeSpan SkewThreshold = TimeSpan.FromSeconds(5);

    private readonly ISntpClient _client;
    private readonly IOptionsMonitor<LaganorOptions> _options;
    private readonly TimeProvider _time;
    private readonly ILogger<ClockService> _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private Measurement? _last;

    public ClockService(ISntpClient client, IOptionsMonitor<LaganorOptions> options, TimeProvider time, ILogger<ClockService> logger)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(time);
        ArgumentNullException.ThrowIfNull(logger);
        _client = client;
        _options = options;
        _time = time;
        _logger = logger;
    }

    public ClockStatus? Cached
    {
        get
        {
            var settings = _options.CurrentValue.Clock;
            if (!settings.Enabled)
            {
                return new ClockStatus(ClockStates.Disabled, _time.GetUtcNow(), null, null, null);
            }

            return Volatile.Read(ref _last) is { } last && last.Server == settings.Server ? last.Status with { ServerUtc = _time.GetUtcNow() } : null;
        }
    }

    public async Task<ClockStatus> GetAsync(CancellationToken cancellationToken)
    {
        var settings = _options.CurrentValue.Clock;
        if (!settings.Enabled)
        {
            return new ClockStatus(ClockStates.Disabled, _time.GetUtcNow(), null, null, null);
        }

        if (Fresh(settings.Server) is { } fresh)
        {
            return fresh;
        }

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (Fresh(settings.Server) is { } again)
            {
                return again;
            }

            var status = await MeasureAsync(settings.Server, cancellationToken).ConfigureAwait(false);
            Volatile.Write(ref _last, new Measurement(settings.Server, status));
            return status;
        }
        finally
        {
            _gate.Release();
        }
    }

    private ClockStatus? Fresh(string server)
    {
        var now = _time.GetUtcNow();
        return Volatile.Read(ref _last) is { } last && last.Server == server && last.Status.CheckedUtc is { } checkedUtc && now - checkedUtc < CacheDuration
            ? last.Status with { ServerUtc = now }
            : null;
    }

    private async Task<ClockStatus> MeasureAsync(string server, CancellationToken cancellationToken)
    {
        var now = _time.GetUtcNow();
        if (!ClockOptions.TryParseServer(server, out var host, out var port))
        {
            return new ClockStatus(ClockStates.Unreachable, now, null, now, server);
        }

        try
        {
            var offset = await _client.QueryOffsetAsync(host, port, cancellationToken).ConfigureAwait(false);
            var state = offset.Duration() > SkewThreshold ? ClockStates.Skewed : ClockStates.Synchronised;
            if (state == ClockStates.Skewed)
            {
                LogSkewed(server, offset.TotalSeconds);
            }

            return new ClockStatus(state, _time.GetUtcNow(), Math.Round(offset.TotalSeconds, 3), _time.GetUtcNow(), server);
        }
        catch (SntpException ex)
        {
            LogUnreachable(server, ex.Message);
            return new ClockStatus(ClockStates.Unreachable, _time.GetUtcNow(), null, _time.GetUtcNow(), server);
        }
    }

    public void Dispose() => _gate.Dispose();

    [LoggerMessage(Level = LogLevel.Warning, Message = "The clock of this machine is off by {OffsetSeconds} seconds compared with the time server {Server}.")]
    private partial void LogSkewed(string server, double offsetSeconds);

    [LoggerMessage(Level = LogLevel.Information, Message = "The clock check against the time server {Server} failed: {Reason}")]
    private partial void LogUnreachable(string server, string reason);

    private sealed record Measurement(string Server, ClockStatus Status);
}
