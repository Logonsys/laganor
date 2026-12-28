using System.Collections.Concurrent;
using Laganor.Core.Configuration;
using Laganor.Core.Restore;

namespace Laganor.Core.Tests.Fakes;

internal sealed class FakeRestore : IEngineRestore
{
    public static RestoreCapabilities Capabilities { get; } = new()
    {
        Replace = true,
        ConsistencyCheck = true,
        ConsistencyCheckName = "FAKE CHECK",
        ReportsTargetDiskSpace = true,
        Unsupported =
        [
            new UnsupportedRestoreOption(RestoreOption.PointInTime, "fake-globals.point-in-time-not-supported"),
            new UnsupportedRestoreOption(RestoreOption.LeaveRestoring, "fake-globals.no-restoring-state"),
        ],
    };

    public HashSet<string> Existing { get; } = new(StringComparer.OrdinalIgnoreCase);

    public ConcurrentQueue<EngineRestoreRequest> Restores { get; } = new();

    public ConcurrentQueue<string> Dropped { get; } = new();

    public RestoreTargetFacts? Facts { get; set; }

    public bool CanRestore { get; set; } = true;

    public long? DiskFreeBytes { get; set; } = 1L << 40;

    public Exception? Failure { get; set; }

    public Func<CancellationToken, Task>? Gate { get; set; }

    public bool CheckPasses { get; set; } = true;

    public string? CheckNotRunCode { get; set; }

    public Exception? CheckFailure { get; set; }

    public Exception? DropFailure { get; set; }

    public bool? CanCheckCopy { get; set; }

    public bool? CanRemoveCopy { get; set; }

    public string? ValidateName(string name)
        => string.IsNullOrWhiteSpace(name) ? RestoreCodes.NameRequired : name.Contains('/', StringComparison.Ordinal) ? RestoreCodes.NameInvalid : null;

    public Task<RestoreTargetFacts> InspectAsync(RestoreTargetQuery query, CancellationToken cancellationToken = default)
        => Task.FromResult(Facts ?? new RestoreTargetFacts
        {
            Reachable = true,
            LoginName = "backup",
            DatabaseExists = Existing.Contains(query.Database),
            CanRestore = CanRestore,
            PermissionCode = CanRestore ? null : RestoreCodes.PermissionMissing,
            CanCheckCopy = CanCheckCopy,
            CanRemoveCopy = CanRemoveCopy,
            DiskFreeBytes = DiskFreeBytes,
            DiskPath = "/data/",
        });

    public async Task RestoreAsync(EngineRestoreRequest request, IProgress<EngineRestoreProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        Restores.Enqueue(request);
        if (request.Mode == RestoreMode.NewDatabase)
        {
            Existing.Add(request.Database);
        }

        progress?.Report(new EngineRestoreProgress(1, 50));
        if (Gate is not null)
        {
            await Gate(cancellationToken);
        }

        cancellationToken.ThrowIfCancellationRequested();
        if (Failure is not null)
        {
            throw Failure;
        }

        progress?.Report(new EngineRestoreProgress(request.Steps.Count, 100));
    }

    public Task<ConsistencyCheckResult> CheckAsync(ServerProfile server, string database, CancellationToken cancellationToken = default)
        => CheckFailure is not null ? Task.FromException<ConsistencyCheckResult>(CheckFailure)
            : Task.FromResult(CheckNotRunCode is { } code
                ? ConsistencyCheckResult.NotRun(code, "refused")
                : new ConsistencyCheckResult(CheckPasses, CheckPasses ? 0 : 2, CheckPasses ? null : "two errors"));

    public Task DropAsync(ServerProfile server, string database, CancellationToken cancellationToken = default)
    {
        if (DropFailure is not null)
        {
            return Task.FromException(DropFailure);
        }

        Existing.Remove(database);
        Dropped.Enqueue(database);
        return Task.CompletedTask;
    }

    public Task<bool> ExistsAsync(ServerProfile server, string database, CancellationToken cancellationToken = default)
        => Task.FromResult(Existing.Contains(database));
}
