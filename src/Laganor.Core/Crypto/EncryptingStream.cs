using System.Buffers;
using System.Security.Cryptography;

namespace Laganor.Core.Crypto;

public sealed class EncryptingStream : Stream
{
    private readonly Stream _source;
    private readonly bool _leaveOpen;
    private readonly int _chunkSize;
    private readonly ulong _maxChunkCount;
    private readonly AesGcm _aes;
    private readonly byte[] _noncePrefix;
    private byte[]? _plain;
    private byte[]? _sealed;
    private ReadOnlyMemory<byte> _pending;
    private ulong _counter;
    private bool _finished;
    private bool _disposed;

    public EncryptingStream(Stream source, MasterKey key, int chunkSize = BackupCipher.DefaultChunkSize, bool leaveOpen = false)
        : this(
            source,
            key,
            ValidChunkSize(chunkSize),
            RandomNumberGenerator.GetBytes(BackupFileHeader.SaltSize),
            RandomNumberGenerator.GetBytes(BackupFileHeader.NoncePrefixSize),
            BackupCipher.MaxChunkCount,
            leaveOpen)
    {
    }

    internal EncryptingStream(
        Stream source,
        MasterKey key,
        int chunkSize,
        byte[] salt,
        byte[] noncePrefix,
        ulong maxChunkCount,
        bool leaveOpen)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(key);
        ArgumentOutOfRangeException.ThrowIfLessThan(chunkSize, 1);
        if (!source.CanRead)
        {
            throw new ArgumentException("The plaintext stream must be readable.", nameof(source));
        }

        _source = source;
        _leaveOpen = leaveOpen;
        _chunkSize = chunkSize;
        _maxChunkCount = maxChunkCount;
        KeyId = key.Id;
        var headerBytes = BackupFileHeader.Compose(chunkSize, key.Id, salt, noncePrefix);
        _aes = BackupCipher.CreateForEncryption(key, headerBytes);
        _noncePrefix = noncePrefix.ToArray();
        _pending = headerBytes;
        _plain = ArrayPool<byte>.Shared.Rent(chunkSize);
        _sealed = ArrayPool<byte>.Shared.Rent(chunkSize + BackupCipher.TagSize);
    }

    public KeyId KeyId { get; }

    public int ChunkSize => _chunkSize;

    public long PlaintextBytesRead { get; private set; }

    public long CiphertextBytesProduced { get; private set; }

    public override bool CanRead => !_disposed;

    public override bool CanSeek => false;

    public override bool CanWrite => false;

    public override long Length => throw new NotSupportedException();

    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    public override int Read(byte[] buffer, int offset, int count)
    {
        ValidateBufferArguments(buffer, offset, count);
        return Read(buffer.AsSpan(offset, count));
    }

    public override int Read(Span<byte> buffer)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        while (true)
        {
            var taken = TakePending(buffer);
            if (taken > 0 || buffer.IsEmpty)
            {
                return taken;
            }

            if (_finished)
            {
                return 0;
            }

            var read = _source.ReadAtLeast(_plain.AsSpan(0, _chunkSize), _chunkSize, throwOnEndOfStream: false);
            SealChunk(read);
        }
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
    {
        ValidateBufferArguments(buffer, offset, count);
        return ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        while (true)
        {
            var taken = TakePending(buffer.Span);
            if (taken > 0 || buffer.IsEmpty)
            {
                return taken;
            }

            if (_finished)
            {
                return 0;
            }

            var read = await _source.ReadAtLeastAsync(
                    _plain.AsMemory(0, _chunkSize),
                    _chunkSize,
                    throwOnEndOfStream: false,
                    cancellationToken)
                .ConfigureAwait(false);
            SealChunk(read);
        }
    }

    public override void Flush()
    {
    }

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (!_disposed && disposing)
        {
            _disposed = true;
            _aes.Dispose();
            ReturnBuffers();
            if (!_leaveOpen)
            {
                _source.Dispose();
            }
        }

        base.Dispose(disposing);
    }

    public override async ValueTask DisposeAsync()
    {
        if (!_disposed)
        {
            _disposed = true;
            _aes.Dispose();
            ReturnBuffers();
            if (!_leaveOpen)
            {
                await _source.DisposeAsync().ConfigureAwait(false);
            }
        }

        await base.DisposeAsync().ConfigureAwait(false);
    }

    private static int ValidChunkSize(int chunkSize)
    {
        if (!BackupCipher.IsValidChunkSize(chunkSize))
        {
            throw new ArgumentOutOfRangeException(
                nameof(chunkSize),
                chunkSize,
                $"The chunk size must be between {BackupCipher.MinChunkSize} and {BackupCipher.MaxChunkSize} bytes.");
        }

        return chunkSize;
    }

    private int TakePending(Span<byte> buffer)
    {
        if (_pending.IsEmpty || buffer.IsEmpty)
        {
            return 0;
        }

        var count = Math.Min(buffer.Length, _pending.Length);
        _pending.Span[..count].CopyTo(buffer);
        _pending = _pending[count..];
        CiphertextBytesProduced += count;
        return count;
    }

    private void SealChunk(int read)
    {
        if (_counter >= _maxChunkCount)
        {
            throw new BackupEncryptionException(
                BackupEncryptionErrors.PlaintextTooLarge,
                "The plaintext needs more chunks than the format allows.");
        }

        var final = read < _chunkSize;
        var plain = _plain!;
        var sealedChunk = _sealed!;
        BackupCipher.Seal(_aes, _noncePrefix, _counter, final, plain.AsSpan(0, read), sealedChunk.AsSpan(0, read + BackupCipher.TagSize));
        CryptographicOperations.ZeroMemory(plain.AsSpan(0, read));
        PlaintextBytesRead += read;
        _counter++;
        _finished = final;
        _pending = sealedChunk.AsMemory(0, read + BackupCipher.TagSize);
    }

    private void ReturnBuffers()
    {
        if (_plain is not null)
        {
            ArrayPool<byte>.Shared.Return(_plain, clearArray: true);
            _plain = null;
        }

        if (_sealed is not null)
        {
            ArrayPool<byte>.Shared.Return(_sealed);
            _sealed = null;
        }

        _pending = ReadOnlyMemory<byte>.Empty;
    }
}
