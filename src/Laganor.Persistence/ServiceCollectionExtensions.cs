using Laganor.Core;
using Laganor.Core.Auditing;
using Laganor.Core.Catalog;
using Laganor.Core.Configuration;
using Laganor.Core.History;
using Laganor.Core.Secrets;
using Laganor.Core.Secrets.External;
using Laganor.Core.Storage;
using Laganor.Persistence.Audit;
using Laganor.Persistence.Catalog;
using Laganor.Persistence.Configuration;
using Laganor.Persistence.History;
using Laganor.Persistence.Identity;
using Laganor.Persistence.Initialization;
using Laganor.Persistence.Keys;
using Laganor.Persistence.Profiles;
using Laganor.Persistence.Secrets;
using Laganor.Persistence.Settings;
using Laganor.Persistence.Storage;
using Laganor.Persistence.Targets;
using Laganor.Persistence.Transfer;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace Laganor.Persistence;

public static class ServiceCollectionExtensions
{
    public static IServiceCollection AddLaganorPersistence(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.AddOptions<PersistenceOptions>();
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton(sp => new DatabaseLocation(
            sp.GetRequiredService<IOptions<PersistenceOptions>>().Value.DatabasePath is { Length: > 0 } configured
                ? configured
                : sp.GetRequiredService<AppPaths>().DatabasePath));
        services.AddDbContextFactory<LaganorDbContext>(
            (sp, builder) => SqliteConnectionSetup.Configure(
                builder,
                sp.GetRequiredService<DatabaseLocation>().DatabasePath,
                sp.GetRequiredService<IOptions<PersistenceOptions>>().Value.BusyTimeout),
            ServiceLifetime.Singleton);

        services.TryAddSingleton<IDatabaseInitializer, DatabaseInitializer>();
        services.TryAddSingleton<DatabaseOptionsMonitor>();
        services.RemoveAll<IOptionsMonitor<LaganorOptions>>();
        services.AddSingleton<IOptionsMonitor<LaganorOptions>>(sp => sp.GetRequiredService<DatabaseOptionsMonitor>());
        services.RemoveAll<IOptions<LaganorOptions>>();
        services.AddTransient<IOptions<LaganorOptions>>(
            sp => Options.Create(sp.GetRequiredService<DatabaseOptionsMonitor>().CurrentValue));

        services.TryAddSingleton<ISecretSourceProviderRegistry, SecretSourceProviderRegistry>();
        services.TryAddSingleton(sp => new SecretSourceRepository(
            sp.GetRequiredService<IDbContextFactory<LaganorDbContext>>(),
            sp.GetRequiredService<ISecretSourceProviderRegistry>(),
            sp.GetService<VaultSecretStore>() ?? sp.GetRequiredService<ISecretStore>(),
            sp.GetRequiredService<IAuditRecorder>,
            sp.GetRequiredService<TimeProvider>()));
        services.TryAddSingleton<ISecretSourceRepository>(sp => sp.GetRequiredService<SecretSourceRepository>());
        services.RemoveAll<IExternalSecretDirectory>();
        services.AddSingleton<IExternalSecretDirectory>(sp => sp.GetRequiredService<SecretSourceRepository>());
        services.TryAddSingleton<IServerProfileRepository, ServerProfileRepository>();
        services.TryAddSingleton<ISettingsRepository, SettingsRepository>();
        services.TryAddSingleton<DatabaseRunHistory>();
        services.RemoveAll<IRunHistoryStore>();
        services.AddSingleton<IRunHistoryStore>(sp => sp.GetRequiredService<DatabaseRunHistory>());
        services.RemoveAll<IRunHistory>();
        services.AddSingleton<IRunHistory>(sp => sp.GetRequiredService<DatabaseRunHistory>());
        services.TryAddSingleton<AuditLog>();
        services.TryAddSingleton<IAuditLog>(sp => sp.GetRequiredService<AuditLog>());
        services.TryAddSingleton<IConfigurationTransfer, ConfigurationTransfer>();
        services.TryAddSingleton<IUserStore, UserStore>();
        services.TryAddSingleton<ISessionStore, SessionStore>();
        services.TryAddSingleton<IApiTokenStore, ApiTokenStore>();
        services.TryAddSingleton<ISecondFactorStore, SecondFactorStore>();
        services.TryAddSingleton<ISetupStateStore, SetupStateStore>();
        services.TryAddSingleton<IStorageProviderRegistry, StorageProviderRegistry>();
        services.TryAddSingleton<Core.Notifications.INotificationProviderRegistry, Core.Notifications.NotificationProviderRegistry>();
        services.RemoveAll<IAuditRecorder>();
        services.AddSingleton<IAuditRecorder, AuditRecorder>();
        services.TryAddSingleton<StorageTargetRepository>();
        services.TryAddSingleton<IStorageTargetRepository>(sp => sp.GetRequiredService<StorageTargetRepository>());
        services.RemoveAll<IStorageTargetStore>();
        services.AddSingleton<IStorageTargetStore>(sp => sp.GetRequiredService<StorageTargetRepository>());
        services.RemoveAll<IBackupCatalog>();
        services.AddSingleton<IBackupCatalog, DatabaseBackupCatalog>();
        services.TryAddSingleton<ICatalogReader, CatalogReader>();
        services.TryAddSingleton<IArtifactHolds, ArtifactHolds>();
        services.TryAddSingleton<Statistics.IOverviewStatistics, Statistics.OverviewStatistics>();
        services.TryAddSingleton<IKeyEscrowStore, KeyEscrowStore>();
        services.TryAddSingleton<ICheckAcknowledgementStore, CheckAcknowledgementStore>();
        services.TryAddSingleton<ISourceCheckRunStore, SourceCheckRunStore>();
        services.TryAddSingleton<Jobs.BackupJobRepository>();
        services.TryAddSingleton<Jobs.IBackupJobRepository>(sp => sp.GetRequiredService<Jobs.BackupJobRepository>());
        services.TryAddSingleton<Jobs.IJobStateStore>(sp => sp.GetRequiredService<Jobs.BackupJobRepository>());
        services.TryAddSingleton<IStorageTargetAcknowledgementStore, StorageTargetAcknowledgementStore>();
        services.TryAddSingleton<Restores.IRestoreRunStore, Restores.RestoreRunStore>();
        services.TryAddSingleton<Restores.IDrillRunStore, Restores.DrillRunStore>();
        services.TryAddSingleton<Notifications.NotificationChannelRepository>();
        services.TryAddSingleton<Notifications.INotificationChannelRepository>(sp => sp.GetRequiredService<Notifications.NotificationChannelRepository>());
        services.TryAddSingleton<Core.Notifications.INotificationChannelStore>(sp => sp.GetRequiredService<Notifications.NotificationChannelRepository>());
        services.TryAddSingleton<Notifications.NotificationDeliveryStore>();
        services.TryAddSingleton<Notifications.INotificationDeliveryStore>(sp => sp.GetRequiredService<Notifications.NotificationDeliveryStore>());
        services.TryAddSingleton<Core.Notifications.INotificationDeliveryLog>(sp => sp.GetRequiredService<Notifications.NotificationDeliveryStore>());
        return services;
    }
}
