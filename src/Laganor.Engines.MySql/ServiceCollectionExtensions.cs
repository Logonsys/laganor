using Laganor.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Laganor.Engines.MySql;

public static class ServiceCollectionExtensions
{
    public static IServiceCollection AddLaganorMySqlEngines(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.TryAddSingleton<MySqlConnectionFactory>();
        services.TryAddSingleton<IClientToolLocator, ClientToolLocator>();
        services.TryAddSingleton<ClientOptionFileFactory>();
        services.TryAddSingleton<MySqlEngineServices>();
        services.AddDatabaseEngine<MySqlEngine>();
        services.AddDatabaseEngine<MariaDbEngine>();

        return services;
    }
}
