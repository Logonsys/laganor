using System.Collections;
using Laganor.Core.Configuration;
using Xunit;

namespace Laganor.Core.Tests.Configuration;

public sealed class BootstrapConfigurationTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "laganor-tests", Guid.NewGuid().ToString("N"));

    public BootstrapConfigurationTests() => Directory.CreateDirectory(_directory);

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    [Fact]
    public void EmptySectionsOfKnownKeysAreAccepted()
        => Assert.Equal(2, BootstrapConfiguration.ReadFile(Write("{ \"Server\": { \"Listen\": [] }, \"Secrets\": {} }")).Count);

    [Fact]
    public void AMissingFileIsEmpty()
        => Assert.Empty(BootstrapConfiguration.ReadFile(Path.Combine(_directory, "laganor.json")));

    [Fact]
    public void TheFileIsFlattenedIntoConfigurationKeys()
    {
        var path = Write("""
            {
              COMMENT
              "Server": {
                "Listen": [ "127.0.0.1:8443", "[::1]:8443", ],
                "Tls": { "Mode": "self-signed" },
                "ShutdownGracePeriod": "00:02:00"
              },
              "Logging": { "Level": "Debug", "Overrides": { "Microsoft.AspNetCore": "Information" }, "File": { "RetainedDays": 7 } },
              "Secrets": { "Protector": "keyfile", "PrivateDirectoryAccounts": [ "NT SERVICE\\laganord" ] },
              "Persistence": { "BusyTimeout": "00:00:20" }
            }
            """.Replace("COMMENT", string.Concat("/", "/ a comment"), StringComparison.Ordinal));

        var values = BootstrapConfiguration.ReadFile(path);

        Assert.Equal("127.0.0.1:8443", values["Server:Listen:0"]);
        Assert.Equal("[::1]:8443", values["server:listen:1"]);
        Assert.Equal("self-signed", values["Server:Tls:Mode"]);
        Assert.Equal("Information", values["Logging:Overrides:Microsoft.AspNetCore"]);
        Assert.Equal("7", values["Logging:File:RetainedDays"]);
        Assert.Equal("NT SERVICE\\laganord", values["Secrets:PrivateDirectoryAccounts:0"]);
        Assert.Equal("00:00:20", values["Persistence:BusyTimeout"]);
    }

    [Theory]
    [InlineData("{ \"Server\": { \"Lisen\": [] , \"Listen\": [\"x\"] } }")]
    [InlineData("{ \"Home\": \"/srv\" }")]
    [InlineData("{ \"Laganor\": { \"Servers\": [] } }")]
    [InlineData("{ \"Secrets\": { \"VaultKey\": \"vault-key-value\" } }")]
    public void UnknownKeysAreRejected(string json)
    {
        var ex = Assert.Throws<BootstrapConfigurationException>(() => BootstrapConfiguration.ReadFile(Write(json)));
        Assert.Equal(BootstrapErrors.UnknownKey, ex.Code);
        Assert.DoesNotContain("vault-key-value", ex.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("{ \"Server\": ")]
    [InlineData("[ 1, 2 ]")]
    public void MalformedFilesAreRejected(string json)
        => Assert.Equal(BootstrapErrors.FileInvalid, Assert.Throws<BootstrapConfigurationException>(() => BootstrapConfiguration.ReadFile(Write(json))).Code);

    [Fact]
    public void EnvironmentVariablesMapToKeysAndVaultKeysAreNeverConfiguration()
    {
        var variables = new Hashtable
        {
            ["LAGANOR_HOME"] = "/srv/laganor",
            ["LAGANOR_SERVER__LISTEN__0"] = "0.0.0.0:8443",
            ["LAGANOR_SECRETS__PROTECTOR"] = "env",
            ["LAGANOR_VAULT_KEY"] = "c2VjcmV0",
            ["LAGANOR_VAULT_KEY_FILE"] = "/run/secrets/key",
            ["LAGANOR_LANG"] = "tr",
            ["PATH"] = "/usr/bin",
        };

        var values = BootstrapConfiguration.ReadEnvironment(variables);

        Assert.Equal("/srv/laganor", values[BootstrapConfiguration.HomeKey]);
        Assert.Equal("0.0.0.0:8443", values["Server:Listen:0"]);
        Assert.Equal("env", values["Secrets:Protector"]);
        Assert.Equal(3, values.Count);
        Assert.DoesNotContain(values.Values, v => v == "c2VjcmV0");
    }

    [Fact]
    public void AnUnknownSectionedEnvironmentVariableIsRejected()
        => Assert.Equal(
            BootstrapErrors.UnknownKey,
            Assert.Throws<BootstrapConfigurationException>(() => BootstrapConfiguration.ReadEnvironment(new Hashtable { ["LAGANOR_SERVER__LISTN__0"] = "x" })).Code);

    [Fact]
    public void CommandLineKeysInKnownSectionsAreValidatedAndHostKeysPass()
    {
        BootstrapConfiguration.ValidateArguments(["--home", "/srv", "--Server:Listen:0=127.0.0.1:1", "--Server=", "--Server:Tls=", "--environment=Development", "--contentRoot=/app"]);

        var ex = Assert.Throws<BootstrapConfigurationException>(() => BootstrapConfiguration.ValidateArguments(["--Secrets:Password=hunter2"]));
        Assert.Equal(BootstrapErrors.UnknownKey, ex.Code);
        Assert.DoesNotContain("hunter2", ex.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData("00:00:30", 30)]
    [InlineData("1.00:00:00", 86400)]
    public void DurationsParse(string? value, int? seconds)
        => Assert.Equal(seconds is null ? null : TimeSpan.FromSeconds(seconds.Value), BootstrapConfiguration.ParseDuration("x", value));

    [Theory]
    [InlineData("soon")]
    [InlineData("-00:00:01")]
    [InlineData("00:00:00")]
    public void InvalidDurationsAreRejected(string value)
        => Assert.Equal(BootstrapErrors.ValueInvalid, Assert.Throws<BootstrapConfigurationException>(() => BootstrapConfiguration.ParseDuration("x", value)).Code);

    private string Write(string json)
    {
        var path = Path.Combine(_directory, Guid.NewGuid().ToString("N") + ".json");
        File.WriteAllText(path, json);
        return path;
    }
}
