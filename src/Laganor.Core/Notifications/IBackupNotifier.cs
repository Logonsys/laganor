using Laganor.Core.Backup;

namespace Laganor.Core.Notifications;

public interface IBackupNotifier
{
    Task NotifyAsync(BackupRunReport report, CancellationToken cancellationToken = default);
}
