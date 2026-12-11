using Laganor.Core;
using Microsoft.Extensions.DependencyInjection;

namespace Laganor.Storage.FileSystem;

public static class ServiceCollectionExtensions
{
    public static IServiceCollection AddLaganorFileSystemStorage(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddStorageProvider<FileSystemStorageProvider>();
        return services;
    }
}
