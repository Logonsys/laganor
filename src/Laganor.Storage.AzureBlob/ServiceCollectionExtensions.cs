using Laganor.Core;
using Microsoft.Extensions.DependencyInjection;

namespace Laganor.Storage.AzureBlob;

public static class ServiceCollectionExtensions
{
    public static IServiceCollection AddLaganorAzureBlobStorage(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddStorageProvider<AzureBlobStorageProvider>();
        return services;
    }
}
