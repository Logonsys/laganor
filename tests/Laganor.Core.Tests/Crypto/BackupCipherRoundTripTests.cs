using Laganor.Core.Crypto;
using Xunit;
using static Laganor.Core.Tests.Crypto.CipherTestSupport;

namespace Laganor.Core.Tests.Crypto;

public sealed class BackupCipherRoundTripTests
{
    private const int Chunk = BackupCipher.MinChunkSize;

    public static TheoryData<int> ProductionSizes => new()
    {
        0, 1, Chunk - 1, Chunk, Chunk + 1, (3 * Chunk) + 17, 2 * Chunk, 4 * Chunk,
    };

    [Theory]
    [MemberData(nameof(ProductionSizes))]
    public async Task RoundTripsThroughThePublicApi(int size)
    {
        using var key = MasterKey.Generate();
        var plaintext = Pattern(size, seed: size);

        using var encrypted = new MemoryStream();
        await BackupCipher.EncryptAsync(new MemoryStream(plaintext), encrypted, key, Chunk, TestContext.Current.CancellationToken);
        var ciphertext = encrypted.ToArray();

        Assert.Equal(ExpectedLength(size, Chunk), ciphertext.Length);
        using var decrypted = new MemoryStream();
        await BackupCipher.DecryptAsync(new MemoryStream(ciphertext), decrypted, key, TestContext.Current.CancellationToken);
        Assert.Equal(plaintext, decrypted.ToArray());
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(15)]
    [InlineData(16)]
    [InlineData(17)]
    [InlineData(48)]
    [InlineData(100)]
    public async Task RoundTripsWithATinyChunkSize(int size)
    {
        using var key = MasterKey.Generate();
        var plaintext = Pattern(size, seed: 3);

        var ciphertext = await EncryptAsync(key, plaintext, TinyChunkSize);

        Assert.Equal(ExpectedLength(size, TinyChunkSize), ciphertext.Length);
        Assert.Equal(plaintext, await DecryptAsync(key, ciphertext));
    }

    [Fact]
    public async Task ExactMultipleEndsWithAnEmptyFinalChunkAndOneShortOfItDoesNot()
    {
        using var key = MasterKey.Generate();

        var exact = await EncryptAsync(key, Pattern(2 * TinyChunkSize), TinyChunkSize);
        var shortByOne = await EncryptAsync(key, Pattern((2 * TinyChunkSize) - 1), TinyChunkSize);

        Assert.Equal(RecordOffset(TinyChunkSize, 2) + BackupCipher.TagSize, exact.Length);
        Assert.Equal(RecordOffset(TinyChunkSize, 1) + (TinyChunkSize - 1) + BackupCipher.TagSize, shortByOne.Length);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(7)]
    [InlineData(4096)]
    public async Task NonSeekableShortReadStreamsRoundTrip(int maxReadSize)
    {
        using var key = MasterKey.Generate();
        var plaintext = Pattern((2 * Chunk) + 123);

        using var encryptedBuffer = new MemoryStream();
        var plainSource = new NonSeekableStream(new MemoryStream(plaintext), maxReadSize);
        await BackupCipher.EncryptAsync(
            plainSource, new NonSeekableStream(encryptedBuffer), key, Chunk, TestContext.Current.CancellationToken);

        using var decryptedBuffer = new MemoryStream();
        var cipherSource = new NonSeekableStream(new MemoryStream(encryptedBuffer.ToArray()), maxReadSize);
        await BackupCipher.DecryptAsync(
            cipherSource, new NonSeekableStream(decryptedBuffer), key, TestContext.Current.CancellationToken);

        Assert.Equal(plaintext, decryptedBuffer.ToArray());
        Assert.True(plainSource.Reads > 1);
        Assert.True(cipherSource.Reads > 1);
    }

    [Fact]
    public async Task EveryFileGetsAFreshSaltAndNoncePrefix()
    {
        using var key = MasterKey.Generate();
        var plaintext = Pattern(100);

        using var first = new MemoryStream();
        using var second = new MemoryStream();
        await BackupCipher.EncryptAsync(new MemoryStream(plaintext), first, key, Chunk, TestContext.Current.CancellationToken);
        await BackupCipher.EncryptAsync(new MemoryStream(plaintext), second, key, Chunk, TestContext.Current.CancellationToken);

        var a = first.ToArray();
        var b = second.ToArray();
        Assert.NotEqual(
            a.AsSpan(BackupFileHeader.SaltOffset, BackupFileHeader.SaltSize).ToArray(),
            b.AsSpan(BackupFileHeader.SaltOffset, BackupFileHeader.SaltSize).ToArray());
        Assert.NotEqual(
            a.AsSpan(BackupFileHeader.NoncePrefixOffset, BackupFileHeader.NoncePrefixSize).ToArray(),
            b.AsSpan(BackupFileHeader.NoncePrefixOffset, BackupFileHeader.NoncePrefixSize).ToArray());
        Assert.NotEqual(a.AsSpan(BackupFileHeader.Size).ToArray(), b.AsSpan(BackupFileHeader.Size).ToArray());
    }

    [Fact]
    public async Task HeaderDescribesTheFile()
    {
        using var key = MasterKey.Generate();
        var ciphertext = await EncryptAsync(key, Pattern(10), 1000);

        var header = await BackupFileHeader.ReadAsync(
            new MemoryStream(ciphertext), TestRange, TestContext.Current.CancellationToken);

        Assert.Equal(1, header.FormatVersion);
        Assert.Equal(1, header.AlgorithmSuite);
        Assert.Equal(1000, header.ChunkSize);
        Assert.Equal(key.Id, header.KeyId);
    }

    [Theory]
    [InlineData(BackupCipher.MinChunkSize - 1)]
    [InlineData(BackupCipher.MaxChunkSize + 1)]
    [InlineData(0)]
    [InlineData(-1)]
    public async Task EncryptRejectsChunkSizesOutsideTheRange(int chunkSize)
    {
        using var key = MasterKey.Generate();

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => BackupCipher.EncryptAsync(
            new MemoryStream([1]), new MemoryStream(), key, chunkSize, TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData(BackupCipher.MinChunkSize)]
    [InlineData(BackupCipher.MaxChunkSize)]
    public async Task ChunkSizeBoundsAreAccepted(int chunkSize)
    {
        using var key = MasterKey.Generate();
        var plaintext = Pattern(1000);

        using var encrypted = new MemoryStream();
        await BackupCipher.EncryptAsync(new MemoryStream(plaintext), encrypted, key, chunkSize, TestContext.Current.CancellationToken);
        using var decrypted = new MemoryStream();
        await BackupCipher.DecryptAsync(new MemoryStream(encrypted.ToArray()), decrypted, key, TestContext.Current.CancellationToken);

        Assert.Equal(plaintext, decrypted.ToArray());
    }

    [Fact]
    public async Task EncryptHonoursCancellation()
    {
        using var key = MasterKey.Generate();
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => BackupCipher.EncryptAsync(
            new NonSeekableStream(new MemoryStream(Pattern(3 * Chunk))), new MemoryStream(), key, Chunk, cts.Token));
    }

    [Fact]
    public async Task DecryptHonoursCancellationBetweenChunks()
    {
        using var key = MasterKey.Generate();
        var ciphertext = await EncryptAsync(key, Pattern(10 * Chunk), Chunk);
        using var cts = new CancellationTokenSource();
        var destination = new CancelAfterWritesStream(cts, writesBeforeCancel: 2);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => BackupCipher.DecryptAsync(
            new MemoryStream(ciphertext), destination, key, cts.Token));

        Assert.Equal(2 * Chunk, destination.Length);
    }

    [Fact]
    public async Task EncryptFailsWhenTheChunkCounterWouldOverflow()
    {
        using var key = MasterKey.Generate();

        Assert.NotEmpty(await EncryptAsync(key, Pattern((2 * TinyChunkSize) + 1), TinyChunkSize, maxChunkCount: 3));
        var ex = await Assert.ThrowsAsync<BackupEncryptionException>(
            () => EncryptAsync(key, Pattern(3 * TinyChunkSize), TinyChunkSize, maxChunkCount: 3));

        Assert.Equal(BackupEncryptionErrors.PlaintextTooLarge, ex.Code);
    }

    [Fact]
    public async Task DecryptRejectsMoreChunksThanTheCounterAllows()
    {
        using var key = MasterKey.Generate();
        var ciphertext = await EncryptAsync(key, Pattern(3 * TinyChunkSize), TinyChunkSize);

        var ex = await Assert.ThrowsAsync<BackupEncryptionException>(() => DecryptAsync(key, ciphertext, maxChunkCount: 3));

        Assert.Equal(BackupEncryptionErrors.Corrupted, ex.Code);
        Assert.Equal(Pattern(3 * TinyChunkSize), await DecryptAsync(key, ciphertext, maxChunkCount: 4));
    }

    private static long ExpectedLength(int size, int chunkSize)
        => BackupFileHeader.Size + size + (((size / chunkSize) + 1) * BackupCipher.TagSize);

    private sealed class CancelAfterWritesStream(CancellationTokenSource cts, int writesBeforeCancel) : MemoryStream
    {
        private int _writes;

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await base.WriteAsync(buffer, cancellationToken);
            if (++_writes == writesBeforeCancel)
            {
                await cts.CancelAsync();
            }
        }
    }
}
