using Laganor.Core.Crypto;
using Xunit;

namespace Laganor.Core.Tests.Crypto;

internal static class CipherTestSupport
{
    public const int TinyChunkSize = 16;

    public static readonly ChunkSizeRange TestRange = new(1, BackupCipher.MaxChunkSize);

    public static byte[] VectorKey { get; } = Sequence(0x00, MasterKey.Size);

    public static byte[] VectorSalt { get; } = Sequence(0x20, BackupFileHeader.SaltSize);

    public static byte[] VectorNoncePrefix { get; } = Sequence(0x40, BackupFileHeader.NoncePrefixSize);

    public static byte[] Sequence(int start, int length)
    {
        var bytes = new byte[length];
        for (var i = 0; i < length; i++)
        {
            bytes[i] = (byte)(start + i);
        }

        return bytes;
    }

    public static byte[] Pattern(int length, int seed = 0)
    {
        var bytes = new byte[length];
        for (var i = 0; i < length; i++)
        {
            bytes[i] = (byte)((i + seed) % 251);
        }

        return bytes;
    }

    public static async Task<byte[]> EncryptAsync(
        MasterKey key,
        byte[] plaintext,
        int chunkSize,
        byte[]? salt = null,
        byte[]? noncePrefix = null,
        ulong maxChunkCount = BackupCipher.MaxChunkCount)
    {
        using var source = new MemoryStream(plaintext);
        using var destination = new MemoryStream();
        await BackupCipher.EncryptWithParametersAsync(
            source,
            destination,
            key,
            chunkSize,
            salt ?? System.Security.Cryptography.RandomNumberGenerator.GetBytes(BackupFileHeader.SaltSize),
            noncePrefix ?? System.Security.Cryptography.RandomNumberGenerator.GetBytes(BackupFileHeader.NoncePrefixSize),
            maxChunkCount,
            TestContext.Current.CancellationToken);
        return destination.ToArray();
    }

    public static async Task<byte[]> DecryptAsync(MasterKey key, byte[] ciphertext, ulong maxChunkCount = BackupCipher.MaxChunkCount)
    {
        using var source = new MemoryStream(ciphertext);
        using var destination = new MemoryStream();
        await BackupCipher.DecryptWithParametersAsync(
            source, destination, key, TestRange, maxChunkCount, TestContext.Current.CancellationToken);
        return destination.ToArray();
    }

    public static async Task<BackupEncryptionException> DecryptFailsAsync(MasterKey key, byte[] ciphertext)
    {
        using var source = new MemoryStream(ciphertext);
        using var destination = new MemoryStream();
        var ex = await Assert.ThrowsAsync<BackupEncryptionException>(() => BackupCipher.DecryptWithParametersAsync(
            source, destination, key, TestRange, BackupCipher.MaxChunkCount, TestContext.Current.CancellationToken));
        return ex;
    }

    public static int RecordOffset(int chunkSize, int index) => BackupFileHeader.Size + (index * (chunkSize + BackupCipher.TagSize));

    public static byte[] Splice(params byte[][] parts) => [.. parts.SelectMany(p => p)];

    public static byte[] Slice(byte[] data, int offset, int length) => data.AsSpan(offset, length).ToArray();
}

internal sealed class NonSeekableStream(Stream inner, int maxReadSize = int.MaxValue) : Stream
{
    public int Reads { get; private set; }

    public override bool CanRead => inner.CanRead;

    public override bool CanSeek => false;

    public override bool CanWrite => inner.CanWrite;

    public override long Length => throw new NotSupportedException();

    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    public override void Flush() => inner.Flush();

    public override int Read(byte[] buffer, int offset, int count)
    {
        Reads++;
        return inner.Read(buffer, offset, Math.Min(count, maxReadSize));
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        Reads++;
        await Task.Yield();
        return await inner.ReadAsync(buffer[..Math.Min(buffer.Length, maxReadSize)], cancellationToken);
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        => inner.WriteAsync(buffer, cancellationToken);

    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        => inner.WriteAsync(buffer, offset, count, cancellationToken);

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) => inner.Write(buffer, offset, count);
}
