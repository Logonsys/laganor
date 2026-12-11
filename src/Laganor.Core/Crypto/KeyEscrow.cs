using System.Buffers;
using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Laganor.Core.Crypto;

public static class KeyEscrow
{
    public const string FormatName = "laganor-key-escrow";
    public const int FormatVersion = 1;
    public const string KdfName = "pbkdf2-hmac-sha256";
    public const int DefaultIterations = 600_000;
    public const int MinIterations = 100_000;
    public const int MaxIterations = 10_000_000;
    public const int MinPassphraseLength = 12;
    public const int SaltSize = 16;
    public const int NonceSize = 12;
    public const int TagSize = 16;
    public const int MaxDocumentLength = 16 * 1024;

    public const string FormatProperty = "format";
    public const string VersionProperty = "version";
    public const string KeyIdProperty = "keyId";
    public const string KdfProperty = "kdf";
    public const string IterationsProperty = "iterations";
    public const string SaltProperty = "salt";
    public const string NonceProperty = "nonce";
    public const string CiphertextProperty = "ciphertext";

    private const int KeyEncryptionKeySize = 32;
    private const int SealedSize = MasterKey.Size + TagSize;

    private static readonly string[] _properties =
    [
        FormatProperty, VersionProperty, KeyIdProperty, KdfProperty, IterationsProperty, SaltProperty, NonceProperty,
        CiphertextProperty,
    ];

    private static readonly JsonWriterOptions _writerOptions = new() { Indented = true, NewLine = "\n" };

    public static string Export(MasterKey key, string passphrase, int iterations = DefaultIterations)
        => Export(
            key,
            passphrase,
            iterations,
            RandomNumberGenerator.GetBytes(SaltSize),
            RandomNumberGenerator.GetBytes(NonceSize));

    public static MasterKey Import(string document, string passphrase)
    {
        ArgumentNullException.ThrowIfNull(passphrase);
        var parsed = Parse(document);

        var aad = AssociatedData(parsed.KeyId, parsed.Iterations, parsed.Salt, parsed.Nonce);
        var plain = GC.AllocateUninitializedArray<byte>(MasterKey.Size, pinned: true);
        try
        {
            using (var aes = CreateCipher(passphrase, parsed.Salt, parsed.Iterations))
            {
                try
                {
                    aes.Decrypt(parsed.Nonce, parsed.Sealed.AsSpan(0, MasterKey.Size), parsed.Sealed.AsSpan(MasterKey.Size), plain, aad);
                }
                catch (AuthenticationTagMismatchException ex)
                {
                    throw new KeyringException(
                        KeyringErrors.EscrowWrongPassphrase,
                        "The escrow passphrase is wrong or the escrow document was altered.",
                        parsed.KeyId,
                        ex);
                }
            }

            var key = MasterKey.FromBytes(plain);
            if (key.Id != parsed.KeyId)
            {
                key.Dispose();
                throw new KeyringException(
                    KeyringErrors.EscrowKeyIdMismatch,
                    $"The escrowed key does not match the key id {parsed.KeyId} stated in the document.",
                    parsed.KeyId);
            }

            return key;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plain);
        }
    }

    public static KeyId ReadKeyId(string document) => Parse(document).KeyId;

    public static bool IsAcceptablePassphrase(string passphrase)
    {
        ArgumentNullException.ThrowIfNull(passphrase);
        return Normalize(passphrase).EnumerateRunes().Count() >= MinPassphraseLength;
    }

    internal static string Export(MasterKey key, string passphrase, int iterations, byte[] salt, byte[] nonce)
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(passphrase);
        ArgumentOutOfRangeException.ThrowIfLessThan(iterations, MinIterations);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(iterations, MaxIterations);
        if (salt.Length != SaltSize || nonce.Length != NonceSize)
        {
            throw new ArgumentException("The escrow salt or nonce has the wrong length.", nameof(salt));
        }

        if (!IsAcceptablePassphrase(passphrase))
        {
            throw new KeyringException(
                KeyringErrors.EscrowPassphraseTooShort,
                $"The escrow passphrase must have at least {MinPassphraseLength} characters.");
        }

        var aad = AssociatedData(key.Id, iterations, salt, nonce);
        var sealedKey = new byte[SealedSize];
        using (var aes = CreateCipher(passphrase, salt, iterations))
        {
            aes.Encrypt(nonce, key.Bytes, sealedKey.AsSpan(0, MasterKey.Size), sealedKey.AsSpan(MasterKey.Size), aad);
        }

        var buffer = new ArrayBufferWriter<byte>(1024);
        using (var writer = new Utf8JsonWriter(buffer, _writerOptions))
        {
            writer.WriteStartObject();
            writer.WriteString(FormatProperty, FormatName);
            writer.WriteNumber(VersionProperty, FormatVersion);
            writer.WriteString(KeyIdProperty, key.Id.ToHex());
            writer.WriteString(KdfProperty, KdfName);
            writer.WriteNumber(IterationsProperty, iterations);
            writer.WriteString(SaltProperty, Convert.ToHexStringLower(salt));
            writer.WriteString(NonceProperty, Convert.ToHexStringLower(nonce));
            writer.WriteString(CiphertextProperty, Convert.ToHexStringLower(sealedKey));
            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(buffer.WrittenSpan) + "\n";
    }

    internal static byte[] AssociatedData(KeyId keyId, int iterations, ReadOnlySpan<byte> salt, ReadOnlySpan<byte> nonce)
    {
        var format = Encoding.ASCII.GetBytes(FormatName);
        var kdf = Encoding.ASCII.GetBytes(KdfName);
        var aad = new byte[1 + format.Length + sizeof(uint) + KeyId.Size + 1 + kdf.Length + sizeof(uint) + SaltSize + NonceSize];
        var span = aad.AsSpan();
        span[0] = (byte)format.Length;
        span = span[1..];
        format.CopyTo(span);
        span = span[format.Length..];
        BinaryPrimitives.WriteUInt32BigEndian(span, FormatVersion);
        span = span[sizeof(uint)..];
        keyId.WriteTo(span);
        span = span[KeyId.Size..];
        span[0] = (byte)kdf.Length;
        span = span[1..];
        kdf.CopyTo(span);
        span = span[kdf.Length..];
        BinaryPrimitives.WriteUInt32BigEndian(span, (uint)iterations);
        span = span[sizeof(uint)..];
        salt.CopyTo(span);
        span = span[SaltSize..];
        nonce.CopyTo(span);
        return aad;
    }

    private static AesGcm CreateCipher(string passphrase, byte[] salt, int iterations)
    {
        var normalized = Normalize(passphrase);
        var passwordBytes = new byte[Encoding.UTF8.GetByteCount(normalized)];
        Span<byte> keyEncryptionKey = stackalloc byte[KeyEncryptionKeySize];
        try
        {
            Encoding.UTF8.GetBytes(normalized, passwordBytes);
            Rfc2898DeriveBytes.Pbkdf2(passwordBytes, salt, keyEncryptionKey, iterations, HashAlgorithmName.SHA256);
            return new AesGcm(keyEncryptionKey, TagSize);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(passwordBytes);
            CryptographicOperations.ZeroMemory(keyEncryptionKey);
        }
    }

    private static string Normalize(string passphrase) => passphrase.Normalize(NormalizationForm.FormC);

    private static ParsedEscrow Parse(string document)
    {
        ArgumentNullException.ThrowIfNull(document);
        if (document.Length > MaxDocumentLength)
        {
            throw Malformed("The escrow document is too large.");
        }

        JsonDocument json;
        try
        {
            json = JsonDocument.Parse(document);
        }
        catch (JsonException ex)
        {
            throw Malformed("The escrow document is not valid JSON.", ex);
        }

        using (json)
        {
            var root = json.RootElement;
            if (!StrictJson.TryGetFirst(root, FormatProperty, out var formatElement)
                || !StrictJson.TryGetString(formatElement, out var format)
                || !string.Equals(format, FormatName, StringComparison.Ordinal))
            {
                throw Malformed("The document is not a Laganor key escrow document.");
            }

            if (!StrictJson.TryGetFirst(root, VersionProperty, out var versionElement)
                || !StrictJson.TryGetInt32(versionElement, out var version))
            {
                throw Malformed("The escrow document has no version.");
            }

            if (version != FormatVersion)
            {
                throw new KeyringException(
                    KeyringErrors.EscrowUnsupportedVersion,
                    $"Key escrow format version {version} is not supported.");
            }

            if (!StrictJson.TryReadObject(root, _properties, out var properties)
                || !StrictJson.TryGetString(properties[KeyIdProperty], out var keyIdText)
                || !KeyId.TryParse(keyIdText, out var keyId)
                || !StrictJson.TryGetString(properties[KdfProperty], out var kdf)
                || !string.Equals(kdf, KdfName, StringComparison.Ordinal)
                || !StrictJson.TryGetInt32(properties[IterationsProperty], out var iterations)
                || iterations is < MinIterations or > MaxIterations
                || !StrictJson.TryGetHex(properties[SaltProperty], SaltSize, out var salt)
                || !StrictJson.TryGetHex(properties[NonceProperty], NonceSize, out var nonce)
                || !StrictJson.TryGetHex(properties[CiphertextProperty], SealedSize, out var sealedKey))
            {
                throw Malformed("The escrow document is malformed.");
            }

            return new ParsedEscrow(keyId, iterations, salt, nonce, sealedKey);
        }
    }

    private static KeyringException Malformed(string message, Exception? inner = null)
        => new(KeyringErrors.EscrowMalformed, message, innerException: inner);

    private sealed record ParsedEscrow(KeyId KeyId, int Iterations, byte[] Salt, byte[] Nonce, byte[] Sealed);
}
