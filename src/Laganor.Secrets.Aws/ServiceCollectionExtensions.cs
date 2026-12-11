using Laganor.Core;
using Laganor.Core.Configuration;
using Laganor.Core.Secrets;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Laganor.Secrets.Aws;

public static class ServiceCollectionExtensions
{
    public static IServiceCollection AddLaganorAwsSecrets(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.TryAddSingleton<IBootstrapValues>(BootstrapValues.Empty);
        services.AddOptions<AwsKmsOptions>().Configure<IBootstrapValues>((options, values) =>
        {
            options.KeyId = values.Read(AwsKmsOptions.SectionName + ":KeyId");
            options.Region = values.Read(AwsKmsOptions.SectionName + ":Region");
            options.ServiceUrl = values.Read(AwsKmsOptions.SectionName + ":ServiceUrl");
        });
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IVaultKeyProtector, AwsKmsVaultKeyProtector>());
        services.AddSecretSourceProvider<AwsSecretsManagerProvider>();
        return services;
    }
}
