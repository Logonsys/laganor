using System.Buffers.Text;
using System.Security.Cryptography;

namespace Laganor.Core.Secrets;

internal static class ExternalVaultKey
{
    public const int MaxFileSize = 4096;
    private const int MaxEncodedLength = 256;

    public static VaultKey FromBase64Text(string text, string source)
    {
        var trimmed = text.AsSpan().Trim();
        if (trimmed.Length == 0 || trimmed.Length > MaxEncodedLength)
        {
            throw Malformed(source);
        }

        var buffer = GC.AllocateUninitializedArray<byte>(MaxEncodedLength, pinned: true);
        try
        {
            if (!Convert.TryFromBase64Chars(trimmed, buffer, out var written) || written != VaultKey.Size)
            {
                throw Malformed(source);
            }

            return VaultKey.FromBytes(buffer.AsSpan(0, written));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(buffer);
        }
    }

    public static VaultKey FromBase64File(string path, string source)
    {
        byte[] content;
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (stream.Length > MaxFileSize)
            {
                throw Malformed(source);
            }

            content = GC.AllocateUninitializedArray<byte>((int)stream.Length, pinned: true);
            stream.ReadExactly(content);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            throw new SecretVaultException(
                SecretVaultErrors.KeyUnavailable,
                $"The vault key file named by {source} does not exist.",
                ex);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new SecretVaultException(
                SecretVaultErrors.KeyUnavailable,
                $"The vault key file named by {source} cannot be read.",
                ex);
        }

        try
        {
            var trimmed = Trim(content);
            if (trimmed.Length == 0 || trimmed.Length > MaxEncodedLength)
            {
                throw Malformed(source);
            }

            var decoded = GC.AllocateUninitializedArray<byte>(Base64.GetMaxDecodedFromUtf8Length(trimmed.Length), pinned: true);
            try
            {
                var status = Base64.DecodeFromUtf8(trimmed, decoded, out _, out var written);
                if (status != System.Buffers.OperationStatus.Done || written != VaultKey.Size)
                {
                    throw Malformed(source);
                }

                return VaultKey.FromBytes(decoded.AsSpan(0, written));
            }
            finally
            {
                CryptographicOperations.ZeroMemory(decoded);
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(content);
        }
    }

    private static ReadOnlySpan<byte> Trim(ReadOnlySpan<byte> content)
    {
        var start = 0;
        var end = content.Length;
        while (start < end && IsAsciiWhiteSpace(content[start]))
        {
            start++;
        }

        while (end > start && IsAsciiWhiteSpace(content[end - 1]))
        {
            end--;
        }

        return content[start..end];
    }

    private static bool IsAsciiWhiteSpace(byte value) => value is (byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n';

    private static SecretVaultException Malformed(string source)
        => new(
            SecretVaultErrors.KeyMalformed,
            $"The vault key from {source} is not the standard base64 encoding of exactly {VaultKey.Size} bytes.");
}
