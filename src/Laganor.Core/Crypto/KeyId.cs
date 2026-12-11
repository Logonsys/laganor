using System.Buffers;
using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;
using System.Text;

namespace Laganor.Core.Crypto;

public readonly struct KeyId : IEquatable<KeyId>
{
    public const int Size = 16;
    public const int HexLength = Size * 2;
    public const int GroupLength = 4;
    public const char GroupSeparator = '-';
    public const int DisplayLength = HexLength + (HexLength / GroupLength) - 1;

    private readonly UInt128 _value;

    private KeyId(UInt128 value) => _value = value;

    private static ReadOnlySpan<byte> DerivationInfo => "Laganor key id v1"u8;

    public static KeyId FromBytes(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length != Size)
        {
            throw new ArgumentException($"A key id is exactly {Size} bytes.", nameof(bytes));
        }

        return new KeyId(BinaryPrimitives.ReadUInt128BigEndian(bytes));
    }

    public static KeyId Parse(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        return TryParse(text, out var id)
            ? id
            : throw new FormatException("The text is not a key id in plain or grouped hexadecimal form.");
    }

    public static bool TryParse([NotNullWhen(true)] string? text, out KeyId id)
    {
        id = default;
        Span<char> hex = stackalloc char[HexLength];
        if (text is null || !TryCollectHexDigits(text, hex))
        {
            return false;
        }

        Span<byte> bytes = stackalloc byte[Size];
        if (Convert.FromHexString(hex, bytes, out _, out var written) != OperationStatus.Done || written != Size)
        {
            return false;
        }

        id = FromBytes(bytes);
        return true;
    }

    public static bool operator ==(KeyId left, KeyId right) => left.Equals(right);

    public static bool operator !=(KeyId left, KeyId right) => !left.Equals(right);

    public void WriteTo(Span<byte> destination)
    {
        if (destination.Length < Size)
        {
            throw new ArgumentException($"The destination must hold at least {Size} bytes.", nameof(destination));
        }

        BinaryPrimitives.WriteUInt128BigEndian(destination, _value);
    }

    public byte[] ToByteArray()
    {
        var bytes = new byte[Size];
        WriteTo(bytes);
        return bytes;
    }

    public string ToHex()
    {
        Span<byte> bytes = stackalloc byte[Size];
        WriteTo(bytes);
        return Convert.ToHexStringLower(bytes);
    }

    public override string ToString()
    {
        var hex = ToHex();
        var builder = new StringBuilder(DisplayLength);
        for (var i = 0; i < hex.Length; i += GroupLength)
        {
            if (i > 0)
            {
                builder.Append(GroupSeparator);
            }

            builder.Append(hex, i, GroupLength);
        }

        return builder.ToString();
    }

    public bool Equals(KeyId other) => _value == other._value;

    public override bool Equals(object? obj) => obj is KeyId other && Equals(other);

    public override int GetHashCode() => _value.GetHashCode();

    internal static KeyId Derive(ReadOnlySpan<byte> masterKey)
    {
        Span<byte> id = stackalloc byte[Size];
        HKDF.DeriveKey(HashAlgorithmName.SHA256, masterKey, id, ReadOnlySpan<byte>.Empty, DerivationInfo);
        return FromBytes(id);
    }

    private static bool TryCollectHexDigits(string text, Span<char> hex)
    {
        var grouped = text.Length == DisplayLength;
        if (!grouped && text.Length != HexLength)
        {
            return false;
        }

        var written = 0;
        for (var i = 0; i < text.Length; i++)
        {
            var separatorPosition = grouped && (i + 1) % (GroupLength + 1) == 0;
            if (separatorPosition)
            {
                if (text[i] != GroupSeparator)
                {
                    return false;
                }

                continue;
            }

            if (!char.IsAsciiHexDigit(text[i]))
            {
                return false;
            }

            hex[written++] = text[i];
        }

        return written == HexLength;
    }
}
