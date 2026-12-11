using System.Runtime.Versioning;
using System.Security.Cryptography;
using Laganor.Core.Platform;

namespace Laganor.Platform.Credentials;

public sealed class UserCredentialStore : IUserCredentialStore
{
    public const string DirectoryVariable = "LAGANOR_CLI_HOME";
    public const string FileSuffix = ".credential";

    private const int MaxSize = 64 * 1024;
    private const UnixFileMode OwnerOnlyDirectory = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
    private const UnixFileMode OwnerOnlyFile = UnixFileMode.UserRead | UnixFileMode.UserWrite;

    private static ReadOnlySpan<byte> Entropy => "Laganor CLI credential v1"u8;

    public UserCredentialStore(IEnvironmentVariables environment)
    {
        ArgumentNullException.ThrowIfNull(environment);
        Location = environment.GetVariable(DirectoryVariable) is { Length: > 0 } configured
            ? Path.GetFullPath(configured)
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData, Environment.SpecialFolderOption.DoNotVerify), "laganor");
    }

    public string Location { get; }

    public void Save(string name, ReadOnlySpan<byte> value)
    {
        var path = PathOf(name);
        EnsureDirectory();
        var content = OperatingSystem.IsWindows() ? ProtectWindows(value) : value.ToArray();
        var temp = path + ".tmp-" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(6));
        try
        {
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
            if (!OperatingSystem.IsWindows())
            {
                options.UnixCreateMode = OwnerOnlyFile;
            }

            using (var stream = new FileStream(temp, options))
            {
                stream.Write(content);
                stream.Flush(flushToDisk: true);
            }

            File.Move(temp, path, overwrite: true);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(content);
            if (File.Exists(temp))
            {
                File.Delete(temp);
            }
        }
    }

    public byte[]? Load(string name)
    {
        var path = PathOf(name);
        if (!File.Exists(path))
        {
            return null;
        }

        if (!OperatingSystem.IsWindows())
        {
            var mode = File.GetUnixFileMode(path);
            if ((mode & ~OwnerOnlyFile) != 0)
            {
                throw new UnauthorizedAccessException($"The credential file {path} may be read by other accounts; it must allow only its owner (0600).");
            }
        }

        var content = File.ReadAllBytes(path);
        if (content.Length > MaxSize)
        {
            CryptographicOperations.ZeroMemory(content);
            throw new InvalidDataException($"The credential file {path} is too large.");
        }

        if (!OperatingSystem.IsWindows())
        {
            return content;
        }

        try
        {
            return UnprotectWindows(content);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(content);
        }
    }

    public bool Delete(string name)
    {
        var path = PathOf(name);
        if (!File.Exists(path))
        {
            return false;
        }

        File.Delete(path);
        return true;
    }

    private string PathOf(string name)
    {
        if (!UserCredentialNames.IsValid(name))
        {
            throw new ArgumentException("The credential name is not valid.", nameof(name));
        }

        return Path.Combine(Location, name + FileSuffix);
    }

    private void EnsureDirectory()
    {
        if (Directory.Exists(Location))
        {
            return;
        }

        if (OperatingSystem.IsWindows())
        {
            Directory.CreateDirectory(Location);
        }
        else
        {
            Directory.CreateDirectory(Location, OwnerOnlyDirectory);
        }
    }

    [SupportedOSPlatform("windows")]
    private static byte[] ProtectWindows(ReadOnlySpan<byte> value)
    {
        var plain = value.ToArray();
        try
        {
            return ProtectedData.Protect(plain, Entropy.ToArray(), DataProtectionScope.CurrentUser);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plain);
        }
    }

    [SupportedOSPlatform("windows")]
    private static byte[] UnprotectWindows(byte[] content)
    {
        try
        {
            return ProtectedData.Unprotect(content, Entropy.ToArray(), DataProtectionScope.CurrentUser);
        }
        catch (CryptographicException ex)
        {
            throw new InvalidDataException("The credential file cannot be read by this Windows account.", ex);
        }
    }
}
