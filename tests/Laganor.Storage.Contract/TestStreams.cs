namespace Laganor.Storage.Contract;

public sealed class NonSeekableStream : Stream
{
    private readonly Stream _inner;
    private readonly int _maxRead;
    private readonly long _failAfter;
    private readonly Exception? _failure;
    private readonly Action? _onFailPoint;
    private long _position;

    public NonSeekableStream(byte[] data, int maxRead = 7919, long failAfter = -1, Exception? failure = null, Action? onFailPoint = null)
    {
        ArgumentNullException.ThrowIfNull(data);
        _inner = new MemoryStream(data, writable: false);
        _maxRead = maxRead;
        _failAfter = failAfter;
        _failure = failure;
        _onFailPoint = onFailPoint;
    }

    public long BytesRead => _position;

    public override bool CanRead => true;

    public override bool CanSeek => false;

    public override bool CanWrite => false;

    public override long Length => throw new NotSupportedException();

    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    public override int Read(Span<byte> buffer)
    {
        if (_failAfter >= 0 && _position >= _failAfter)
        {
            _onFailPoint?.Invoke();
            if (_failure is not null)
            {
                throw _failure;
            }
        }

        var limit = Math.Min(buffer.Length, _maxRead);
        if (_failAfter >= 0 && _position < _failAfter)
        {
            limit = (int)Math.Min(limit, _failAfter - _position);
        }

        var read = _inner.Read(buffer[..limit]);
        _position += read;
        return read;
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        await Task.Yield();
        if (_failAfter >= 0 && _position >= _failAfter)
        {
            _onFailPoint?.Invoke();
            cancellationToken.ThrowIfCancellationRequested();
        }

        return Read(buffer.Span);
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override void Flush()
    {
    }

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _inner.Dispose();
        }

        base.Dispose(disposing);
    }
}

public static class TestData
{
    public static byte[] Bytes(int length, int seed = 1)
    {
        var data = new byte[length];
        new Random(seed).NextBytes(data);
        return data;
    }

    public static async Task<byte[]> ReadAllAsync(Stream stream, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(stream);
        using var buffer = new MemoryStream();
        await stream.CopyToAsync(buffer, cancellationToken);
        return buffer.ToArray();
    }
}
