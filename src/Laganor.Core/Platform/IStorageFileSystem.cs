namespace Laganor.Core.Platform;

public interface IStorageFileSystem
{
    long? TryGetAvailableFreeSpace(string path);

    void RestrictNewDirectory(string path);

    void RestrictNewFile(string path);

    IReadOnlyList<string> BroadWriters(string path) => [];
}
