using Laganor.Core.Configuration;

namespace Laganor.Core.Engines;

public static class DatabaseEngineExtensions
{
    public static IDatabaseEngine Resolve(this IDatabaseEngineRegistry registry, ServerProfile server)
    {
        ArgumentNullException.ThrowIfNull(registry);
        ArgumentNullException.ThrowIfNull(server);
        return registry.Resolve(server.Engine);
    }

    public static IEngineProvisioner RequireProvisioner(this IDatabaseEngine engine)
    {
        ArgumentNullException.ThrowIfNull(engine);
        if (!engine.Capabilities.SupportsProvisioning || engine.Provisioner is null)
        {
            throw new EngineOperationException(
                EngineErrorCodes.CapabilityNotSupported,
                $"Database engine '{engine.Id}' does not support provisioning a backup login.");
        }

        return engine.Provisioner;
    }

    public static async Task<IReadOnlyList<DatabaseInfo>> ListSelectedDatabasesAsync(
        this IEngineCatalog catalog,
        ServerProfile server,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(server);

        var all = await catalog.ListDatabasesAsync(server, credential: null, cancellationToken).ConfigureAwait(false);
        return DatabaseSelector.Apply(server.Databases, all);
    }

    public static async Task<IReadOnlyList<DatabaseInfo>> ListSelectedDatabasesAsync(
        this IEngineCatalog catalog,
        ServerProfile server,
        TransientCredential? credential,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(server);

        var all = await catalog.ListDatabasesAsync(server, credential, cancellationToken).ConfigureAwait(false);
        return DatabaseSelector.Apply(server.Databases, all);
    }
}
