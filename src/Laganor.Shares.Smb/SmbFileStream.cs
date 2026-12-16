using Laganor.Core.Staging;

namespace Laganor.Shares.Smb;

internal sealed class SmbFileStream : Stream
{
    private readonly SmbClient _client;
    private readonly SmbHandle _handle;
    private readonly bool _writable;
    private readonly string _address;
    private long _position;
    private long _length;
    private bool _closed;

    public SmbFileStream(SmbClient client, SmbHandle handle, long offset, bool writable, string address)
    {
        _client = client;
        _handle = handle;
        _position = offset;
        _length = Math.Max(handle.Length, offset);
        _writable = writable;
        _address = address;
    }

    public override bool CanRead => !_writable;

    public override bool CanSeek => false;

    public override bool CanWrite => _writable;

    public override long Length => _length;

    public override long Position
    {
        get => _position;
        set => throw new NotSupportedException();
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (_writable || buffer.Length == 0)
        {
            return 0;
        }

        try
        {
            var read = await _client.ReadAsync(_handle, _position, buffer, cancellationToken).ConfigureAwait(false);
            _position += read;
            return read;
        }
        catch (Exception exception) when (SmbErrors.Map(exception, _address) is { } mapped)
        {
            throw mapped;
        }
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (!_writable)
        {
            throw new NotSupportedException();
        }

        try
        {
            while (buffer.Length > 0)
            {
                var written = await _client.WriteAsync(_handle, _position, buffer, cancellationToken).ConfigureAwait(false);
                if (written <= 0)
                {
                    throw new StagingShareException(StagingShareCodes.Interrupted, $"{_address} accepted no data.");
                }

                _position += written;
                _length = Math.Max(_length, _position);
                buffer = buffer[written..];
            }
        }
        catch (Exception exception) when (SmbErrors.Map(exception, _address) is { } mapped)
        {
            throw mapped;
        }
    }

    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        => WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override async Task FlushAsync(CancellationToken cancellationToken)
    {
        if (_writable && !_closed)
        {
            try
            {
                await _client.FlushAsync(_handle, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (SmbErrors.Map(exception, _address) is { } mapped)
            {
                throw mapped;
            }
        }
    }

    public override async ValueTask DisposeAsync()
    {
        if (!_closed)
        {
            _closed = true;
            try
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                await _client.CloseAsync(_handle, timeout.Token).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is IOException or TimeoutException or OperationCanceledException or SmbStatusException or SmbProtocolException)
            {
            }
        }

        await base.DisposeAsync().ConfigureAwait(false);
    }

    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    public override void Flush()
    {
    }

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();
}
