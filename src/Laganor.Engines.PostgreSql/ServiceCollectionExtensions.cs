using Laganor.Core;
using Laganor.Core.Platform;
using Laganor.Engines.PostgreSql.Tools;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Laganor.Engines.PostgreSql;

public static class ServiceCollectionExtensions
{
    public static IServiceCollection AddLaganorPostgreSqlEngine(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<IEnvironmentVariables, ProcessEnvironmentVariables>();
        services.TryAddSingleton<PostgreSqlConnectionFactory>();
        services.TryAddSingleton<IToolProcessRunner, ToolProcessRunner>();
        services.TryAddSingleton<IClientToolLocator>(sp => new ClientToolLocator(
            sp.GetRequiredService<IToolProcessRunner>(),
            sp.GetRequiredService<IEnvironmentVariables>()));
        services.TryAddSingleton<IPostgreSqlCatalog, PostgreSqlCatalog>();
        services.TryAddSingleton<IPostgreSqlBackup, PostgreSqlBackupService>();
        services.TryAddSingleton<PostgreSqlProvisioner>();
        services.TryAddSingleton<PostgreSqlPreflight>();
        services.TryAddSingleton<Physical.PhysicalRecovery>();
        services.TryAddSingleton(sp => new PostgreSqlEngineRestore(
            sp.GetRequiredService<PostgreSqlConnectionFactory>(),
            sp.GetRequiredService<IPostgreSqlBackup>(),
            sp.GetRequiredService<Microsoft.Extensions.Logging.ILogger<PostgreSqlEngineRestore>>(),
            sp.GetRequiredService<Physical.PhysicalRecovery>()));
        services.AddDatabaseEngine<PostgreSqlEngine>();

        return services;
    }
}
