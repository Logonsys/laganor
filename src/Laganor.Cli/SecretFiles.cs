using System.Security.Cryptography;
using System.Text;
using Laganor.Core.Crypto;

namespace Laganor.Cli;

internal static class SecretFiles
{
    public const int MaxKeyFileSize = 1024;
    public const int MaxPassphraseFileSize = 64 * 1024;
    public const int MaxEscrowFileSize = 64 * 1024;

    private static readonly UTF8Encoding _strictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    public static MasterKey ReadHexKey(string path)
    {
        var content = ReadAll(path, MaxKeyFileSize, TextKeys.ErrorInvalidKeyFile);
        Span<char> digits = stackalloc char[MasterKey.Size * 2];
        var raw = GC.AllocateUninitializedArray<byte>(MasterKey.Size, pinned: true);
        try
        {
            var trimmed = TrimAsciiWhiteSpace(content);
            if (trimmed.Length != digits.Length)
            {
                throw InvalidKeyFile();
            }

            for (var i = 0; i < trimmed.Length; i++)
            {
                if (!char.IsAsciiHexDigit((char)trimmed[i]))
                {
                    throw InvalidKeyFile();
                }

                digits[i] = (char)trimmed[i];
            }

            Convert.FromHexString(digits, raw, out _, out _);
            return MasterKey.FromBytes(raw);
        }
        finally
        {
            digits.Clear();
            CryptographicOperations.ZeroMemory(raw);
            CryptographicOperations.ZeroMemory(content);
        }
    }

    public static string ReadPassphrase(string path)
    {
        var content = ReadAll(path, MaxPassphraseFileSize, TextKeys.ErrorPassphraseFile);
        try
        {
            var length = content.Length;
            if (length > 0 && content[length - 1] == (byte)'\n')
            {
                length--;
                if (length > 0 && content[length - 1] == (byte)'\r')
                {
                    length--;
                }
            }

            return _strictUtf8.GetString(content, 0, length);
        }
        catch (DecoderFallbackException ex)
        {
            throw new CliFailure(ExitCodes.InvalidKeyMaterial, TextKeys.ErrorPassphraseFile, innerException: ex);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(content);
        }
    }

    public static string ReadEscrow(string path)
    {
        var content = ReadAll(path, MaxEscrowFileSize, TextKeys.ErrorInvalidEscrow);
        try
        {
            return _strictUtf8.GetString(content);
        }
        catch (DecoderFallbackException ex)
        {
            throw new CliFailure(ExitCodes.InvalidKeyMaterial, TextKeys.ErrorInvalidEscrow, innerException: ex);
        }
    }

    private static byte[] ReadAll(string path, int maxSize, string tooLargeKey)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (stream.Length > maxSize)
            {
                throw new CliFailure(ExitCodes.InvalidKeyMaterial, tooLargeKey);
            }

            var content = GC.AllocateUninitializedArray<byte>((int)stream.Length, pinned: true);
            stream.ReadExactly(content);
            return content;
        }
        catch (Exception ex) when (Failures.IsIo(ex))
        {
            throw Failures.Io(path, ex);
        }
    }

    private static ReadOnlySpan<byte> TrimAsciiWhiteSpace(ReadOnlySpan<byte> content)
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

    private static CliFailure InvalidKeyFile() => new(ExitCodes.InvalidKeyMaterial, TextKeys.ErrorInvalidKeyFile);
}
