using System.Reflection;
using Laganor.Core;
using Laganor.Core.Engines;
using Laganor.Core.Secrets;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Laganor.Engines.SqlServer.Tests;

public sealed class ServiceCollectionExtensionsTests
{
    private static readonly Type[] _services =
    [
        typeof(SqlConnectionFactory),
        typeof(ISqlServerCatalog),
        typeof(ISqlServerBackup),
        typeof(SqlServerProvisioner),
        typeof(SqlServerPreflight),
        typeof(IDatabaseEngine),
    ];

    [Fact]
    public void RegistersSqlServerServicesAsSingletons()
    {
        var services = new ServiceCollection().AddLaganorSqlServerEngine();

        foreach (var type in _services)
        {
            Assert.Equal(ServiceLifetime.Singleton, Assert.Single(services, d => d.ServiceType == type).Lifetime);
        }
    }

    [Fact]
    public void RegisteringTwiceAddsTheEngineOnce()
    {
        var services = new ServiceCollection().AddLaganorSqlServerEngine().AddLaganorSqlServerEngine();

        Assert.Equal(typeof(SqlServerEngine), Assert.Single(services, d => d.ServiceType == typeof(IDatabaseEngine)).ImplementationType);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void EveryConstructorDependencyIsRegisteredOrOptional(bool withOptionalPlatformServices)
    {
        var services = new ServiceCollection();
        services.AddSingleton<ILoggerFactory>(NullLoggerFactory.Instance);
        services.AddSingleton(typeof(ILogger<>), typeof(Logger<>));
        if (withOptionalPlatformServices)
        {
            services.AddSingleton<ISecretStore, InMemorySecretStore>();
            services.AddSingleton<Core.Platform.IHostIdentity>(new FixedHostIdentity());
        }

        services.AddLaganorCore().AddLaganorSqlServerEngine();

        foreach (var type in _services)
        {
            var implementation = Assert.Single(services, d => d.ServiceType == type).ImplementationType!;
            var constructor = Assert.Single(implementation.GetConstructors(BindingFlags.Public | BindingFlags.Instance));
            foreach (var parameter in constructor.GetParameters())
            {
                Assert.True(
                    parameter.HasDefaultValue || IsRegistered(services, parameter.ParameterType),
                    $"{implementation.Name} needs an unregistered {parameter.ParameterType.Name}.");
            }
        }
    }

    [Fact]
    public void ExistingRegistrationsAreKept()
    {
        var catalog = new FakeCatalog();
        var services = new ServiceCollection();
        services.AddSingleton<ISqlServerCatalog>(catalog);

        services.AddLaganorSqlServerEngine();

        Assert.Same(catalog, Assert.Single(services, d => d.ServiceType == typeof(ISqlServerCatalog)).ImplementationInstance);
    }

    private static bool IsRegistered(ServiceCollection services, Type type)
        => services.Any(d => d.ServiceType == type
                             || (type.IsGenericType && d.ServiceType == type.GetGenericTypeDefinition()));
}
