using Laganor.Core.Staging;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Laganor.Shares.Smb;

public static class ServiceCollectionExtensions
{
    public static IServiceCollection AddLaganorSmbShares(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IStagingShareConnector, SmbStagingShareConnector>());
        return services;
    }
}
