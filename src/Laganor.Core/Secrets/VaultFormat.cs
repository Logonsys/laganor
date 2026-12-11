using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using Laganor.Core.Crypto;

namespace Laganor.Core.Secrets;

internal sealed record VaultHeader(int Version, string ProtectorId, KeyId KeyId, int Length);

internal static class VaultFormat
{
    public const byte Version1 = 1;
    public const int MagicLength = 4;
    public const int VersionOffset = 4;
    public const int ProtectorLengthOffset = 5;
    public const int ProtectorIdOffset = 6;
    public const int NonceSize = 12;
    public const int TagSize = 16;
    public const int MaxFileSize = 16 * 1024 * 1024;
    public const int MaxSecretSize = 1024 * 1024;
    public const int MaxSecretCount = 4096;

    private const int TimestampsSize = 2 * sizeof(long);
    private const int ContentKeySize = 32;

    public static ReadOnlySpan<byte> Magic => "LGNV"u8;

    private static ReadOnlySpan<byte> ContentKeyLabel => "Laganor vault v1"u8;

    public static int HeaderLength(int protectorIdLength) => ProtectorIdOffset + protectorIdLength + KeyId.Size + NonceSize;

    public static byte[] Seal(VaultKey key, string protectorId, ReadOnlySpan<byte> plaintext)
        => Seal(key, protectorId, plaintext, RandomNumberGenerator.GetBytes(NonceSize));

    public static byte[] Seal(VaultKey key, string protectorId, ReadOnlySpan<byte> plaintext, ReadOnlySpan<byte> nonce)
    {
        ArgumentNullException.ThrowIfNull(key);
        if (!VaultProtectorIds.IsValid(protectorId))
        {
            throw new ArgumentException("The protector id is not valid.", nameof(protectorId));
        }

        if (nonce.Length != NonceSize)
        {
            throw new ArgumentException($"The nonce is exactly {NonceSize} bytes.", nameof(nonce));
        }

        var headerLength = HeaderLength(protectorId.Length);
        var total = headerLength + plaintext.Length + TagSize;
        if (total > MaxFileSize)
        {
            throw new SecretVaultException(SecretVaultErrors.TooLarge, "The secret vault would exceed its maximum size.");
        }

        var file = new byte[total];
        Magic.CopyTo(file);
        file[VersionOffset] = Version1;
        file[ProtectorLengthOffset] = (byte)protectorId.Length;
        Encoding.ASCII.GetBytes(protectorId, file.AsSpan(ProtectorIdOffset));
        key.Id.WriteTo(file.AsSpan(ProtectorIdOffset + protectorId.Length));
        nonce.CopyTo(file.AsSpan(headerLength - NonceSize));

        using var aes = CreateCipher(key);
        aes.Encrypt(
            nonce,
            plaintext,
            file.AsSpan(headerLength, plaintext.Length),
            file.AsSpan(headerLength + plaintext.Length, TagSize),
            file.AsSpan(0, headerLength));
        return file;
    }

    public static VaultHeader ReadHeader(ReadOnlySpan<byte> file)
    {
        if (!file.StartsWith(Magic))
        {
            throw Corrupted("The file is not a Laganor secret vault.");
        }

        if (file.Length <= ProtectorLengthOffset)
        {
            throw Corrupted("The secret vault ends inside its header.");
        }

        if (file[VersionOffset] != Version1)
        {
            throw new SecretVaultException(
                SecretVaultErrors.UnsupportedVersion,
                $"Secret vault format version {file[VersionOffset]} is not supported.");
        }

        int protectorLength = file[ProtectorLengthOffset];
        if (protectorLength is 0 or > VaultProtectorIds.MaxLength || file.Length < ProtectorIdOffset + protectorLength)
        {
            throw Corrupted("The secret vault header is malformed.");
        }

        var protectorId = Encoding.ASCII.GetString(file.Slice(ProtectorIdOffset, protectorLength));
        if (!VaultProtectorIds.IsValid(protectorId))
        {
            throw Corrupted("The secret vault header names an invalid protector.");
        }

        var headerLength = HeaderLength(protectorLength);
        if (file.Length < headerLength + TagSize)
        {
            throw Corrupted("The secret vault is truncated.");
        }

        var keyId = KeyId.FromBytes(file.Slice(ProtectorIdOffset + protectorLength, KeyId.Size));
        return new VaultHeader(Version1, protectorId, keyId, headerLength);
    }

    public static byte[] Open(VaultKey key, VaultHeader header, ReadOnlySpan<byte> file)
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(header);

        if (key.Id != header.KeyId)
        {
            throw new SecretVaultException(
                SecretVaultErrors.WrongKey,
                $"The vault key {key.Id} does not open this secret vault; it was written with vault key {header.KeyId}.");
        }

        var cipherLength = file.Length - header.Length - TagSize;
        var plaintext = GC.AllocateUninitializedArray<byte>(cipherLength, pinned: true);
        using var aes = CreateCipher(key);
        try
        {
            aes.Decrypt(
                file.Slice(header.Length - NonceSize, NonceSize),
                file.Slice(header.Length, cipherLength),
                file.Slice(header.Length + cipherLength, TagSize),
                plaintext,
                file[..header.Length]);
            return plaintext;
        }
        catch (AuthenticationTagMismatchException ex)
        {
            CryptographicOperations.ZeroMemory(plaintext);
            throw Corrupted("The secret vault failed authentication; it is corrupted or was altered.", ex);
        }
    }

    public static byte[] SerializePayload(VaultContents contents)
    {
        ArgumentNullException.ThrowIfNull(contents);

        var length = TimestampsSize + sizeof(uint);
        foreach (var (name, value) in contents.Entries)
        {
            length += 1 + name.Length + sizeof(uint) + value.Length;
        }

        if (length > MaxFileSize)
        {
            throw new SecretVaultException(SecretVaultErrors.TooLarge, "The secret vault would exceed its maximum size.");
        }

        var payload = GC.AllocateUninitializedArray<byte>(length, pinned: true);
        var span = payload.AsSpan();
        BinaryPrimitives.WriteInt64BigEndian(span, contents.CreatedUtc.ToUnixTimeMilliseconds());
        BinaryPrimitives.WriteInt64BigEndian(span[sizeof(long)..], contents.UpdatedUtc.ToUnixTimeMilliseconds());
        span = span[TimestampsSize..];
        BinaryPrimitives.WriteUInt32BigEndian(span, (uint)contents.Count);
        span = span[sizeof(uint)..];
        foreach (var (name, value) in contents.Entries)
        {
            span[0] = (byte)name.Length;
            Encoding.ASCII.GetBytes(name, span[1..]);
            span = span[(1 + name.Length)..];
            BinaryPrimitives.WriteUInt32BigEndian(span, (uint)value.Length);
            value.CopyTo(span[sizeof(uint)..]);
            span = span[(sizeof(uint) + value.Length)..];
        }

        return payload;
    }

    public static VaultContents DeserializePayload(ReadOnlySpan<byte> payload)
    {
        if (payload.Length < TimestampsSize + sizeof(uint))
        {
            throw Corrupted("The secret vault payload is truncated.");
        }

        DateTimeOffset created;
        DateTimeOffset updated;
        try
        {
            created = DateTimeOffset.FromUnixTimeMilliseconds(BinaryPrimitives.ReadInt64BigEndian(payload));
            updated = DateTimeOffset.FromUnixTimeMilliseconds(BinaryPrimitives.ReadInt64BigEndian(payload[sizeof(long)..]));
        }
        catch (ArgumentOutOfRangeException ex)
        {
            throw Corrupted("The secret vault payload has an invalid timestamp.", ex);
        }

        var span = payload[TimestampsSize..];
        var count = BinaryPrimitives.ReadUInt32BigEndian(span);
        span = span[sizeof(uint)..];
        if (count > MaxSecretCount)
        {
            throw Corrupted("The secret vault payload declares too many secrets.");
        }

        var contents = new VaultContents(created, updated);
        try
        {
            string? previous = null;
            for (var i = 0; i < count; i++)
            {
                if (span.Length < 1 || span.Length < 1 + span[0] + sizeof(uint))
                {
                    throw Corrupted("The secret vault payload is truncated.");
                }

                var name = Encoding.ASCII.GetString(span.Slice(1, span[0]));
                span = span[(1 + name.Length)..];
                if (!SecretNames.IsValid(name) || (previous is not null && string.CompareOrdinal(previous, name) >= 0))
                {
                    throw Corrupted("The secret vault payload has an invalid, duplicate or unordered secret name.");
                }

                var valueLength = BinaryPrimitives.ReadUInt32BigEndian(span);
                span = span[sizeof(uint)..];
                if (valueLength > MaxSecretSize || valueLength > (uint)span.Length)
                {
                    throw Corrupted("The secret vault payload has a secret of an invalid length.");
                }

                contents.Set(name, span[..(int)valueLength]);
                span = span[(int)valueLength..];
                previous = name;
            }

            if (!span.IsEmpty)
            {
                throw Corrupted("The secret vault payload has data after its last secret.");
            }

            return contents;
        }
        catch
        {
            contents.Dispose();
            throw;
        }
    }

    private static AesGcm CreateCipher(VaultKey key)
    {
        Span<byte> contentKey = stackalloc byte[ContentKeySize];
        try
        {
            HKDF.DeriveKey(HashAlgorithmName.SHA256, key.Bytes, contentKey, ReadOnlySpan<byte>.Empty, ContentKeyLabel);
            return new AesGcm(contentKey, TagSize);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(contentKey);
        }
    }

    private static SecretVaultException Corrupted(string message, Exception? inner = null)
        => new(SecretVaultErrors.Corrupted, message, inner);
}

internal sealed class VaultContents : IDisposable
{
    private readonly SortedDictionary<string, byte[]> _entries = new(StringComparer.Ordinal);

    public VaultContents(DateTimeOffset createdUtc, DateTimeOffset updatedUtc)
    {
        CreatedUtc = createdUtc;
        UpdatedUtc = updatedUtc;
    }

    public DateTimeOffset CreatedUtc { get; }

    public DateTimeOffset UpdatedUtc { get; set; }

    public int Count => _entries.Count;

    public IEnumerable<KeyValuePair<string, byte[]>> Entries => _entries;

    public IReadOnlyList<string> Names => [.. _entries.Keys];

    public bool Contains(string name) => _entries.ContainsKey(name);

    public byte[]? CopyOf(string name) => _entries.TryGetValue(name, out var value) ? [.. value] : null;

    public void Set(string name, ReadOnlySpan<byte> value)
    {
        if (value.Length > VaultFormat.MaxSecretSize)
        {
            throw new SecretVaultException(
                SecretVaultErrors.TooLarge,
                $"A secret is at most {VaultFormat.MaxSecretSize} bytes.");
        }

        if (!_entries.ContainsKey(name) && _entries.Count >= VaultFormat.MaxSecretCount)
        {
            throw new SecretVaultException(
                SecretVaultErrors.TooLarge,
                $"The secret vault holds at most {VaultFormat.MaxSecretCount} secrets.");
        }

        var copy = GC.AllocateUninitializedArray<byte>(value.Length, pinned: true);
        value.CopyTo(copy);
        Remove(name);
        _entries[name] = copy;
    }

    public bool Remove(string name)
    {
        if (!_entries.Remove(name, out var value))
        {
            return false;
        }

        CryptographicOperations.ZeroMemory(value);
        return true;
    }

    public void Dispose()
    {
        foreach (var value in _entries.Values)
        {
            CryptographicOperations.ZeroMemory(value);
        }

        _entries.Clear();
    }
}
