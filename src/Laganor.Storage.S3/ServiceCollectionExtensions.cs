using Laganor.Core;
using Microsoft.Extensions.DependencyInjection;

namespace Laganor.Storage.S3;

public static class ServiceCollectionExtensions
{
    public static IServiceCollection AddLaganorS3Storage(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddStorageProvider<S3StorageProvider>();
        return services;
    }
}
