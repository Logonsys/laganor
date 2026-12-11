using Laganor.Core;
using Laganor.Core.Platform;
using Laganor.Platform;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Laganor.Cli.Tests;

public sealed class PrepareServiceCommandTests : IDisposable
{
    private readonly string _home = Path.Combine(Path.GetTempPath(), "laganor-tests", Guid.NewGuid().ToString("N"));

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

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
    }
}
