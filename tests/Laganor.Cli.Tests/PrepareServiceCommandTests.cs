using Laganor.Core;
using Laganor.Core.Configuration;
using Laganor.Core.Platform;
using Laganor.Platform;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Laganor.Cli.Tests;

public sealed class PrepareServiceCommandTests : IDisposable
{
    private readonly string _home = Path.Combine(Path.GetTempPath(), "laganor-tests", Guid.NewGuid().ToString("N"));

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string Https(string rest) => "https" + Uri.SchemeDelimiter + rest;

    private IReadOnlyDictionary<string, string> Environment => new Dictionary<string, string> { ["LAGANOR_HOME"] = _home };

    public void Dispose()
    {
        if (Directory.Exists(_home))
        {
            Directory.Delete(_home, recursive: true);
        }
    }

    [Fact]
    public async Task PrepareServiceCreatesAHardenedLayoutAndCanRunAgain()
    {
        var first = await Cli.RunAsync(["local", "prepare-service"], cancellationToken: Ct, environment: Environment);
        var second = await Cli.RunAsync(["local", "prepare-service"], cancellationToken: Ct, environment: Environment);

        Assert.Equal(0, first.ExitCode);
        Assert.Equal(0, second.ExitCode);
        Assert.Contains("Prepared the data directory", first.Output, StringComparison.Ordinal);
        var paths = new AppPaths(_home);
        Assert.True(Directory.Exists(paths.PrivateDirectory));
        Assert.True(Directory.Exists(paths.StagingDirectory));
        var services = new ServiceCollection();
        services.AddSingleton(paths);
        services.AddLaganorPlatform();
        using var provider = services.BuildServiceProvider();
        var report = provider.GetRequiredService<IDataDirectoryHardening>().Check(paths.PrivateDirectory);
        Assert.True(report.IsHardened, string.Join("; ", report.Findings));
    }

    [Fact]
    public async Task APortOfANewInstallationIsWrittenOnceAndAnExistingAddressStays()
    {
        var paths = new AppPaths(_home);

        var first = await Cli.RunAsync(["local", "prepare-service", "--port", "9443"], cancellationToken: Ct, environment: Environment);
        var second = await Cli.RunAsync(["local", "prepare-service", "--port", "9555"], cancellationToken: Ct, environment: Environment);

        Assert.Equal(0, first.ExitCode);
        Assert.Contains("The console listens on port 9443: " + Https("localhost:9443"), first.Output, StringComparison.Ordinal);
        Assert.Equal(0, second.ExitCode);
        Assert.Contains("already set, so --port 9555 changes nothing", second.Output, StringComparison.Ordinal);
        Assert.Equal("localhost:9443", BootstrapConfiguration.ReadNetworkFile(paths.NetworkConfigurationPath)["Server:Listen:0"]);
        Assert.Equal("[InternetShortcut]\r\nURL=" + Https("localhost:9443/") + "\r\n", await File.ReadAllTextAsync(paths.ConsoleAddressPath, Ct));
    }

    [Fact]
    public async Task TheDefaultPortWritesNoNetworkSettingsAndAnAddressInLaganorJsonStays()
    {
        var paths = new AppPaths(_home);

        var defaults = await Cli.RunAsync(["local", "prepare-service", "--port", "8443"], cancellationToken: Ct, environment: Environment);
        await File.WriteAllTextAsync(paths.BootstrapConfigurationPath, """{ "Server": { "Listen": [ "0.0.0.0:443" ] } }""", Ct);
        var kept = await Cli.RunAsync(["local", "prepare-service", "--port", "9443"], cancellationToken: Ct, environment: Environment);

        Assert.Equal(0, defaults.ExitCode);
        Assert.Contains("The console listens on port 8443", defaults.Output, StringComparison.Ordinal);
        Assert.Contains("--port 9443 changes nothing", kept.Output, StringComparison.Ordinal);
        Assert.False(File.Exists(paths.NetworkConfigurationPath));
        Assert.Contains("URL=" + Https("localhost:8443/"), await File.ReadAllTextAsync(paths.ConsoleAddressPath, Ct), StringComparison.Ordinal);
    }

    [Fact]
    public async Task AnAddressInTheEnvironmentStays()
    {
        var environment = new Dictionary<string, string>(Environment) { ["LAGANOR_SERVER__LISTEN__0"] = "localhost:7443" };

        var result = await Cli.RunAsync(["local", "prepare-service", "--port", "9443"], cancellationToken: Ct, environment: environment);

        Assert.Equal(0, result.ExitCode);
        Assert.Contains("--port 9443 changes nothing", result.Output, StringComparison.Ordinal);
        Assert.False(File.Exists(new AppPaths(_home).NetworkConfigurationPath));
    }

    [Theory]
    [InlineData("0")]
    [InlineData("65536")]
    [InlineData("84a3")]
    public async Task APortOutsideTheRangeIsRefused(string port)
    {
        var result = await Cli.RunAsync(["local", "prepare-service", "--port", port], cancellationToken: Ct, environment: Environment);

        Assert.Equal(ExitCodes.Usage, result.ExitCode);
        Assert.Contains($"--port takes a port from 1 to 65535, not {port}.", result.Error, StringComparison.Ordinal);
        Assert.False(Directory.Exists(_home));
    }

    [Fact]
    public async Task TheGrantedAccountIsNamedAndTurkishTextExists()
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Skip("Granting another account to the private folder is a Windows feature.");
        }

        var result = await Cli.RunAsync(["local", "prepare-service", "--account", "NT AUTHORITY\\LOCAL SERVICE"], language: "tr", cancellationToken: Ct, environment: Environment);

        Assert.Equal(0, result.ExitCode);
        Assert.Contains("hizmet hesab\u0131 i\u00e7in haz\u0131rland\u0131", result.Output, StringComparison.Ordinal);
        Assert.Contains("LOCAL SERVICE", result.Output, StringComparison.Ordinal);
        if (OperatingSystem.IsWindows())
        {
            Assert.True(LocalServiceMayWrite(new AppPaths(_home).ConsoleAddressPath), "LOCAL SERVICE may not rewrite console.url.");
        }
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static bool LocalServiceMayWrite(string path)
    {
        var localService = new System.Security.Principal.SecurityIdentifier(System.Security.Principal.WellKnownSidType.LocalServiceSid, null);
        foreach (System.Security.AccessControl.FileSystemAccessRule rule in new FileInfo(path)
                     .GetAccessControl()
                     .GetAccessRules(includeExplicit: true, includeInherited: false, typeof(System.Security.Principal.SecurityIdentifier)))
        {
            if (rule.IdentityReference.Equals(localService)
                && rule.AccessControlType == System.Security.AccessControl.AccessControlType.Allow
                && rule.FileSystemRights.HasFlag(System.Security.AccessControl.FileSystemRights.WriteData))
            {
                return true;
            }
        }

        return false;
    }
}
