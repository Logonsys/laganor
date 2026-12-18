using Laganor.Core.Configuration;
using Laganor.Core.Jobs;

namespace Laganor.Core.Preflight;

public static class StagingSpace
{
    public static int ConcurrentBackups(ServerProfile server)
    {
        ArgumentNullException.ThrowIfNull(server);
        return server.Jobs
            .Where(j => j.Enabled)
            .Select(j => Math.Clamp(j.Parallelism, 1, BackupJob.MaxParallelism))
            .DefaultIfEmpty(1)
            .Max();
    }

    public static long Required(IEnumerable<long> stagedBytes, int concurrentBackups)
    {
        ArgumentNullException.ThrowIfNull(stagedBytes);
        return stagedBytes.OrderByDescending(b => b).Take(Math.Max(1, concurrentBackups)).Sum();
    }

    public static (CheckStatus Status, string Finding) Verdict(long freeBytes, long requiredBytes)
        => freeBytes < requiredBytes
            ? (CheckStatus.Error, PreflightFindings.DiskSpaceInsufficient)
            : (CheckStatus.Ok, PreflightFindings.DiskSpaceOk);
}
