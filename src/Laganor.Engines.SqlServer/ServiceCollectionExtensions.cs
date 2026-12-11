using Laganor.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Laganor.Engines.SqlServer;

public static class ServiceCollectionExtensions
{
    public static IServiceCollection AddLaganorSqlServerEngine(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.TryAddSingleton<SqlConnectionFactory>();
        services.TryAddSingleton<ISqlServerCatalog, SqlServerCatalog>();
        services.TryAddSingleton<ISqlServerBackup, SqlServerBackupService>();
        services.TryAddSingleton<SqlServerProvisioner>();
        services.TryAddSingleton<SqlServerPreflight>();
        services.TryAddSingleton<SqlServerChain>();
        services.TryAddSingleton<SqlServerRestore>();
        services.AddDatabaseEngine<SqlServerEngine>();

        return services;
    }
}
