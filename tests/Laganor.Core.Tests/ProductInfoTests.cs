using System.Reflection;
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
}
