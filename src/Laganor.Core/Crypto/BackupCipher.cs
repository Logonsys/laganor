using System.Buffers;
using System.Buffers.Binary;
using System.Security.Cryptography;

namespace Laganor.Core.Crypto;

public static class BackupCipher
{
    public const int DefaultChunkSize = 4 * 1024 * 1024;
    public const int MinChunkSize = 64 * 1024;
    public const int MaxChunkSize = 64 * 1024 * 1024;
    public const int TagSize = 16;

    internal const int NonceSize = 12;
    internal const int ContentKeySize = 32;
    internal const ulong MaxChunkCount = 1UL << 32;
    internal const byte FinalFlag = 0x01;
    internal const byte NonFinalFlag = 0x00;

    private const int CounterOffset = BackupFileHeader.NoncePrefixSize;
    private const int FlagOffset = CounterOffset + sizeof(uint);
    private const int DerivedLength = ContentKeySize + BackupFileHeader.CommitmentSize;

    private static ReadOnlySpan<byte> FileKeyLabel => "Laganor backup v1"u8;

    public static bool IsValidChunkSize(int chunkSize) => ChunkSizeRange.Production.Contains(chunkSize);

    public static long EncryptedLength(long plaintextLength, int chunkSize)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(plaintextLength);
        ArgumentOutOfRangeException.ThrowIfLessThan(chunkSize, 1);
        return BackupFileHeader.Size + plaintextLength + (((plaintextLength / chunkSize) + 1) * TagSize);
    }

    public static Task EncryptAsync(
        Stream source,
        Stream destination,
        MasterKey key,
        int chunkSize = DefaultChunkSize,
        CancellationToken cancellationToken = default)
    {
        if (!IsValidChunkSize(chunkSize))
        {
            throw new ArgumentOutOfRangeException(
                nameof(chunkSize),
                chunkSize,
                $"The chunk size must be between {MinChunkSize} and {MaxChunkSize} bytes.");
        }

        var salt = RandomNumberGenerator.GetBytes(BackupFileHeader.SaltSize);
        var noncePrefix = RandomNumberGenerator.GetBytes(BackupFileHeader.NoncePrefixSize);
        return EncryptCoreAsync(source, destination, key, chunkSize, salt, noncePrefix, MaxChunkCount, cancellationToken);
    }

    public static async Task DecryptAsync(
        Stream source,
        Stream destination,
        MasterKey key,
        CancellationToken cancellationToken = default)
    {
        var header = await BackupFileHeader.ReadAsync(source, cancellationToken).ConfigureAwait(false);
        await DecryptAsync(header, source, destination, key, cancellationToken).ConfigureAwait(false);
    }

    public static Task DecryptAsync(
        BackupFileHeader header,
        Stream source,
        Stream destination,
        MasterKey key,
        CancellationToken cancellationToken = default)
        => DecryptCoreAsync(header, source, destination, key, MaxChunkCount, cancellationToken);

    internal static Task EncryptWithParametersAsync(
        Stream source,
        Stream destination,
        MasterKey key,
        int chunkSize,
        byte[] salt,
        byte[] noncePrefix,
        ulong maxChunkCount,
        CancellationToken cancellationToken)
    {
        if (chunkSize < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(chunkSize), chunkSize, "The chunk size must be positive.");
        }

        return EncryptCoreAsync(source, destination, key, chunkSize, salt, noncePrefix, maxChunkCount, cancellationToken);
    }

    internal static async Task DecryptWithParametersAsync(
        Stream source,
        Stream destination,
        MasterKey key,
        ChunkSizeRange range,
        ulong maxChunkCount,
        CancellationToken cancellationToken)
    {
        var header = await BackupFileHeader.ReadAsync(source, range, cancellationToken).ConfigureAwait(false);
        await DecryptCoreAsync(header, source, destination, key, maxChunkCount, cancellationToken).ConfigureAwait(false);
    }

    private static async Task EncryptCoreAsync(
        Stream source,
        Stream destination,
        MasterKey key,
        int chunkSize,
        byte[] salt,
        byte[] noncePrefix,
        ulong maxChunkCount,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(destination);
        ArgumentNullException.ThrowIfNull(key);

        var headerBytes = BackupFileHeader.Compose(chunkSize, key.Id, salt, noncePrefix);
        using var aes = CreateForEncryption(key, headerBytes);
        var header = BackupFileHeader.FromComposed(headerBytes);
        await destination.WriteAsync(headerBytes, cancellationToken).ConfigureAwait(false);

        var plain = ArrayPool<byte>.Shared.Rent(chunkSize);
        var sealedChunk = ArrayPool<byte>.Shared.Rent(chunkSize + TagSize);
        try
        {
            for (ulong counter = 0; ; counter++)
            {
                var read = await source.ReadAtLeastAsync(
                        plain.AsMemory(0, chunkSize),
                        chunkSize,
                        throwOnEndOfStream: false,
                        cancellationToken)
                    .ConfigureAwait(false);
                var final = read < chunkSize;
                if (counter >= maxChunkCount)
                {
                    throw new BackupEncryptionException(
                        BackupEncryptionErrors.PlaintextTooLarge,
                        "The plaintext needs more chunks than the format allows.");
                }

                Seal(aes, header.NoncePrefix, counter, final, plain.AsSpan(0, read), sealedChunk.AsSpan(0, read + TagSize));
                CryptographicOperations.ZeroMemory(plain.AsSpan(0, read));
                await destination.WriteAsync(sealedChunk.AsMemory(0, read + TagSize), cancellationToken)
                    .ConfigureAwait(false);
                if (final)
                {
                    break;
                }
            }

            await destination.FlushAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(plain, clearArray: true);
            ArrayPool<byte>.Shared.Return(sealedChunk);
        }
    }

    private static async Task DecryptCoreAsync(
        BackupFileHeader header,
        Stream source,
        Stream destination,
        MasterKey key,
        ulong maxChunkCount,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(header);
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(destination);
        ArgumentNullException.ThrowIfNull(key);

        using var aes = CreateForDecryption(key, header);
        var chunkSize = header.ChunkSize;
        var recordSize = chunkSize + TagSize;
        var record = ArrayPool<byte>.Shared.Rent(recordSize);
        var plain = ArrayPool<byte>.Shared.Rent(chunkSize);
        try
        {
            for (ulong counter = 0; ; counter++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var read = await source.ReadAtLeastAsync(
                        record.AsMemory(0, recordSize),
                        recordSize,
                        throwOnEndOfStream: false,
                        cancellationToken)
                    .ConfigureAwait(false);
                if (read < TagSize)
                {
                    throw new BackupEncryptionException(
                        BackupEncryptionErrors.Truncated,
                        $"The encrypted backup ends before its final chunk (chunk {counter}).");
                }

                if (counter >= maxChunkCount)
                {
                    throw new BackupEncryptionException(
                        BackupEncryptionErrors.Corrupted,
                        "The encrypted backup has more chunks than the format allows.");
                }

                var final = read < recordSize;
                var length = read - TagSize;
                if (!TryOpen(aes, header.NoncePrefix, counter, final, record.AsSpan(0, read), plain.AsSpan(0, length)))
                {
                    throw new BackupEncryptionException(
                        BackupEncryptionErrors.Corrupted,
                        $"Chunk {counter} of the encrypted backup failed authentication.");
                }

                await destination.WriteAsync(plain.AsMemory(0, length), cancellationToken).ConfigureAwait(false);
                CryptographicOperations.ZeroMemory(plain.AsSpan(0, length));
                if (final)
                {
                    break;
                }
            }

            if (await source.ReadAsync(record.AsMemory(0, 1), cancellationToken).ConfigureAwait(false) != 0)
            {
                throw new BackupEncryptionException(
                    BackupEncryptionErrors.Corrupted,
                    "The encrypted backup has data after its final chunk.");
            }

            await destination.FlushAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(plain, clearArray: true);
            ArrayPool<byte>.Shared.Return(record);
        }
    }

    internal static AesGcm CreateForEncryption(MasterKey key, byte[] headerBytes)
    {
        Span<byte> derived = stackalloc byte[DerivedLength];
        try
        {
            DeriveFileKeys(
                key,
                headerBytes.AsSpan(0, BackupFileHeader.AuthenticatedLength),
                headerBytes.AsSpan(BackupFileHeader.SaltOffset, BackupFileHeader.SaltSize),
                derived);
            derived[ContentKeySize..].CopyTo(headerBytes.AsSpan(BackupFileHeader.CommitmentOffset));
            return new AesGcm(derived[..ContentKeySize], TagSize);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(derived);
        }
    }

    private static AesGcm CreateForDecryption(MasterKey key, BackupFileHeader header)
    {
        Span<byte> derived = stackalloc byte[DerivedLength];
        try
        {
            DeriveFileKeys(key, header.AuthenticatedBytes, header.Salt, derived);
            if (!CryptographicOperations.FixedTimeEquals(derived[ContentKeySize..], header.Commitment))
            {
                throw CommitmentMismatch(key, header);
            }

            return new AesGcm(derived[..ContentKeySize], TagSize);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(derived);
        }
    }

    private static BackupEncryptionException CommitmentMismatch(MasterKey key, BackupFileHeader header)
        => key.Id == header.KeyId
            ? new BackupEncryptionException(
                BackupEncryptionErrors.Corrupted,
                "The encrypted backup header failed authentication.",
                header.KeyId)
            : new BackupEncryptionException(
                BackupEncryptionErrors.WrongKey,
                $"The encrypted backup was not made with key {key.Id}; it names key {header.KeyId}.",
                header.KeyId);

    private static void DeriveFileKeys(
        MasterKey key,
        ReadOnlySpan<byte> authenticatedHeader,
        ReadOnlySpan<byte> salt,
        Span<byte> derived)
    {
        Span<byte> info = stackalloc byte[FileKeyLabel.Length + BackupFileHeader.AuthenticatedLength];
        FileKeyLabel.CopyTo(info);
        authenticatedHeader.CopyTo(info[FileKeyLabel.Length..]);
        HKDF.DeriveKey(HashAlgorithmName.SHA256, key.Bytes, derived, salt, info);
    }

    private static void ComposeNonce(ReadOnlySpan<byte> noncePrefix, ulong counter, bool final, Span<byte> nonce)
    {
        noncePrefix.CopyTo(nonce);
        BinaryPrimitives.WriteUInt32BigEndian(nonce[CounterOffset..], checked((uint)counter));
        nonce[FlagOffset] = final ? FinalFlag : NonFinalFlag;
    }

    internal static void Seal(
        AesGcm aes,
        ReadOnlySpan<byte> noncePrefix,
        ulong counter,
        bool final,
        ReadOnlySpan<byte> plaintext,
        Span<byte> output)
    {
        Span<byte> nonce = stackalloc byte[NonceSize];
        ComposeNonce(noncePrefix, counter, final, nonce);
        aes.Encrypt(nonce, plaintext, output[..plaintext.Length], output[plaintext.Length..]);
    }

    private static bool TryOpen(
        AesGcm aes,
        ReadOnlySpan<byte> noncePrefix,
        ulong counter,
        bool final,
        ReadOnlySpan<byte> record,
        Span<byte> plaintext)
    {
        Span<byte> nonce = stackalloc byte[NonceSize];
        ComposeNonce(noncePrefix, counter, final, nonce);
        try
        {
            aes.Decrypt(nonce, record[..plaintext.Length], record[plaintext.Length..], plaintext);
            return true;
        }
        catch (AuthenticationTagMismatchException)
        {
            CryptographicOperations.ZeroMemory(plaintext);
            return false;
        }
    }
}
