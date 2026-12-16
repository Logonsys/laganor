using Laganor.Core.Auditing;
using Laganor.Core.Backup;
using Laganor.Core.Catalog;
using Laganor.Core.Configuration;
using Laganor.Core.Crypto;
using Laganor.Core.Engines;
using Laganor.Core.Platform;
using Laganor.Core.Preflight;
using Laganor.Core.Restore;
using Laganor.Core.Retention;
using Laganor.Core.Secrets;
using Laganor.Core.Secrets.External;
using Laganor.Core.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace Laganor.Core;

public static class ServiceCollectionExtensions
{
    public static IServiceCollection AddLaganorCore(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.AddOptions<LaganorOptions>();
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton(_ => AppPaths.FromEnvironment());
        services.TryAddSingleton<DataDirectoryLayout>();
        services.TryAddSingleton<IDatabaseEngineRegistry, DatabaseEngineRegistry>();
        services.TryAddSingleton<IStorageProviderRegistry, StorageProviderRegistry>();
        services.TryAddSingleton<IAuditRecorder, NullAuditRecorder>();
        AddSecretVault(services);
        services.TryAddSingleton<Keyring>();
        services.TryAddSingleton<IKeyring>(sp => sp.GetRequiredService<Keyring>());
        services.TryAddSingleton<IMasterKeySource>(sp => sp.GetRequiredService<Keyring>());
        services.TryAddSingleton<IBackupEncryptor, BackupEncryptor>();
        services.TryAddSingleton<IRunLock, FileRunLock>();
        services.TryAddSingleton<UploadThrottles>();
        services.TryAddSingleton<Staging.StagingShares>();
        services.TryAddSingleton<Notifications.INotificationProviderRegistry, Notifications.NotificationProviderRegistry>();
        services.TryAddSingleton<IRetentionService, RetentionService>();
        services.TryAddSingleton<IManualDeletion, ManualDeletion>();
        services.TryAddSingleton<RestoreService>();
        services.TryAddSingleton<IRestoreService>(sp => sp.GetRequiredService<RestoreService>());
        services.TryAddSingleton<IArtifactFetcher>(sp => sp.GetRequiredService<RestoreService>());
        services.TryAddSingleton<IChainRestoreRunner, ChainRestoreRunner>();
        services.TryAddSingleton<ICatalogMaintenance, CatalogMaintenance>();
        services.TryAddSingleton<IArtifactCopier, ArtifactCopier>();
        services.TryAddSingleton<IServerPreflight, ServerPreflight>();
        services.TryAddSingleton<IBackupOrchestrator, BackupOrchestrator>();

        return services;
    }

    public static IServiceCollection AddDatabaseEngine<TEngine>(this IServiceCollection services)
        where TEngine : class, IDatabaseEngine
    {
        ArgumentNullException.ThrowIfNull(services);

        services.TryAddEnumerable(ServiceDescriptor.Singleton<IDatabaseEngine, TEngine>());
        return services;
    }

    public static IServiceCollection AddStorageProvider<TProvider>(this IServiceCollection services)
        where TProvider : class, IStorageProvider
    {
        ArgumentNullException.ThrowIfNull(services);

        services.TryAddEnumerable(ServiceDescriptor.Singleton<IStorageProvider, TProvider>());
        return services;
    }

    public static IServiceCollection AddSecretSourceProvider<TProvider>(this IServiceCollection services)
        where TProvider : class, ISecretSourceProvider
    {
        ArgumentNullException.ThrowIfNull(services);

        services.TryAddEnumerable(ServiceDescriptor.Singleton<ISecretSourceProvider, TProvider>());
        return services;
    }

    private static void AddSecretVault(IServiceCollection services)
    {
        services.AddOptions<SecretVaultOptions>();
        services.TryAddSingleton<IEnvironmentVariables, ProcessEnvironmentVariables>();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IVaultKeyProtector, EnvironmentVaultKeyProtector>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IVaultKeyProtector, SystemdCredentialVaultKeyProtector>());
        services.TryAddSingleton<VaultKeyProtectorSelector>();
        services.TryAddSingleton(sp => new VaultSecretStore(
            sp.GetRequiredService<AppPaths>().VaultPath,
            sp.GetRequiredService<VaultKeyProtectorSelector>().Select(),
            sp.GetRequiredService<IDataDirectoryHardening>(),
            sp.GetRequiredService<TimeProvider>(),
            sp.GetRequiredService<IOptions<SecretVaultOptions>>().Value.LockTimeout));
        services.TryAddSingleton<ISecretSourceProviderRegistry, SecretSourceProviderRegistry>();
        services.TryAddSingleton<IExternalSecretDirectory, NoExternalSecrets>();
        services.TryAddSingleton(sp => new ExternalSecretResolver(
            sp.GetRequiredService<IExternalSecretDirectory>(),
            sp.GetRequiredService<ISecretSourceProviderRegistry>(),
            sp.GetRequiredService<VaultSecretStore>(),
            sp.GetRequiredService<TimeProvider>()));
        services.TryAddSingleton(sp => new ReferencingSecretStore(
            sp.GetRequiredService<VaultSecretStore>(),
            sp.GetRequiredService<IExternalSecretDirectory>(),
            sp.GetRequiredService<ExternalSecretResolver>));
        services.TryAddSingleton<ISecretStore>(sp => sp.GetRequiredService<ReferencingSecretStore>());
        services.TryAddSingleton<IExternalSecretReferences>(sp => sp.GetRequiredService<ReferencingSecretStore>());
        services.TryAddSingleton<ISecretVault>(sp => sp.GetRequiredService<VaultSecretStore>());
    }
}
