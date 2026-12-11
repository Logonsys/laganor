using Laganor.Core;
using Laganor.Core.Engines;
using Laganor.Core.Secrets;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Laganor.Engines.MySql.Tests;

public sealed class SourceFormTests
{
    private static ServiceProvider Build()
    {
        var services = new ServiceCollection();
        services.AddSingleton<ILoggerFactory>(NullLoggerFactory.Instance);
        services.AddSingleton(typeof(ILogger<>), typeof(Logger<>));
        services.AddSingleton(new AppPaths(Path.GetTempPath()));
        services.AddSingleton<ISecretStore>(new InMemorySecretStore());
        services.AddLaganorCore().AddLaganorMySqlEngines();
        return services.BuildServiceProvider();
    }

    [Theory]
    [InlineData("mysql", "MySQL")]
    [InlineData("mariadb", "MariaDB")]
    public void EachFlavourDescribesItselfWithPasswordSignInAndPort3306(string id, string name)
    {
        using var provider = Build();
        var description = provider.GetRequiredService<IDatabaseEngineRegistry>().Resolve(id).Description;

        Assert.Equal(name, description.DisplayName);
        Assert.Equal(3306, description.DefaultPort);
        Assert.Equal([SignInMode.Password], description.SignInModes);
        Assert.True(description.SupportsEncryptionChoice);
        Assert.Equal(MySqlSettings.TlsCaPathKey, description.CertificateAuthoritySetting);
        Assert.True(description.CertificateAuthorityRequiredForVerification);
        Assert.Null(description.DatabaseDetail);
    }

    [Theory]
    [InlineData(false, false, null, "none", null)]
    [InlineData(true, true, null, "required", null)]
    [InlineData(true, false, "/etc/ssl/ca.pem", "verify-full", "/etc/ssl/ca.pem")]
    public void EncryptionChoicesMapToTlsModes(bool encrypt, bool accept, string? ca, string mode, string? expectedCa)
    {
        using var provider = Build();
        var engine = provider.GetRequiredService<IDatabaseEngineRegistry>().Resolve("mysql");

        var settings = engine.ConnectionSettings(new ConnectionChoices { Encrypt = encrypt, AcceptUnverifiedCertificate = accept, CertificateAuthorityPath = ca });

        Assert.Equal(mode, settings[MySqlSettings.TlsModeKey]);
        Assert.Equal(expectedCa, settings.TryGetValue(MySqlSettings.TlsCaPathKey, out var value) ? value : null);
    }

    [Theory]
    [InlineData("mysql", false, false, null)]
    [InlineData("mysql", true, true, null)]
    [InlineData("mariadb", true, false, "/etc/ssl/ca.pem")]
    public void StoredSettingsReadBackAsTheChoicesThatWroteThem(string id, bool encrypt, bool accept, string? ca)
    {
        using var provider = Build();
        var engine = provider.GetRequiredService<IDatabaseEngineRegistry>().Resolve(id);
        var choices = new ConnectionChoices { Encrypt = encrypt, AcceptUnverifiedCertificate = accept, CertificateAuthorityPath = ca };
        var profile = new Laganor.Core.Configuration.ServerProfile { Engine = id, EngineSettings = new Dictionary<string, string>(engine.ConnectionSettings(choices), StringComparer.OrdinalIgnoreCase) };

        Assert.Equal(choices, engine.ConnectionChoicesFrom(profile));
    }

    [Fact]
    public void TheDefaultPreferredModeReadsAsEncryptedWithoutVerification()
    {
        using var provider = Build();
        var engine = provider.GetRequiredService<IDatabaseEngineRegistry>().Resolve("mysql");

        var choices = engine.ConnectionChoicesFrom(new Laganor.Core.Configuration.ServerProfile { Engine = "mysql" });

        Assert.Equal((true, true, (string?)null), (choices.Encrypt, choices.AcceptUnverifiedCertificate, choices.CertificateAuthorityPath));
    }
}
