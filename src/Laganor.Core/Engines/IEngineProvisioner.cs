using Laganor.Core.Configuration;

namespace Laganor.Core.Engines;

public interface IEngineProvisioner
{
    Task<ProvisionResult> EnsureBackupLoginAsync(
        ServerProfile adminConnection,
        TransientCredential adminCredential,
        BackupLoginRequest request,
        IReadOnlyCollection<string> databases,
        CancellationToken cancellationToken = default);
}
