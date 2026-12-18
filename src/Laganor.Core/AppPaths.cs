namespace Laganor.Core;

public enum HostOperatingSystem
{
    Windows,
    Linux,
    MacOS,
}

public sealed class AppPaths
{
    public const string HomeEnvironmentVariable = "LAGANOR_HOME";
    public const string WindowsDataDirectoryName = "Laganor";
    public const string MacOSDataDirectoryName = "Laganor";
    public const string LinuxDataDirectory = "/var/lib/laganor";
    public const string PrivateDirectoryName = "private";
    public const string StagingDirectoryName = "staging";
    public const string LogsDirectoryName = "logs";
    public const string LocksDirectoryName = "locks";
    public const string TemporaryDirectoryName = "tmp";
    public const string VaultFileName = "secrets.vault";
    public const string VaultKeyFileName = "vault.key";
    public const string DatabaseFileName = "laganor.db";
    public const string BootstrapFileName = "laganor.json";
    public const string SetupTokenFileName = "setup-token";
    public const string NetworkConfigurationFileName = "network.json";
    public const string ConsoleAddressFileName = "console.url";

    public AppPaths(string rootDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rootDirectory);
        RootDirectory = rootDirectory;
    }

    public string RootDirectory { get; }

    public string PrivateDirectory => Path.Combine(RootDirectory, PrivateDirectoryName);

    public string StagingDirectory => Path.Combine(RootDirectory, StagingDirectoryName);

    public string VaultPath => Path.Combine(PrivateDirectory, VaultFileName);

    public string DefaultVaultKeyFile => Path.Combine(PrivateDirectory, VaultKeyFileName);

    public string DatabasePath => Path.Combine(PrivateDirectory, DatabaseFileName);

    public string LogsDirectory => Path.Combine(PrivateDirectory, LogsDirectoryName);

    public string LocksDirectory => Path.Combine(PrivateDirectory, LocksDirectoryName);

    public string TemporaryDirectory => Path.Combine(PrivateDirectory, TemporaryDirectoryName);

    public string BootstrapConfigurationPath => Path.Combine(RootDirectory, BootstrapFileName);

    public string SetupTokenPath => Path.Combine(PrivateDirectory, SetupTokenFileName);

    public string NetworkConfigurationPath => Path.Combine(PrivateDirectory, NetworkConfigurationFileName);

    public string ConsoleAddressPath => Path.Combine(RootDirectory, ConsoleAddressFileName);

    public static AppPaths FromEnvironment() => FromHome(Environment.GetEnvironmentVariable(HomeEnvironmentVariable));

    public static AppPaths FromHome(string? home) => new(ResolveRootDirectory(
        home,
        CurrentOperatingSystem(),
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData, Environment.SpecialFolderOption.DoNotVerify),
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.DoNotVerify)));

    public static HostOperatingSystem CurrentOperatingSystem()
    {
        if (OperatingSystem.IsWindows())
        {
            return HostOperatingSystem.Windows;
        }

        return OperatingSystem.IsMacOS() ? HostOperatingSystem.MacOS : HostOperatingSystem.Linux;
    }

    public static string ResolveRootDirectory(
        string? homeOverride,
        HostOperatingSystem operatingSystem,
        string? commonApplicationData,
        string? userApplicationData)
    {
        if (!string.IsNullOrWhiteSpace(homeOverride))
        {
            var home = homeOverride.Trim();
            return operatingSystem == HostOperatingSystem.Windows ? home.Replace('/', '\\') : home;
        }

        switch (operatingSystem)
        {
            case HostOperatingSystem.Windows:
                ArgumentException.ThrowIfNullOrWhiteSpace(commonApplicationData);
                return Path.Combine(commonApplicationData, WindowsDataDirectoryName);
            case HostOperatingSystem.MacOS:
                ArgumentException.ThrowIfNullOrWhiteSpace(userApplicationData);
                return Path.Combine(userApplicationData, MacOSDataDirectoryName);
            default:
                return LinuxDataDirectory;
        }
    }
}
