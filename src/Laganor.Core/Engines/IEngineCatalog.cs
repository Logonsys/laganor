using Laganor.Core.Configuration;

namespace Laganor.Core.Engines;

public interface IEngineCatalog
{
    Task<ConnectionTestResult> TestConnectionAsync(
        ServerProfile server,
        TransientCredential? credential = null,
        CancellationToken cancellationToken = default);

    Task<EngineEnvironment> GetEnvironmentAsync(
        ServerProfile server,
        TransientCredential? credential = null,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<DatabaseInfo>> ListDatabasesAsync(
        ServerProfile server,
        TransientCredential? credential = null,
        CancellationToken cancellationToken = default);
}
