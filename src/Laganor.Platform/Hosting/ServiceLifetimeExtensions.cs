using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Hosting.Systemd;
using Microsoft.Extensions.Hosting.WindowsServices;

namespace Laganor.Platform.Hosting;

public enum HostRunMode
{
    Console,
    WindowsService,
    Systemd,
}

public static class ServiceLifetimeExtensions
{
    public const string WindowsServiceName = "laganord";

    public static HostRunMode DetectRunMode()
    {
        if (WindowsServiceHelpers.IsWindowsService())
        {
            return HostRunMode.WindowsService;
        }

        return SystemdHelpers.IsSystemdService() ? HostRunMode.Systemd : HostRunMode.Console;
    }

    public static IServiceCollection AddLaganorServiceLifetime(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.AddWindowsService(options => options.ServiceName = WindowsServiceName);
        services.AddSystemd();
        return services;
    }
}
