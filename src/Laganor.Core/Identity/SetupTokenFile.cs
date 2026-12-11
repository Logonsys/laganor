using System.Security.Cryptography;
using System.Text;
using Laganor.Core.Platform;

namespace Laganor.Core.Identity;

public sealed class SetupTokenFile
{
    private const int MaxFileSize = 1024;
    private const string TempMarker = ".tmp-";

    private readonly IDataDirectoryHardening _hardening;
    private readonly Lock _gate = new();

    public SetupTokenFile(AppPaths paths, IDataDirectoryHardening hardening)
    {
        ArgumentNullException.ThrowIfNull(paths);
        ArgumentNullException.ThrowIfNull(hardening);

        FilePath = Path.GetFullPath(paths.SetupTokenPath);
        _hardening = hardening;
    }

    public string FilePath { get; }

    public bool Exists => File.Exists(FilePath);

    public string? Read()
    {
        lock (_gate)
        {
            return ReadUnlocked();
        }
    }

    public string ReadOrCreate()
    {
        lock (_gate)
        {
            return ReadUnlocked() ?? WriteUnlocked();
        }
    }

    public string Regenerate()
    {
        lock (_gate)
        {
            return WriteUnlocked();
        }
    }

    public bool Verify(string? candidate)
    {
        var current = Read();
        if (current is null || candidate is null)
        {
            SecureTokens.FixedTimeEquals(candidate ?? "", "-");
            return false;
        }

        return SecureTokens.FixedTimeEquals(candidate, current);
    }

    public void Delete()
    {
        lock (_gate)
        {
            if (File.Exists(FilePath))
            {
                File.Delete(FilePath);
            }
        }
    }

    private string? ReadUnlocked()
    {
        var info = new FileInfo(FilePath);
        if (!info.Exists)
        {
            return null;
        }

        if (info.Length > MaxFileSize)
        {
            return null;
        }

        var token = File.ReadAllText(FilePath, Encoding.UTF8).Trim();
        return SecureTokens.HasPlausibleShape(token, SecureTokens.SetupTokenPrefix) ? token : null;
    }

    private string WriteUnlocked()
    {
        var directory = Path.GetDirectoryName(FilePath)
            ?? throw new InvalidOperationException("The setup token path has no directory.");
        if (!Directory.Exists(directory))
        {
            _hardening.Apply(directory);
        }

        var token = SecureTokens.NewToken(SecureTokens.SetupTokenPrefix);
        var temp = FilePath + TempMarker + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(8));
        try
        {
            using (var stream = _hardening.CreatePrivateFile(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(Encoding.UTF8.GetBytes(token + "\n"));
                stream.Flush(flushToDisk: true);
            }

            File.Move(temp, FilePath, overwrite: true);
        }
        finally
        {
            if (File.Exists(temp))
            {
                File.Delete(temp);
            }
        }

        return token;
    }
}
