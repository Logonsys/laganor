using Laganor.Core.Platform;
using Laganor.Core.Secrets;
using Laganor.Platform.Credentials;
using Laganor.Platform.Machine;
using Laganor.Platform.Secrets;
using Laganor.Platform.Staging;
using Laganor.Platform.Storage;
using Laganor.Platform.Unix;
using Laganor.Platform.Windows;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Laganor.Platform;

public static class ServiceCollectionExtensions
{
    public static IServiceCollection AddLaganorPlatform(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.AddOptions<SecretVaultOptions>();
        if (OperatingSystem.IsWindows())
        {
            services.TryAddSingleton<IDataDirectoryHardening, WindowsDataDirectoryHardening>();
            services.TryAddSingleton<IStagingDirectoryPermissions, WindowsStagingDirectoryPermissions>();
            services.TryAddSingleton<IStorageFileSystem, WindowsStorageFileSystem>();
            services.TryAddSingleton<IMachineFacts, WindowsMachineFacts>();
            services.TryAddSingleton<IAccountLookup, WindowsAccountLookup>();
            services.TryAddSingleton<ISystemEventLog, WindowsEventLog>();
            services.TryAddEnumerable(ServiceDescriptor.Singleton<IVaultKeyProtector, DpapiVaultKeyProtector>());
        }
        else
        {
            services.TryAddSingleton<IDataDirectoryHardening, UnixDataDirectoryHardening>();
            services.TryAddSingleton<IStagingDirectoryPermissions, UnixStagingDirectoryPermissions>();
            services.TryAddSingleton<IStorageFileSystem, UnixStorageFileSystem>();
            services.TryAddSingleton<IMachineFacts, UnixMachineFacts>();
            services.TryAddSingleton<IAccountLookup, UnknownAccountLookup>();
            services.TryAddSingleton<ISystemEventLog, NoSystemEventLog>();
        }

        services.TryAddSingleton<IHostIdentity, LocalHostIdentity>();
        services.TryAddSingleton<IEnvironmentVariables, ProcessEnvironmentVariables>();
        services.TryAddSingleton<IUserCredentialStore, UserCredentialStore>();
        services.TryAddSingleton<ICommandRunner, ProcessCommandRunner>();
        services.TryAddSingleton<IStagingFixExecutor>(sp => new StagingFixExecutor(sp.GetRequiredService<ICommandRunner>(), sp.GetRequiredService<IMachineFacts>()));
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IVaultKeyProtector, KeyFileVaultKeyProtector>());
        return services;
    }
}
