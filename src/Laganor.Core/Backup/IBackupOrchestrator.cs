using Laganor.Core.Configuration;
using Laganor.Core.Jobs;

namespace Laganor.Core.Backup;

public sealed record BackupRunRequest
{
    public required ServerProfile Server { get; init; }

    public BackupJob? Job { get; init; }

    public IReadOnlyCollection<string>? OnlyDatabases { get; init; }

    public RunTrigger Trigger { get; init; } = RunTrigger.Manual;

    public string? StartedBy { get; init; }
}

public interface IBackupOrchestrator
{
    Task<BackupRunReport> RunAsync(
        ServerProfile server,
        IReadOnlyCollection<string>? onlyDatabases = null,
        IProgress<BackupProgress>? progress = null,
        RunTrigger trigger = RunTrigger.Manual,
        string? startedBy = null,
        CancellationToken cancellationToken = default)
        => RunAsync(
            new BackupRunRequest { Server = server, OnlyDatabases = onlyDatabases, Trigger = trigger, StartedBy = startedBy },
            progress,
            cancellationToken);

    Task<BackupRunReport> RunAsync(
        BackupRunRequest request,
        IProgress<BackupProgress>? progress = null,
        CancellationToken cancellationToken = default);
}
