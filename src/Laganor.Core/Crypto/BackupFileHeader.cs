using System.Buffers.Binary;

namespace Laganor.Core.Crypto;

internal readonly record struct ChunkSizeRange(int Min, int Max)
{
    public static ChunkSizeRange Production { get; } = new(BackupCipher.MinChunkSize, BackupCipher.MaxChunkSize);

    public bool Contains(long chunkSize) => chunkSize >= Min && chunkSize <= Max;
}

public sealed class BackupFileHeader
{
    public const int Size = 97;
    public const byte FormatVersion1 = 1;
    public const byte SuiteAes256GcmHkdfSha256 = 1;

    internal const int MagicOffset = 0;
    internal const int MagicLength = 4;
    internal const int VersionOffset = 4;
    internal const int SuiteOffset = 5;
    internal const int ChunkSizeOffset = 6;
    internal const int KeyIdOffset = 10;
    internal const int SaltOffset = 26;
    internal const int SaltSize = 32;
    internal const int NoncePrefixOffset = 58;
    internal const int NoncePrefixSize = 7;
    internal const int CommitmentOffset = 65;
    internal const int CommitmentSize = 32;
    internal const int AuthenticatedLength = CommitmentOffset;

    private readonly byte[] _bytes;

    private BackupFileHeader(byte[] bytes)
    {
        _bytes = bytes;
        ChunkSize = (int)BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(ChunkSizeOffset, sizeof(uint)));
        KeyId = KeyId.FromBytes(bytes.AsSpan(KeyIdOffset, KeyId.Size));
    }

    public int FormatVersion => _bytes[VersionOffset];

    public int AlgorithmSuite => _bytes[SuiteOffset];

    public int ChunkSize { get; }

    public KeyId KeyId { get; }

    internal static ReadOnlySpan<byte> Magic => "LGNR"u8;

    internal ReadOnlySpan<byte> Bytes => _bytes;

    internal ReadOnlySpan<byte> AuthenticatedBytes => _bytes.AsSpan(0, AuthenticatedLength);

    internal ReadOnlySpan<byte> Salt => _bytes.AsSpan(SaltOffset, SaltSize);

    internal ReadOnlySpan<byte> NoncePrefix => _bytes.AsSpan(NoncePrefixOffset, NoncePrefixSize);

    internal ReadOnlySpan<byte> Commitment => _bytes.AsSpan(CommitmentOffset, CommitmentSize);

    public static Task<BackupFileHeader> ReadAsync(Stream source, CancellationToken cancellationToken = default)
        => ReadAsync(source, ChunkSizeRange.Production, cancellationToken);

    internal static async Task<BackupFileHeader> ReadAsync(Stream source, ChunkSizeRange range, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(source);

        var buffer = new byte[Size];
        var read = await source.ReadAtLeastAsync(buffer, Size, throwOnEndOfStream: false, cancellationToken)
            .ConfigureAwait(false);
        return Parse(buffer.AsSpan(0, read), range);
    }

    internal static BackupFileHeader Parse(ReadOnlySpan<byte> data, ChunkSizeRange range)
    {
        var magicBytes = data[..Math.Min(data.Length, MagicLength)];
        if (!Magic.StartsWith(magicBytes))
        {
            throw Failure(BackupEncryptionErrors.UnsupportedFormat, "The data is not a Laganor encrypted backup.");
        }

        if (data.Length <= VersionOffset)
        {
            throw Truncated();
        }

        if (data[VersionOffset] != FormatVersion1)
        {
            throw Failure(
                BackupEncryptionErrors.UnsupportedFormat,
                $"Encrypted backup format version {data[VersionOffset]} is not supported.");
        }

        if (data.Length <= SuiteOffset)
        {
            throw Truncated();
        }

        if (data[SuiteOffset] != SuiteAes256GcmHkdfSha256)
        {
            throw Failure(
                BackupEncryptionErrors.UnsupportedFormat,
                $"Encrypted backup algorithm suite {data[SuiteOffset]} is not supported.");
        }

        if (data.Length < Size)
        {
            throw Truncated();
        }

        var chunkSize = BinaryPrimitives.ReadUInt32BigEndian(data.Slice(ChunkSizeOffset, sizeof(uint)));
        if (!range.Contains(chunkSize))
        {
            throw Failure(
                BackupEncryptionErrors.UnsupportedFormat,
                $"Encrypted backup chunk size {chunkSize} is outside the supported range {range.Min}..{range.Max}.");
        }

        return new BackupFileHeader(data[..Size].ToArray());
    }

    internal static byte[] Compose(int chunkSize, KeyId keyId, ReadOnlySpan<byte> salt, ReadOnlySpan<byte> noncePrefix)
    {
        if (salt.Length != SaltSize)
        {
            throw new ArgumentException($"The file salt is exactly {SaltSize} bytes.", nameof(salt));
        }

        if (noncePrefix.Length != NoncePrefixSize)
        {
            throw new ArgumentException($"The nonce prefix is exactly {NoncePrefixSize} bytes.", nameof(noncePrefix));
        }

        var bytes = new byte[Size];
        Magic.CopyTo(bytes.AsSpan(MagicOffset));
        bytes[VersionOffset] = FormatVersion1;
        bytes[SuiteOffset] = SuiteAes256GcmHkdfSha256;
        BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(ChunkSizeOffset), (uint)chunkSize);
        keyId.WriteTo(bytes.AsSpan(KeyIdOffset));
        salt.CopyTo(bytes.AsSpan(SaltOffset));
        noncePrefix.CopyTo(bytes.AsSpan(NoncePrefixOffset));
        return bytes;
    }

    internal static BackupFileHeader FromComposed(byte[] bytes) => new(bytes);

    private static BackupEncryptionException Truncated()
        => Failure(BackupEncryptionErrors.Truncated, "The encrypted backup ends inside its header.");

    private static BackupEncryptionException Failure(string code, string message) => new(code, message);
}
