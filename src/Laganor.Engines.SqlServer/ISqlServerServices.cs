using Laganor.Core.Configuration;
using Laganor.Core.Engines;
using Laganor.Core.Staging;

namespace Laganor.Engines.SqlServer;

public interface ISqlServerCatalog : IEngineCatalog
{
    Task<SqlServerEnvironment> GetSqlServerEnvironmentAsync(
        ServerProfile server,
        TransientCredential? credential = null,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<DatabaseBackupAccess>> GetBackupAccessAsync(
        ServerProfile server,
        IReadOnlyCollection<string> databases,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyDictionary<string, AvailabilityReplica>> GetAvailabilityAsync(ServerProfile server, CancellationToken cancellationToken = default)
        => Task.FromResult<IReadOnlyDictionary<string, AvailabilityReplica>>(new Dictionary<string, AvailabilityReplica>());
}

public interface ISqlServerBackup : IEngineBackup
{
    Task<bool> CertificateExistsAsync(ServerProfile server, string certificate, CancellationToken cancellationToken)
        => Task.FromResult(false);

    Task<bool> ProbeBackupAsync(
        ServerProfile server,
        StagingPathMap staging,
        string database,
        string agentPath,
        bool compression,
        CancellationToken cancellationToken = default);
}
