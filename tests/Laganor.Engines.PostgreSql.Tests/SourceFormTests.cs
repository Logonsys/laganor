using Laganor.Core.Engines;
using Xunit;

namespace Laganor.Engines.PostgreSql.Tests;

public sealed class SourceFormTests
{
    private static PostgreSqlEngine Engine() => new(null!, null!, null!, null!, null!);

    [Fact]
    public void TheDescriptionOffersPasswordSignInAndPort5432()
    {
        var description = Engine().Description;

        Assert.Equal("PostgreSQL", description.DisplayName);
        Assert.Equal(5432, description.DefaultPort);
        Assert.Equal([SignInMode.Password], description.SignInModes);
        Assert.True(description.SupportsEncryptionChoice);
        Assert.Equal(PostgreSqlSettings.RootCertificatePathKey, description.CertificateAuthoritySetting);
        Assert.False(description.CertificateAuthorityRequiredForVerification);
    }

    [Theory]
    [InlineData(false, false, null, "disable", null)]
    [InlineData(true, true, "/ignored.pem", "require", null)]
    [InlineData(true, false, null, "verify-full", null)]
    [InlineData(true, false, "/etc/ssl/root.crt", "verify-full", "/etc/ssl/root.crt")]
    public void EncryptionChoicesMapToSslModes(bool encrypt, bool accept, string? ca, string mode, string? expectedCa)
    {
        var settings = Engine().ConnectionSettings(new ConnectionChoices { Encrypt = encrypt, AcceptUnverifiedCertificate = accept, CertificateAuthorityPath = ca });

        Assert.Equal(mode, settings[PostgreSqlSettings.SslModeKey]);
        Assert.Equal(expectedCa, settings.TryGetValue(PostgreSqlSettings.RootCertificatePathKey, out var value) ? value : null);
    }

    [Theory]
    [InlineData(false, false, null)]
    [InlineData(true, true, null)]
    [InlineData(true, false, null)]
    [InlineData(true, false, "/etc/ssl/root.crt")]
    public void StoredSettingsReadBackAsTheChoicesThatWroteThem(bool encrypt, bool accept, string? ca)
    {
        var engine = Engine();
        var choices = new ConnectionChoices { Encrypt = encrypt, AcceptUnverifiedCertificate = accept, CertificateAuthorityPath = ca };
        var profile = new Laganor.Core.Configuration.ServerProfile { Engine = engine.Id, EngineSettings = new Dictionary<string, string>(engine.ConnectionSettings(choices), StringComparer.OrdinalIgnoreCase) };

        Assert.Equal(choices with { SignIn = SignInMode.Password }, engine.ConnectionChoicesFrom(profile));
    }

    [Theory]
    [InlineData("prefer", true, true)]
    [InlineData("verify-ca", true, false)]
    public void SslModesTheFormDoesNotWriteReadAsTheNearestChoice(string mode, bool encrypt, bool accept)
    {
        var profile = new Laganor.Core.Configuration.ServerProfile { EngineSettings = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { [PostgreSqlSettings.SslModeKey] = mode } };

        var choices = Engine().ConnectionChoicesFrom(profile);

        Assert.Equal((encrypt, accept), (choices.Encrypt, choices.AcceptUnverifiedCertificate));
    }
}
