using Laganor.Core.Auditing;
using Laganor.Core.Backup;
using Laganor.Core.Catalog;
using Laganor.Core.Crypto;
using Laganor.Core.Engines;
using Laganor.Core.Preflight;
using Laganor.Core.Restore;
using Laganor.Core.Platform;
using Laganor.Core.Retention;
using Laganor.Core.Secrets;
using Laganor.Core.Storage;
using Laganor.Core.Tests.Fakes;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Laganor.Core.Tests;

public sealed class ServiceCollectionExtensionsTests
{
    [Fact]
    public void RegistersCoreServicesAsSingletons()
    {
        var services = new ServiceCollection().AddLaganorCore();

        foreach (var type in new[]
                 {
                     typeof(TimeProvider), typeof(AppPaths), typeof(IRunLock), typeof(IDatabaseEngineRegistry),
                     typeof(IRetentionService), typeof(IRestoreService), typeof(IServerPreflight), typeof(IBackupOrchestrator),
                     typeof(Keyring), typeof(IKeyring), typeof(IMasterKeySource), typeof(IBackupEncryptor),
                     typeof(IEnvironmentVariables), typeof(VaultKeyProtectorSelector), typeof(VaultSecretStore),
                     typeof(ISecretStore), typeof(ISecretVault), typeof(IStorageProviderRegistry), typeof(IAuditRecorder),
                     typeof(ICatalogMaintenance),
                 })
        {
            var descriptor = Assert.Single(services, d => d.ServiceType == type);
            Assert.Equal(ServiceLifetime.Singleton, descriptor.Lifetime);
        }
    }

    [Fact]
    public void CoreRegistersThePortableVaultKeyProtectors()
    {
        var services = new ServiceCollection().AddLaganorCore().AddLaganorCore();

        var protectors = services.Where(d => d.ServiceType == typeof(IVaultKeyProtector)).ToList();

        Assert.Equal(
            [typeof(EnvironmentVaultKeyProtector), typeof(SystemdCredentialVaultKeyProtector)],
            protectors.Select(d => d.ImplementationType));
        Assert.All(protectors, d => Assert.Equal(ServiceLifetime.Singleton, d.Lifetime));
    }

    [Fact]
    public void KeyringAndEncryptorResolveToOneSharedKeyring()
    {
        var services = new ServiceCollection().AddLaganorCore();
        var keyring = new Keyring(new InMemorySecretStore(), TimeProvider.System);
        var provider = new KeyringOnlyProvider(keyring);

        Assert.Equal(typeof(Keyring), services.Single(d => d.ServiceType == typeof(Keyring)).ImplementationType);
        Assert.Same(keyring, services.Single(d => d.ServiceType == typeof(IKeyring)).ImplementationFactory!(provider));
        Assert.Same(keyring, services.Single(d => d.ServiceType == typeof(IMasterKeySource)).ImplementationFactory!(provider));
        Assert.Equal(typeof(BackupEncryptor), services.Single(d => d.ServiceType == typeof(IBackupEncryptor)).ImplementationType);
    }

    private sealed class KeyringOnlyProvider(Keyring keyring) : IServiceProvider
    {
        public object? GetService(Type serviceType) => serviceType == typeof(Keyring) ? keyring : null;
    }

    [Fact]
    public void ExistingRegistrationsAreKept()
    {
        var paths = new AppPaths("custom");
        var services = new ServiceCollection();
        services.AddSingleton(paths);

        services.AddLaganorCore();

        Assert.Same(paths, Assert.Single(services, d => d.ServiceType == typeof(AppPaths)).ImplementationInstance);
    }

    [Fact]
    public void RegisteredEnginesAreResolvableThroughTheRegistry()
    {
        var services = new ServiceCollection().AddLaganorCore();
        services.AddDatabaseEngine<ServerWritesEngine>().AddDatabaseEngine<LogicalDumpEngine>().AddDatabaseEngine<LogicalDumpEngine>();

        var engines = services.Where(d => d.ServiceType == typeof(IDatabaseEngine)).ToList();
        Assert.Equal(2, engines.Count);
        Assert.All(engines, d => Assert.Equal(ServiceLifetime.Singleton, d.Lifetime));
        var registry = new DatabaseEngineRegistry(engines.Select(d => (IDatabaseEngine)Activator.CreateInstance(d.ImplementationType!)!));

        Assert.Equal([FakeEngine.LogicalDumpId, FakeEngine.ServerWritesId], registry.Engines.Select(e => e.Id));
        Assert.Equal(FakeEngine.ServerWritesId, registry.Resolve(FakeEngine.ServerWritesId).Id);
    }

    private sealed class ServerWritesEngine() : ForwardingEngine(FakeEngine.ServerWrites());

    private sealed class LogicalDumpEngine() : ForwardingEngine(FakeEngine.LogicalDump());

    private abstract class ForwardingEngine(FakeEngine inner) : IDatabaseEngine
    {
        public string Id => inner.Id;

        public EngineCapabilities Capabilities => inner.Capabilities;

        public IEngineCatalog Catalog => inner.Catalog;

        public IEngineBackup Backup => inner.Backup;

        public IEnginePreflight Preflight => inner.Preflight;

        public IEngineProvisioner? Provisioner => inner.Provisioner;
    }
}

public sealed class StorageProviderRegistrationTests
{
    [Fact]
    public void StorageProvidersAreRegisteredOnceAsSingletons()
    {
        var services = new ServiceCollection()
            .AddStorageProvider<Laganor.Storage.Contract.InMemoryStorageProvider>()
            .AddStorageProvider<Laganor.Storage.Contract.InMemoryStorageProvider>();

        var descriptor = Assert.Single(services, d => d.ServiceType == typeof(IStorageProvider));
        Assert.Equal(ServiceLifetime.Singleton, descriptor.Lifetime);
    }
}
