using Laganor.Core.Notifications;
using Laganor.Core.Secrets;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;

namespace Laganor.Notifications;

public static class ServiceCollectionExtensions
{
    public static IServiceCollection AddLaganorNotifications(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.TryAddSingleton<HttpDelivery>();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<INotificationProvider, EmailProvider>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<INotificationProvider, WebhookProvider>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<INotificationProvider, TeamsProvider>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<INotificationProvider, SlackProvider>());
        services.TryAddSingleton<INotificationSecretSource>(sp => new VaultNotificationSecrets(sp.GetRequiredService<ISecretStore>()));
        services.TryAddSingleton(sp => new NotificationRenderer(sp.GetService<IFailureTextSource>()));
        services.TryAddSingleton(sp => new NotificationDispatcher(
            sp.GetRequiredService<INotificationChannelStore>(),
            sp.GetRequiredService<INotificationProviderRegistry>(),
            sp.GetRequiredService<INotificationSecretSource>(),
            sp.GetRequiredService<NotificationRenderer>(),
            sp.GetRequiredService<INotificationDeliveryLog>(),
            sp.GetRequiredService<TimeProvider>(),
            sp.GetRequiredService<ILogger<NotificationDispatcher>>()));
        services.TryAddSingleton<INotifier>(sp => sp.GetRequiredService<NotificationDispatcher>());
        services.TryAddSingleton<IBackupNotifier, BackupRunNotifier>();
        return services;
    }
}
