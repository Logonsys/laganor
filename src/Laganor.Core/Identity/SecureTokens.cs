using System.Buffers;
using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;

namespace Laganor.Core.Identity;

public static class SecureTokens
{
    public const string ApiTokenPrefix = "lgn_";
    public const string SetupTokenPrefix = "lgs_";
    public const int TokenBytes = 32;
    public const int DisplayPrefixLength = 12;
    public const int MaxTokenLength = 128;

    private static readonly SearchValues<char> _base64UrlCharacters =
        SearchValues.Create("ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789-_");

    public static string NewToken(string prefix = "")
    {
        ArgumentNullException.ThrowIfNull(prefix);
        var bytes = RandomNumberGenerator.GetBytes(TokenBytes);
        try
        {
            return prefix + Base64Url.EncodeToString(bytes);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
        }
    }

    public static string NewId() => Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));

    public static byte[] Hash(string token)
    {
        ArgumentNullException.ThrowIfNull(token);
        return SHA256.HashData(Encoding.UTF8.GetBytes(token));
    }

    public static string DisplayPrefix(string token)
    {
        ArgumentNullException.ThrowIfNull(token);
        return token.Length <= DisplayPrefixLength ? token : token[..DisplayPrefixLength];
    }

    public static bool HasPlausibleShape(string? token, string prefix)
        => token is { Length: > 0 and <= MaxTokenLength }
           && token.StartsWith(prefix, StringComparison.Ordinal)
           && token.Length > prefix.Length
           && token.AsSpan(prefix.Length).IndexOfAnyExcept(_base64UrlCharacters) < 0;

    public static bool FixedTimeEquals(string first, string second)
    {
        ArgumentNullException.ThrowIfNull(first);
        ArgumentNullException.ThrowIfNull(second);
        return CryptographicOperations.FixedTimeEquals(Hash(first), Hash(second));
    }
}
