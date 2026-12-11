namespace Laganor.Core.Backup;

public interface IRunLock
{
    IDisposable? TryAcquire(string serverId) => TryAcquire(serverId, null);

    IDisposable? TryAcquire(string serverId, string? jobId);

    bool IsRunning(string serverId);

    bool IsRunning(string serverId, string? jobId) => jobId is null ? IsRunning(serverId) : IsJobRunning(serverId, jobId);

    bool IsJobRunning(string serverId, string jobId);
}
