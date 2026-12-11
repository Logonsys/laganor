using Laganor.Core.Crypto;
using Xunit;

namespace Laganor.Core.Tests.Crypto;

public sealed class EncryptingStreamTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static async Task<byte[]> PullAsync(Stream stream, int readSize)
    {
        using var output = new MemoryStream();
        var buffer = new byte[readSize];
        int read;
        while ((read = await stream.ReadAsync(buffer, Token)) > 0)
        {
            output.Write(buffer, 0, read);
        }

        return output.ToArray();
    }

    [Theory]
    [InlineData(0, 16, 1)]
    [InlineData(1, 16, 3)]
    [InlineData(15, 16, 7)]
    [InlineData(16, 16, 16)]
    [InlineData(48, 16, 5)]
    [InlineData(100, 16, 1000)]
    [InlineData(200_000, 65_536, 8192)]
    public async Task OutputIsByteIdenticalToTheFormatV1Encryptor(int length, int chunkSize, int readSize)
    {
        using var key = MasterKey.FromBytes(CipherTestSupport.VectorKey);
        var plaintext = CipherTestSupport.Pattern(length);
        var expected = await CipherTestSupport.EncryptAsync(key, plaintext, chunkSize, CipherTestSupport.VectorSalt, CipherTestSupport.VectorNoncePrefix);

        await using var stream = new EncryptingStream(
            new NonSeekableStream(new MemoryStream(plaintext), maxReadSize: 7),
            key,
            chunkSize,
            CipherTestSupport.VectorSalt,
            CipherTestSupport.VectorNoncePrefix,
            BackupCipher.MaxChunkCount,
            leaveOpen: false);
        var actual = await PullAsync(stream, readSize);

        Assert.Equal(expected, actual);
        Assert.Equal(length, stream.PlaintextBytesRead);
        Assert.Equal(actual.Length, stream.CiphertextBytesProduced);
        Assert.Equal(BackupCipher.EncryptedLength(length, chunkSize), actual.Length);
    }

    [Fact]
    public async Task SynchronousReadsProduceTheSameFormat()
    {
        using var key = MasterKey.Generate();
        var plaintext = CipherTestSupport.Pattern(300_000);

        using var stream = new EncryptingStream(new MemoryStream(plaintext), key, BackupCipher.MinChunkSize);
        using var output = new MemoryStream();
        stream.CopyTo(output, 1000);

        Assert.Equal(plaintext, await CipherTestSupport.DecryptAsync(key, output.ToArray()));
    }

    [Fact]
    public async Task EveryStreamUsesAFreshSaltAndNoncePrefix()
    {
        using var key = MasterKey.Generate();
        var plaintext = CipherTestSupport.Pattern(1000);

        await using var first = new EncryptingStream(new MemoryStream(plaintext), key, BackupCipher.MinChunkSize);
        await using var second = new EncryptingStream(new MemoryStream(plaintext), key, BackupCipher.MinChunkSize);
        var a = await PullAsync(first, 4096);
        var b = await PullAsync(second, 4096);

        Assert.NotEqual(
            a.AsSpan(BackupFileHeader.SaltOffset, BackupFileHeader.SaltSize).ToArray(),
            b.AsSpan(BackupFileHeader.SaltOffset, BackupFileHeader.SaltSize).ToArray());
        Assert.NotEqual(
            a.AsSpan(BackupFileHeader.NoncePrefixOffset, BackupFileHeader.NoncePrefixSize).ToArray(),
            b.AsSpan(BackupFileHeader.NoncePrefixOffset, BackupFileHeader.NoncePrefixSize).ToArray());
        Assert.Equal(plaintext, await CipherTestSupport.DecryptAsync(key, a));
        Assert.Equal(plaintext, await CipherTestSupport.DecryptAsync(key, b));
    }

    [Fact]
    public async Task ThePlaintextLimitOfTheFormatIsEnforced()
    {
        using var key = MasterKey.Generate();
        await using var stream = new EncryptingStream(
            new MemoryStream(CipherTestSupport.Pattern(64)),
            key,
            CipherTestSupport.TinyChunkSize,
            CipherTestSupport.VectorSalt,
            CipherTestSupport.VectorNoncePrefix,
            maxChunkCount: 2,
            leaveOpen: false);

        var ex = await Assert.ThrowsAsync<BackupEncryptionException>(() => PullAsync(stream, 4096));

        Assert.Equal(BackupEncryptionErrors.PlaintextTooLarge, ex.Code);
    }

    [Fact]
    public void InvalidChunkSizesAndUnreadableSourcesAreRejected()
    {
        using var key = MasterKey.Generate();

        Assert.Throws<ArgumentOutOfRangeException>(() => new EncryptingStream(new MemoryStream(), key, BackupCipher.MinChunkSize - 1));
        Assert.Throws<ArgumentException>(() => new EncryptingStream(new UnreadableStream(), key));
    }

    [Fact]
    public async Task TheSourceIsDisposedUnlessLeftOpen()
    {
        using var key = MasterKey.Generate();
        var owned = new MemoryStream([1]);
        var kept = new MemoryStream([1]);

        await new EncryptingStream(owned, key).DisposeAsync();
        await new EncryptingStream(kept, key, leaveOpen: true).DisposeAsync();

        Assert.False(owned.CanRead);
        Assert.True(kept.CanRead);
    }

    [Fact]
    public async Task TheEncryptorOpensStreamsForAnyKeyInTheKeyring()
    {
        var harness = new Fakes.StorageHarness();
        using (harness)
        {
            var original = harness.Encryptor.ActiveKeyId!.Value;
            harness.Keyring.Rotate();
            var plaintext = CipherTestSupport.Pattern(5000);

            await using var stream = harness.Encryptor.OpenEncryptingStream(new MemoryStream(plaintext), original, BackupCipher.MinChunkSize);
            var ciphertext = await PullAsync(stream, 512);
            var header = await BackupFileHeader.ReadAsync(new MemoryStream(ciphertext), Token);
            var roundTrip = await harness.Encryptor.DecryptBytesAsync(await harness.Encryptor.EncryptBytesAsync(plaintext, original, BackupCipher.MinChunkSize, Token), Token);

            Assert.Equal(original, header.KeyId);
            Assert.NotEqual(original, harness.Encryptor.ActiveKeyId);
            Assert.Equal(plaintext, roundTrip);
            Assert.Throws<BackupEncryptionException>(() => harness.Encryptor.OpenEncryptingStream(new MemoryStream(), KeyId.Parse(new string('0', 32)), BackupCipher.MinChunkSize));
        }
    }

    private sealed class UnreadableStream : MemoryStream
    {
        public override bool CanRead => false;
    }
}
