using System.Runtime.Versioning;
using Laganor.Core.Platform;

namespace Laganor.Platform.Storage;

[UnsupportedOSPlatform("windows")]
public sealed class UnixStorageFileSystem : IStorageFileSystem
{
    public const UnixFileMode DirectoryMode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
    public const UnixFileMode FileMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;

    public long? TryGetAvailableFreeSpace(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        try
        {
            return new DriveInfo(Path.GetFullPath(path)).AvailableFreeSpace;
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    public void RestrictNewDirectory(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        File.SetUnixFileMode(path, DirectoryMode);
    }

    public void RestrictNewFile(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        File.SetUnixFileMode(path, FileMode);
    }

    public IReadOnlyList<string> BroadWriters(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        try
        {
            var mode = File.GetUnixFileMode(path);
            var writers = new List<string>();
            if (mode.HasFlag(UnixFileMode.OtherWrite))
            {
                writers.Add("others");
            }

            if (mode.HasFlag(UnixFileMode.GroupWrite))
            {
                writers.Add("group");
            }

            return writers;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return [];
        }
    }
}
