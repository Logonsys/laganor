using System.Collections.Concurrent;
using System.Security.Cryptography;
using Laganor.Core;

namespace Laganor.Server.Operations;

public sealed record PreparedDownload(string Id, string Path, string ArtifactId, string FileName, long Size, string? OwnerId, DateTimeOffset ExpiresUtc);

public sealed class PreparedDownloads
{
    public const string FilePrefix = "download-";
    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(30);

    private readonly ConcurrentDictionary<string, PreparedDownload> _entries = new(StringComparer.Ordinal);
    private readonly AppPaths _paths;
    private readonly TimeProvider _time;

    public PreparedDownloads(AppPaths paths, TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(paths);
        ArgumentNullException.ThrowIfNull(time);
        _paths = paths;
        _time = time;
    }

    public string NewPath()
    {
        Directory.CreateDirectory(_paths.TemporaryDirectory);
        return Path.Combine(_paths.TemporaryDirectory, FilePrefix + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16)));
    }

    public PreparedDownload Add(string path, string artifactId, string fileName, string? ownerId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        RemoveExpired();
        var entry = new PreparedDownload(
            Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32)),
            path,
            artifactId,
            fileName,
            new FileInfo(path).Length,
            ownerId,
            _time.GetUtcNow() + Lifetime);
        _entries[entry.Id] = entry;
        return entry;
    }

    public PreparedDownload? Take(string id, string? ownerId)
    {
        RemoveExpired();
        if (!_entries.TryGetValue(id, out var entry) || !string.Equals(entry.OwnerId, ownerId, StringComparison.Ordinal))
        {
            return null;
        }

        return _entries.TryRemove(id, out var taken) ? taken : null;
    }

    public static void Delete(string path)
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

    private void RemoveExpired()
    {
        var now = _time.GetUtcNow();
        foreach (var entry in _entries.Values.Where(e => e.ExpiresUtc <= now).ToList())
        {
            if (_entries.TryRemove(entry.Id, out var removed))
            {
                Delete(removed.Path);
            }
        }
    }
}
