using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Laganor.Core.Identity;

public static class Totp
{
    public const int SecretBytes = 20;
    public const int DefaultDigits = 6;
    public const int StepSeconds = 30;
    public const int AcceptedDriftSteps = 1;
    public const string Algorithm = "SHA1";

    public static byte[] NewSecret() => RandomNumberGenerator.GetBytes(SecretBytes);

    public static long TimeStep(DateTimeOffset time) => Math.Max(0, time.ToUnixTimeSeconds()) / StepSeconds;

    [SuppressMessage("Security", "CA5350:Do Not Use Weak Cryptographic Algorithms", Justification = "RFC 6238 authenticator apps use HMAC-SHA1; the construction relies on HMAC, not on SHA-1 collision resistance.")]
    public static string Code(ReadOnlySpan<byte> secret, long timeStep, int digits = DefaultDigits)
    {
        if (secret.IsEmpty)
        {
            throw new ArgumentException("The secret is empty.", nameof(secret));
        }

        ArgumentOutOfRangeException.ThrowIfLessThan(timeStep, 0);
        ArgumentOutOfRangeException.ThrowIfLessThan(digits, 6);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(digits, 8);

        Span<byte> counter = stackalloc byte[8];
        BinaryPrimitives.WriteInt64BigEndian(counter, timeStep);
        Span<byte> hash = stackalloc byte[HMACSHA1.HashSizeInBytes];
        HMACSHA1.HashData(secret, counter, hash);
        var offset = hash[^1] & 0x0f;
        var binary = ((hash[offset] & 0x7f) << 24) | (hash[offset + 1] << 16) | (hash[offset + 2] << 8) | hash[offset + 3];
        CryptographicOperations.ZeroMemory(hash);
        var modulus = 1;
        for (var i = 0; i < digits; i++)
        {
            modulus *= 10;
        }

        return (binary % modulus).ToString(CultureInfo.InvariantCulture).PadLeft(digits, '0');
    }

    public static string? Normalize(string? code)
    {
        if (code is null)
        {
            return null;
        }

        var builder = new StringBuilder(DefaultDigits);
        foreach (var ch in code)
        {
            if (ch is ' ' or '-')
            {
                continue;
            }

            if (ch is < '0' or > '9' || builder.Length >= DefaultDigits)
            {
                return null;
            }

            builder.Append(ch);
        }

        return builder.Length == DefaultDigits ? builder.ToString() : null;
    }

    public static long? Match(ReadOnlySpan<byte> secret, string? code, DateTimeOffset now, long? lastAcceptedStep)
    {
        var normalized = Normalize(code);
        var current = TimeStep(now);
        long? matched = null;
        for (var step = current - AcceptedDriftSteps; step <= current + AcceptedDriftSteps; step++)
        {
            if (step < 0)
            {
                continue;
            }

            var expected = Code(secret, step);
            if (SecureTokens.FixedTimeEquals(expected, normalized ?? "-") && matched is null)
            {
                matched = step;
            }
        }

        if (normalized is null || matched is not { } accepted)
        {
            return null;
        }

        return lastAcceptedStep is { } last && accepted <= last ? null : accepted;
    }
}

public static class SecondFactorSecrets
{
    public const string ActivePrefix = "totp-";
    public const string PendingPrefix = "totp-pending-";

    public static string Active(string userId) => ActivePrefix + userId;

    public static string Pending(string userId) => PendingPrefix + userId;
}

public static class Base32
{
    private const string Alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";

    public static string Encode(ReadOnlySpan<byte> data)
    {
        var builder = new StringBuilder((data.Length * 8 + 4) / 5);
        var buffer = 0;
        var bits = 0;
        foreach (var value in data)
        {
            buffer = (buffer << 8) | value;
            bits += 8;
            while (bits >= 5)
            {
                builder.Append(Alphabet[(buffer >> (bits - 5)) & 31]);
                bits -= 5;
            }
        }

        if (bits > 0)
        {
            builder.Append(Alphabet[(buffer << (5 - bits)) & 31]);
        }

        return builder.ToString();
    }

    public static byte[]? Decode(string? text)
    {
        if (text is null)
        {
            return null;
        }

        var output = new List<byte>(text.Length * 5 / 8);
        var buffer = 0;
        var bits = 0;
        foreach (var raw in text)
        {
            if (raw is '=' or ' ' or '-')
            {
                continue;
            }

            var index = Alphabet.IndexOf(char.ToUpperInvariant(raw), StringComparison.Ordinal);
            if (index < 0)
            {
                return null;
            }

            buffer = (buffer << 5) | index;
            bits += 5;
            if (bits >= 8)
            {
                output.Add((byte)((buffer >> (bits - 8)) & 0xff));
                bits -= 8;
            }
        }

        return [.. output];
    }
}

public static class RecoveryCodes
{
    public const int Count = 10;
    public const int GroupLength = 4;
    public const int Groups = 4;

    private const string Alphabet = "abcdefghijkmnpqrstuvwxyz23456789";

    public static IReadOnlyList<string> Generate()
    {
        var codes = new List<string>(Count);
        while (codes.Count < Count)
        {
            var code = NewCode();
            if (!codes.Contains(code, StringComparer.Ordinal))
            {
                codes.Add(code);
            }
        }

        return codes;
    }

    public static string? Normalize(string? code)
    {
        if (code is null)
        {
            return null;
        }

        var builder = new StringBuilder(GroupLength * Groups);
        foreach (var raw in code)
        {
            if (raw is '-' or ' ')
            {
                continue;
            }

            var ch = char.ToLowerInvariant(raw);
            if (!Alphabet.Contains(ch, StringComparison.Ordinal) || builder.Length >= GroupLength * Groups)
            {
                return null;
            }

            builder.Append(ch);
        }

        return builder.Length == GroupLength * Groups ? builder.ToString() : null;
    }

    public static byte[]? Hash(string? code)
        => Normalize(code) is { } normalized ? SHA256.HashData(Encoding.ASCII.GetBytes(normalized)) : null;

    private static string NewCode()
    {
        Span<char> characters = stackalloc char[GroupLength * Groups];
        for (var i = 0; i < characters.Length; i++)
        {
            characters[i] = Alphabet[RandomNumberGenerator.GetInt32(Alphabet.Length)];
        }

        var builder = new StringBuilder((GroupLength + 1) * Groups);
        for (var group = 0; group < Groups; group++)
        {
            if (group > 0)
            {
                builder.Append('-');
            }

            builder.Append(characters.Slice(group * GroupLength, GroupLength));
        }

        return builder.ToString();
    }
}
