using Laganor.Core.Backup;

namespace Laganor.Core.History;

public interface IRunHistory
{
    Task AppendAsync(BackupRunReport report, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<BackupRunReport>> GetRecentAsync(int max = 200, CancellationToken cancellationToken = default);
}
