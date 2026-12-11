using Laganor.Core;
using Laganor.Core.Configuration;
using Laganor.Core.Secrets;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Laganor.Secrets.Google;

public static class ServiceCollectionExtensions
{
    public static IServiceCollection AddLaganorGoogleSecrets(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.TryAddSingleton<IBootstrapValues>(BootstrapValues.Empty);
        services.AddOptions<GcpKmsOptions>().Configure<IBootstrapValues>((options, values) =>
            options.KeyName = values.Read(GcpKmsOptions.SectionName + ":KeyName"));
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IVaultKeyProtector, GcpKmsVaultKeyProtector>());
        services.AddSecretSourceProvider<GoogleSecretManagerProvider>();
        return services;
    }
}
