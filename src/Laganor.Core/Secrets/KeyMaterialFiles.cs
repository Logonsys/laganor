using System.Security.Cryptography;
using Laganor.Core.Platform;

namespace Laganor.Core.Secrets;

public static class KeyMaterialFiles
{
    public const string PendingSuffix = ".pending";
    public const string TempMarker = ".tmp-";

    public static byte[] Read(string path, int maxSize)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (stream.Length > maxSize)
            {
                throw new SecretVaultException(
                    SecretVaultErrors.KeyMalformed,
                    $"The vault key material {path} is larger than {maxSize} bytes.");
            }

            var content = GC.AllocateUninitializedArray<byte>((int)stream.Length, pinned: true);
            stream.ReadExactly(content);
            return content;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            throw new SecretVaultException(
                SecretVaultErrors.KeyUnavailable,
                $"The vault key material {path} does not exist.",
                ex);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new SecretVaultException(
                SecretVaultErrors.KeyUnavailable,
                $"The vault key material {path} cannot be read.",
                ex);
        }
    }

    public static void WriteAtomically(IDataDirectoryHardening hardening, string path, ReadOnlySpan<byte> content)
    {
        var directory = Path.GetDirectoryName(path)
            ?? throw new ArgumentException("The key material path has no directory.", nameof(path));
        if (!Directory.Exists(directory))
        {
            hardening.Apply(directory);
        }

        var temp = path + TempMarker + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(8));
        try
        {
            using (var stream = hardening.CreatePrivateFile(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(content);
                stream.Flush(flushToDisk: true);
            }

            File.Move(temp, path, overwrite: true);
        }
        finally
        {
            TryDelete(temp);
        }
    }

    public static void Promote(string pendingPath, string currentPath)
    {
        if (!File.Exists(pendingPath))
        {
            throw new SecretVaultException(
                SecretVaultErrors.KeyUnavailable,
                $"There is no pending vault key at {pendingPath} to promote.");
        }

        File.Move(pendingPath, currentPath, overwrite: true);
    }

    public static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}
