using Laganor.Core.Configuration;
using Laganor.Core.Jobs;

namespace Laganor.Core.Backup;

public sealed class FileRunLock : IRunLock
{
    public const string LockFileExtension = ".lock";
    public const char JobSeparator = '.';

    private readonly string _directory;

    public FileRunLock(AppPaths paths)
    {
        ArgumentNullException.ThrowIfNull(paths);
        _directory = paths.LocksDirectory;
    }

    public IDisposable? TryAcquire(string serverId) => TryAcquire(serverId, null);

    public IDisposable? TryAcquire(string serverId, string? jobId)
    {
        if (!ServerProfile.IsValidId(serverId))
        {
            throw new ArgumentException($"'{serverId}' is not a valid server id.", nameof(serverId));
        }

        if (jobId is not null && !BackupJob.IsValidId(jobId))
        {
            throw new ArgumentException($"'{jobId}' is not a valid job id.", nameof(jobId));
        }

        try
        {
            Directory.CreateDirectory(_directory);
            return Open(Path.Combine(_directory, FileName(serverId, jobId)));
        }
        catch (IOException)
        {
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            return null;
        }
    }

    public bool IsRunning(string serverId)
    {
        if (!ServerProfile.IsValidId(serverId))
        {
            throw new ArgumentException($"'{serverId}' is not a valid server id.", nameof(serverId));
        }

        if (!Directory.Exists(_directory))
        {
            return false;
        }

        var prefix = serverId + JobSeparator;
        foreach (var file in Directory.EnumerateFiles(_directory, "*" + LockFileExtension))
        {
            var name = Path.GetFileName(file);
            if (string.Equals(name, serverId + LockFileExtension, StringComparison.Ordinal)
                || name.StartsWith(prefix, StringComparison.Ordinal))
            {
                if (Held(file))
                {
                    return true;
                }
            }
        }

        return false;
    }

    public bool IsJobRunning(string serverId, string jobId)
    {
        using var handle = TryAcquire(serverId, jobId);
        return handle is null;
    }

    public static string FileName(string serverId, string? jobId)
        => jobId is null ? serverId + LockFileExtension : serverId + JobSeparator + jobId + LockFileExtension;

    private static bool Held(string path)
    {
        try
        {
            using var stream = Open(path);
            return false;
        }
        catch (IOException)
        {
            return true;
        }
        catch (UnauthorizedAccessException)
        {
            return true;
        }
    }

    private static FileStream Open(string path)
        => new(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, bufferSize: 1);
}
