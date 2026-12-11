using System.Globalization;
using Laganor.Core;
using Laganor.Core.Configuration;
using Laganor.Core.Secrets;
using Laganor.Persistence;
using Laganor.Server.Logging;
using Laganor.Server.Network;
using Microsoft.Extensions.Configuration;

namespace Laganor.Server.Hosting;

public sealed class BootstrapSettings
{
    private BootstrapSettings(IConfiguration configuration, AppPaths paths, NetworkSettings network, LoggingSettings logging, NetworkSources networkSources, NetworkFile networkFile)
    {
        Configuration = configuration;
        Paths = paths;
        Network = network;
        Logging = logging;
        NetworkSources = networkSources;
        NetworkFile = networkFile;
    }

    public NetworkSources NetworkSources { get; }

    public NetworkFile NetworkFile { get; }

    public IConfiguration Configuration { get; }

    public AppPaths Paths { get; }

    public NetworkSettings Network { get; }

    public LoggingSettings Logging { get; }

    public static BootstrapSettings Load(IConfiguration hostConfiguration)
    {
        ArgumentNullException.ThrowIfNull(hostConfiguration);
        try
        {
            var paths = AppPaths.FromHome(hostConfiguration[BootstrapConfiguration.HomeKey]);
            var file = BootstrapConfiguration.ReadFile(paths.BootstrapConfigurationPath);
            var networkFile = NetworkConfigurationFile.Read(paths);
            var sources = new NetworkSources(hostConfiguration.AsEnumerable(), file);
            var merged = new ConfigurationBuilder()
                .AddInMemoryCollection(sources.Compose(networkFile.Values))
                .Build();
            return new BootstrapSettings(merged, paths, NetworkSettings.Load(merged), LoggingSettings.Load(merged), sources, networkFile);
        }
        catch (BootstrapConfigurationException ex)
        {
            throw new StartupException(StartupStage.Bootstrap, ex.Code, ex.Message, ex);
        }
    }

    public void ApplyTo(SecretVaultOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (Configuration["Secrets:Protector"] is { Length: > 0 } protector)
        {
            options.Protector = protector.Trim();
        }

        if (Configuration["Secrets:KeyFile"] is { Length: > 0 } keyFile)
        {
            options.KeyFile = keyFile.Trim();
        }

        if (Duration("Secrets:LockTimeout") is { } lockTimeout)
        {
            options.LockTimeout = lockTimeout;
        }

        if (Configuration["Secrets:KeyCacheMinutes"] is { Length: > 0 } cache)
        {
            options.KeyCacheMinutes = Minutes("Secrets:KeyCacheMinutes", cache, SecretVaultOptions.MaxKeyCacheMinutes);
        }

        options.PrivateDirectoryAccounts =
        [
            .. Configuration.GetSection("Secrets:PrivateDirectoryAccounts").GetChildren()
                .OrderBy(c => int.TryParse(c.Key, NumberStyles.None, CultureInfo.InvariantCulture, out var i) ? i : int.MaxValue)
                .Select(c => c.Value)
                .Where(v => !string.IsNullOrWhiteSpace(v))
                .Select(v => v!.Trim()),
        ];
    }

    public void ApplyTo(PersistenceOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (Configuration["Persistence:DatabasePath"] is { Length: > 0 } path)
        {
            options.DatabasePath = Path.GetFullPath(path.Trim());
        }

        if (Duration("Persistence:BusyTimeout") is { } busy)
        {
            options.BusyTimeout = busy;
        }
    }

    private static int Minutes(string key, string value, int max)
    {
        try
        {
            return BootstrapConfiguration.ParseMinutes(key, value, max);
        }
        catch (BootstrapConfigurationException ex)
        {
            throw new StartupException(StartupStage.Bootstrap, ex.Code, ex.Message, ex);
        }
    }

    private TimeSpan? Duration(string key)
    {
        try
        {
            return BootstrapConfiguration.ParseDuration(key, Configuration[key]);
        }
        catch (BootstrapConfigurationException ex)
        {
            throw new StartupException(StartupStage.Bootstrap, ex.Code, ex.Message, ex);
        }
    }
}
