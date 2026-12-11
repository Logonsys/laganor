using Laganor.Core;
using Laganor.Core.Configuration;
using Laganor.Core.Secrets;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Laganor.Secrets.HashiCorp;

public static class ServiceCollectionExtensions
{
    public static IServiceCollection AddLaganorHashiCorpSecrets(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.TryAddSingleton<IBootstrapValues>(BootstrapValues.Empty);
        services.AddOptions<HashiCorpTransitOptions>().Configure<IBootstrapValues>((options, values) =>
        {
            var section = HashiCorpTransitOptions.SectionName + ":";
            options.Address = values.Read(section + "Address");
            options.Namespace = values.Read(section + "Namespace");
            options.Mount = values.Read(section + "Mount");
            options.KeyName = values.Read(section + "KeyName");
            options.TokenFile = values.Read(section + "TokenFile");
            options.AuthMount = values.Read(section + "AuthMount");
            options.RoleId = values.Read(section + "RoleId");
            options.SecretIdFile = values.Read(section + "SecretIdFile");
            options.CaFile = values.Read(section + "CaFile");
        });
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IVaultKeyProtector, HashiCorpTransitVaultKeyProtector>());
        services.AddSecretSourceProvider<HashiCorpKvProvider>();
        return services;
    }
}
