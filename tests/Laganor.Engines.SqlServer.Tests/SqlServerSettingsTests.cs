using Laganor.Core.Configuration;
using Laganor.Core.Engines;
using Xunit;

namespace Laganor.Engines.SqlServer.Tests;

public sealed class SqlServerSettingsTests
{
    [Fact]
    public void AnEmptyProfileGetsTheSafeDefaults()
    {
        var settings = SqlServerSettings.From(new ServerProfile());

        Assert.True(settings.IntegratedSecurity);
        Assert.False(settings.TrustServerCertificate);
        Assert.Equal(SqlServerSettings.DefaultCommandTimeoutSeconds, settings.CommandTimeoutSeconds);
        Assert.True(settings.Checksum);
        Assert.True(settings.CopyOnly);
    }

    [Fact]
    public void SettingsRoundTripThroughTheProfileAsPlainStrings()
    {
        var server = new ServerProfile { Id = "erp" };
        var written = new SqlServerSettings
        {
            IntegratedSecurity = false,
            TrustServerCertificate = true,
            CommandTimeoutSeconds = 0,
            Checksum = false,
            CopyOnly = false,
        };

        written.ApplyTo(server);
        var read = SqlServerSettings.From(server.Clone());

        Assert.Equal(SqlServerEngine.EngineId, server.Engine);
        Assert.Equal("false", server.EngineSettings[SqlServerSettings.IntegratedSecurityKey]);
        Assert.Equal("0", server.EngineSettings[SqlServerSettings.CommandTimeoutSecondsKey]);
        Assert.False(read.IntegratedSecurity);
        Assert.True(read.TrustServerCertificate);
        Assert.Equal(0, read.CommandTimeoutSeconds);
        Assert.False(read.Checksum);
        Assert.False(read.CopyOnly);
    }

    [Fact]
    public void SettingsFromConfigurationAreReadIgnoringKeyCase()
    {
        var server = new ServerProfile
        {
            EngineSettings = new Dictionary<string, string>(StringComparer.Ordinal) { ["trustServerCertificate"] = "True" },
        };

        Assert.True(SqlServerSettings.From(server).TrustServerCertificate);
    }

    [Theory]
    [InlineData(SqlServerSettings.IntegratedSecurityKey, "maybe")]
    [InlineData(SqlServerSettings.CommandTimeoutSecondsKey, "-5")]
    [InlineData(SqlServerSettings.ChecksumKey, "on")]
    public void InvalidValuesAreTypedFailures(string key, string value)
    {
        var server = new ServerProfile();
        server.EngineSettings[key] = value;

        var ex = Assert.Throws<EngineOperationException>(() => SqlServerSettings.From(server));

        Assert.Equal(EngineErrorCodes.InvalidSetting, ex.Code);
    }
}
