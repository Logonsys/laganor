using System.Reflection;
using Laganor.Core.Configuration;
using Xunit;

namespace Laganor.Core.Tests;

public sealed class ProductInfoTests
{
    [Fact]
    public void NameIsLaganor() => Assert.Equal("Laganor", ProductInfo.Name);

    [Fact]
    public void VersionMatchesAssemblyInformationalVersion()
    {
        var expected = typeof(ProductInfo).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;

        Assert.NotNull(expected);
        Assert.Equal(expected, ProductInfo.Version);
        Assert.Matches(@"^\d+\.\d+\.\d+", ProductInfo.Version);
    }

    [Fact]
    public void TheSourceIsTheRepositoryTheReleasesComeFrom()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Laganor.slnx")))
        {
            directory = directory.Parent;
        }

        if (directory is null)
        {
            Assert.Skip("The repository root is not above the test assembly.");
            return;
        }

        var image = File.ReadAllText(Path.Combine(directory.FullName, "packaging", "container", "Dockerfile"));
        var winget = File.ReadAllText(Path.Combine(directory.FullName, "packaging", "windows", "winget", "Logonsys.Laganor.installer.yaml"));

        Assert.Contains($"org.opencontainers.image.source=\"{ProductInfo.SourceUrl}\"", image, StringComparison.Ordinal);
        Assert.Contains($"InstallerUrl: {ProductInfo.SourceUrl}/releases/download/", winget, StringComparison.Ordinal);
        Assert.StartsWith(ProductInfo.SourceUrl + "/releases/latest/download/", UpdateOptions.DefaultFeed, StringComparison.Ordinal);
    }
}
