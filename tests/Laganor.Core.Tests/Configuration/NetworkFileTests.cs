using Laganor.Core.Configuration;
using Xunit;

namespace Laganor.Core.Tests.Configuration;

public sealed class NetworkFileTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "laganor-network-file", Guid.NewGuid().ToString("N"));

    public NetworkFileTests()
    {
        Directory.CreateDirectory(_directory);
    }

    [Fact]
    public void TheNetworkFileAcceptsOnlyListenTlsAndProxyKeys()
    {
        var path = Write("""
            {
              "Version": 4,
              "Server": {
                "Listen": [ "0.0.0.0:9443" ],
                "Tls": { "Mode": "provided", "CertificatePath": "/etc/x.pem", "HostNames": [ "backup.example" ] },
                "Proxy": { "KnownProxies": [ "10.0.0.5" ], "KnownNetworks": [] }
              }
            }
            """);

        var values = BootstrapConfiguration.ReadNetworkFile(path);

        Assert.Equal("0.0.0.0:9443", values["Server:Listen:0"]);
        Assert.Equal("provided", values["Server:Tls:Mode"]);
        Assert.Equal("backup.example", values["Server:Tls:HostNames:0"]);
        Assert.Equal("10.0.0.5", values["Server:Proxy:KnownProxies:0"]);
        Assert.False(values.ContainsKey("Version"));
    }

    [Theory]
    [InlineData("""{ "Server": { "ShutdownGracePeriod": "00:01:00" } }""")]
    [InlineData("""{ "Logging": { "Level": "Debug" } }""")]
    [InlineData("""{ "Secrets": { "Protector": "env" } }""")]
    [InlineData("""{ "Server": { "Listn": [ "x" ] } }""")]
    public void OtherKeysAreRefused(string json)
    {
        var ex = Assert.Throws<BootstrapConfigurationException>(() => BootstrapConfiguration.ReadNetworkFile(Write(json)));

        Assert.Equal(BootstrapErrors.UnknownKey, ex.Code);
    }

    [Fact]
    public void AMissingFileIsEmptyAndAMalformedOneIsRefused()
    {
        Assert.Empty(BootstrapConfiguration.ReadNetworkFile(Path.Combine(_directory, "missing.json")));
        Assert.Equal(BootstrapErrors.FileInvalid, Assert.Throws<BootstrapConfigurationException>(() => BootstrapConfiguration.ReadNetworkFile(Write("[1]"))).Code);
        Assert.True(BootstrapConfiguration.IsNetworkFileKey("Server:Listen:3"));
        Assert.False(BootstrapConfiguration.IsNetworkFileKey("Server:ShutdownGracePeriod"));
    }

    [Fact]
    public void TheFileLivesInThePrivateDirectory()
    {
        var paths = new AppPaths(_directory);

        Assert.Equal(Path.Combine(_directory, "private", "network.json"), paths.NetworkConfigurationPath);
    }

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    private string Write(string json)
    {
        var path = Path.Combine(_directory, Guid.NewGuid().ToString("N") + ".json");
        File.WriteAllText(path, json);
        return path;
    }
}
