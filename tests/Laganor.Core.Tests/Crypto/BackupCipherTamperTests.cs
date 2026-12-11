using System.Buffers.Binary;
using Laganor.Core.Crypto;
using Xunit;
using static Laganor.Core.Tests.Crypto.CipherTestSupport;

namespace Laganor.Core.Tests.Crypto;

public sealed class BackupCipherTamperTests : IDisposable
{
    private const int Chunk = TinyChunkSize;
    private const int RecordSize = Chunk + BackupCipher.TagSize;

    private static readonly string[] _anyFailure =
    [
        BackupEncryptionErrors.Corrupted, BackupEncryptionErrors.Truncated, BackupEncryptionErrors.UnsupportedFormat,
        BackupEncryptionErrors.UnknownKey, BackupEncryptionErrors.WrongKey,
    ];

    private readonly MasterKey _key = MasterKey.FromBytes(VectorKey);
    private readonly byte[] _plaintext = Pattern((3 * Chunk) + 5);

    public void Dispose() => _key.Dispose();

    [Fact]
    public async Task EveryBitFlipAnywhereFails()
    {
        var ciphertext = await EncryptAsync(_key, _plaintext, Chunk);

        for (var position = 0; position < ciphertext.Length; position++)
        {
            for (var bit = 0; bit < 8; bit++)
            {
                var tampered = (byte[])ciphertext.Clone();
                tampered[position] ^= (byte)(1 << bit);

                var ex = await DecryptFailsAsync(_key, tampered);
                Assert.Contains(ex.Code, _anyFailure);
            }
        }
    }

    [Fact]
    public async Task BitFlipsInEachHeaderFieldReportTheExpectedFailure()
    {
        var ciphertext = await EncryptAsync(_key, _plaintext, Chunk);

        Assert.Equal(BackupEncryptionErrors.UnsupportedFormat, (await FlipAsync(ciphertext, 0)).Code);
        Assert.Equal(BackupEncryptionErrors.UnsupportedFormat, (await FlipAsync(ciphertext, BackupFileHeader.VersionOffset)).Code);
        Assert.Equal(BackupEncryptionErrors.UnsupportedFormat, (await FlipAsync(ciphertext, BackupFileHeader.SuiteOffset)).Code);
        Assert.Equal(BackupEncryptionErrors.UnsupportedFormat, (await FlipAsync(ciphertext, BackupFileHeader.ChunkSizeOffset, 0x80)).Code);
        Assert.Equal(BackupEncryptionErrors.Corrupted, (await FlipAsync(ciphertext, BackupFileHeader.ChunkSizeOffset + 3)).Code);
        Assert.Equal(BackupEncryptionErrors.WrongKey, (await FlipAsync(ciphertext, BackupFileHeader.KeyIdOffset)).Code);
        Assert.Equal(BackupEncryptionErrors.Corrupted, (await FlipAsync(ciphertext, BackupFileHeader.SaltOffset)).Code);
        Assert.Equal(BackupEncryptionErrors.Corrupted, (await FlipAsync(ciphertext, BackupFileHeader.NoncePrefixOffset)).Code);
        Assert.Equal(BackupEncryptionErrors.Corrupted, (await FlipAsync(ciphertext, BackupFileHeader.CommitmentOffset)).Code);
        Assert.Equal(BackupEncryptionErrors.Corrupted, (await FlipAsync(ciphertext, BackupFileHeader.Size)).Code);
        Assert.Equal(BackupEncryptionErrors.Corrupted, (await FlipAsync(ciphertext, ciphertext.Length - 1)).Code);
    }

    [Fact]
    public async Task TruncationAtEveryLengthFails()
    {
        var ciphertext = await EncryptAsync(_key, _plaintext, Chunk);

        for (var length = 0; length < ciphertext.Length; length++)
        {
            var ex = await DecryptFailsAsync(_key, ciphertext[..length]);
            Assert.True(
                ex.Code is BackupEncryptionErrors.Truncated or BackupEncryptionErrors.Corrupted,
                $"length {length}: {ex.Code}");
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(3)]
    [InlineData(BackupFileHeader.Size - 1)]
    public async Task TruncationInsideTheHeaderIsReportedAsTruncated(int length)
    {
        var ciphertext = await EncryptAsync(_key, _plaintext, Chunk);

        Assert.Equal(BackupEncryptionErrors.Truncated, (await DecryptFailsAsync(_key, ciphertext[..length])).Code);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public async Task TruncationExactlyAtAChunkBoundaryIsReportedAsTruncated(int records)
    {
        var ciphertext = await EncryptAsync(_key, _plaintext, Chunk);

        var ex = await DecryptFailsAsync(_key, ciphertext[..RecordOffset(Chunk, records)]);

        Assert.Equal(BackupEncryptionErrors.Truncated, ex.Code);
    }

    [Fact]
    public async Task DroppingTheEmptyFinalChunkOfAnExactMultipleIsDetected()
    {
        var ciphertext = await EncryptAsync(_key, Pattern(3 * Chunk), Chunk);
        Assert.Equal(RecordOffset(Chunk, 3) + BackupCipher.TagSize, ciphertext.Length);

        var ex = await DecryptFailsAsync(_key, ciphertext[..RecordOffset(Chunk, 3)]);

        Assert.Equal(BackupEncryptionErrors.Truncated, ex.Code);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(BackupCipher.TagSize)]
    [InlineData(RecordSize)]
    [InlineData(RecordSize + 1)]
    public async Task AppendedBytesFail(int count)
    {
        foreach (var plaintext in new[] { _plaintext, Pattern(3 * Chunk), Array.Empty<byte>() })
        {
            var ciphertext = await EncryptAsync(_key, plaintext, Chunk);

            var ex = await DecryptFailsAsync(_key, Splice(ciphertext, Pattern(count, seed: 9)));

            Assert.Equal(BackupEncryptionErrors.Corrupted, ex.Code);
        }
    }

    [Fact]
    public async Task AppendingAValidFinalChunkAfterTheFinalChunkFails()
    {
        var ciphertext = await EncryptAsync(_key, Pattern(3 * Chunk), Chunk);
        var finalRecord = ciphertext[RecordOffset(Chunk, 3)..];

        var ex = await DecryptFailsAsync(_key, Splice(ciphertext, finalRecord));

        Assert.Equal(BackupEncryptionErrors.Corrupted, ex.Code);
    }

    [Fact]
    public async Task ReorderedChunksFail()
    {
        var ciphertext = await EncryptAsync(_key, _plaintext, Chunk);

        var swapped = Splice(Header(ciphertext), Record(ciphertext, 1), Record(ciphertext, 0), Rest(ciphertext, 2));

        Assert.Equal(BackupEncryptionErrors.Corrupted, (await DecryptFailsAsync(_key, swapped)).Code);
    }

    [Fact]
    public async Task DuplicatedChunksFail()
    {
        var ciphertext = await EncryptAsync(_key, _plaintext, Chunk);

        var duplicated = Splice(Header(ciphertext), Record(ciphertext, 0), Record(ciphertext, 0), Rest(ciphertext, 1));

        Assert.Equal(BackupEncryptionErrors.Corrupted, (await DecryptFailsAsync(_key, duplicated)).Code);
    }

    [Fact]
    public async Task DroppedChunksFail()
    {
        var ciphertext = await EncryptAsync(_key, _plaintext, Chunk);

        var dropped = Splice(Header(ciphertext), Record(ciphertext, 0), Rest(ciphertext, 2));

        Assert.Equal(BackupEncryptionErrors.Corrupted, (await DecryptFailsAsync(_key, dropped)).Code);
    }

    [Fact]
    public async Task MarkingANonFinalChunkAsTheEndFails()
    {
        var ciphertext = await EncryptAsync(_key, _plaintext, Chunk);

        var cut = Splice(Header(ciphertext), Record(ciphertext, 0), Record(ciphertext, 1)[..^1]);

        Assert.Equal(BackupEncryptionErrors.Corrupted, (await DecryptFailsAsync(_key, cut)).Code);
    }

    [Fact]
    public async Task ChunksCannotBeSwappedBetweenFilesOfTheSameKey()
    {
        var first = await EncryptAsync(_key, _plaintext, Chunk);
        var second = await EncryptAsync(_key, _plaintext, Chunk);

        var mixed = Splice(Header(first), Record(second, 0), Rest(first, 1));
        var foreignHeader = Splice(Header(second), Rest(first, 0));

        Assert.Equal(BackupEncryptionErrors.Corrupted, (await DecryptFailsAsync(_key, mixed)).Code);
        Assert.Equal(BackupEncryptionErrors.Corrupted, (await DecryptFailsAsync(_key, foreignHeader)).Code);
    }

    [Fact]
    public async Task ChunkSwapProtectionComesFromTheRandomPerFileSalt()
    {
        var first = await EncryptAsync(_key, _plaintext, Chunk, VectorSalt, VectorNoncePrefix);
        var second = await EncryptAsync(_key, Pattern(_plaintext.Length, seed: 77), Chunk, VectorSalt, VectorNoncePrefix);
        Assert.Equal(Header(first), Header(second));

        var mixed = Splice(Header(first), Record(second, 0), Rest(first, 1));

        Assert.Equal(Pattern(Chunk, seed: 77), (await DecryptAsync(_key, mixed))[..Chunk]);
    }

    [Fact]
    public async Task AWrongExplicitKeyIsReportedAsWrongKey()
    {
        var ciphertext = await EncryptAsync(_key, _plaintext, Chunk);
        using var other = MasterKey.Generate();

        var ex = await DecryptFailsAsync(other, ciphertext);

        Assert.Equal(BackupEncryptionErrors.WrongKey, ex.Code);
        Assert.Equal(_key.Id, ex.KeyId);
    }

    [Fact]
    public async Task ACommitmentMismatchUnderTheNamedKeyIsReportedAsCorrupted()
    {
        var ciphertext = await EncryptAsync(_key, _plaintext, Chunk);
        ciphertext[BackupFileHeader.CommitmentOffset + 5] ^= 0x80;

        var ex = await DecryptFailsAsync(_key, ciphertext);

        Assert.Equal(BackupEncryptionErrors.Corrupted, ex.Code);
    }

    [Theory]
    [InlineData(BackupFileHeader.VersionOffset, 2)]
    [InlineData(BackupFileHeader.VersionOffset, 0)]
    [InlineData(BackupFileHeader.SuiteOffset, 2)]
    public async Task UnsupportedVersionOrSuiteIsReportedAsSuch(int offset, byte value)
    {
        var ciphertext = await EncryptAsync(_key, _plaintext, Chunk);
        ciphertext[offset] = value;

        var ex = await DecryptFailsAsync(_key, ciphertext);

        Assert.Equal(BackupEncryptionErrors.UnsupportedFormat, ex.Code);
        Assert.Contains(value.ToString(System.Globalization.CultureInfo.InvariantCulture), ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task UnsupportedVersionIsReportedEvenWhenTheRestOfTheHeaderIsMissing()
    {
        var ex = await DecryptFailsAsync(_key, [.. "LGNR"u8, 2]);

        Assert.Equal(BackupEncryptionErrors.UnsupportedFormat, ex.Code);
    }

    [Fact]
    public async Task DataThatIsNotALaganorFileIsRejected()
    {
        var ex = await DecryptFailsAsync(_key, Pattern(500));

        Assert.Equal(BackupEncryptionErrors.UnsupportedFormat, ex.Code);
    }

    [Theory]
    [InlineData(0u)]
    [InlineData((uint)BackupCipher.MinChunkSize - 1)]
    [InlineData((uint)BackupCipher.MaxChunkSize + 1)]
    [InlineData(uint.MaxValue)]
    public async Task ProductionReaderRejectsChunkSizesOutsideTheRangeBeforeAllocating(uint chunkSize)
    {
        var ciphertext = await EncryptAsync(_key, _plaintext, Chunk);
        BinaryPrimitives.WriteUInt32BigEndian(ciphertext.AsSpan(BackupFileHeader.ChunkSizeOffset), chunkSize);

        var ex = await Assert.ThrowsAsync<BackupEncryptionException>(() => BackupCipher.DecryptAsync(
            new MemoryStream(ciphertext), new MemoryStream(), _key, TestContext.Current.CancellationToken));

        Assert.Equal(BackupEncryptionErrors.UnsupportedFormat, ex.Code);
    }

    [Fact]
    public async Task ProductionReaderRejectsTheTestOnlyChunkSize()
    {
        var ciphertext = await EncryptAsync(_key, _plaintext, Chunk);

        var ex = await Assert.ThrowsAsync<BackupEncryptionException>(() => BackupCipher.DecryptAsync(
            new MemoryStream(ciphertext), new MemoryStream(), _key, TestContext.Current.CancellationToken));

        Assert.Equal(BackupEncryptionErrors.UnsupportedFormat, ex.Code);
    }

    [Fact]
    public async Task NothingIsWrittenForAChunkThatFailsAuthentication()
    {
        var ciphertext = await EncryptAsync(_key, _plaintext, Chunk);
        ciphertext[RecordOffset(Chunk, 1) + 3] ^= 0x01;
        using var destination = new MemoryStream();

        await Assert.ThrowsAsync<BackupEncryptionException>(() => BackupCipher.DecryptWithParametersAsync(
            new MemoryStream(ciphertext), destination, _key, TestRange, BackupCipher.MaxChunkCount, TestContext.Current.CancellationToken));

        Assert.Equal(_plaintext[..Chunk], destination.ToArray());
    }

    [Fact]
    public async Task NothingIsWrittenWhenTheHeaderFailsAuthentication()
    {
        var ciphertext = await EncryptAsync(_key, _plaintext, Chunk);
        ciphertext[BackupFileHeader.SaltOffset] ^= 0x01;
        using var destination = new MemoryStream();

        await Assert.ThrowsAsync<BackupEncryptionException>(() => BackupCipher.DecryptWithParametersAsync(
            new MemoryStream(ciphertext), destination, _key, TestRange, BackupCipher.MaxChunkCount, TestContext.Current.CancellationToken));

        Assert.Equal(0, destination.Length);
    }

    private static byte[] Header(byte[] ciphertext) => ciphertext[..BackupFileHeader.Size];

    private static byte[] Record(byte[] ciphertext, int index) => Slice(ciphertext, RecordOffset(Chunk, index), RecordSize);

    private static byte[] Rest(byte[] ciphertext, int fromIndex) => ciphertext[RecordOffset(Chunk, fromIndex)..];

    private Task<BackupEncryptionException> FlipAsync(byte[] ciphertext, int position, byte mask = 0x01)
    {
        var tampered = (byte[])ciphertext.Clone();
        tampered[position] ^= mask;
        return DecryptFailsAsync(_key, tampered);
    }
}
