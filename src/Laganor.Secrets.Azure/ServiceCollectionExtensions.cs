using Laganor.Core;
using Laganor.Core.Configuration;
using Laganor.Core.Secrets;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Laganor.Secrets.Azure;

public static class ServiceCollectionExtensions
{
    public static IServiceCollection AddLaganorAzureSecrets(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.TryAddSingleton<IBootstrapValues>(BootstrapValues.Empty);
        services.AddOptions<AzureKeyVaultOptions>().Configure<IBootstrapValues>((options, values) =>
        {
            options.KeyId = values.Read(AzureKeyVaultOptions.SectionName + ":KeyId");
            options.Algorithm = values.Read(AzureKeyVaultOptions.SectionName + ":Algorithm");
        });
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IVaultKeyProtector, AzureKeyVaultVaultKeyProtector>());
        services.AddSecretSourceProvider<AzureKeyVaultSecretsProvider>();
        return services;
    }
}
