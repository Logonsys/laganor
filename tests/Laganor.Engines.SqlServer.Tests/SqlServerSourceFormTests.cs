using Laganor.Core.Configuration;
using Laganor.Core.Engines;
using Microsoft.Data.SqlClient;
using Xunit;

namespace Laganor.Engines.SqlServer.Tests;

public sealed class SqlServerSourceFormTests
{
    private static SqlServerEngine Engine() => new(new FakeCatalog(), new FakeBackupService(), null!, null!, null!, null!);

    [Fact]
    public void TheDescriptionOffersBothSignInModesTheDefaultPortAndTheRecoveryModel()
    {
        var description = Engine().Description;

        Assert.Equal("SQL Server", description.DisplayName);
        Assert.Equal(1433, description.DefaultPort);
        Assert.Equal([SignInMode.ServiceAccount, SignInMode.Password], description.SignInModes);
        Assert.True(description.SupportsEncryptionChoice);
        Assert.Equal(SqlServerDatabaseDetails.RecoveryModel, description.DatabaseDetail);
        Assert.Null(description.CertificateAuthoritySetting);
    }

    [Theory]
    [InlineData(SignInMode.ServiceAccount, true, false, "true", "true", "false")]
    [InlineData(SignInMode.Password, true, true, "false", "true", "true")]
    [InlineData(SignInMode.Password, false, false, "false", "false", "false")]
    public void ConnectionChoicesBecomeEngineSettings(SignInMode signIn, bool encrypt, bool accept, string integrated, string encrypted, string trust)
    {
        var settings = Engine().ConnectionSettings(new ConnectionChoices { SignIn = signIn, Encrypt = encrypt, AcceptUnverifiedCertificate = accept });

        Assert.Equal(integrated, settings[SqlServerSettings.IntegratedSecurityKey]);
        Assert.Equal(encrypted, settings[SqlServerSettings.EncryptKey]);
        Assert.Equal(trust, settings[SqlServerSettings.TrustServerCertificateKey]);
    }

    [Fact]
    public void TheEncryptSettingControlsTheConnectionString()
    {
        var encrypted = new ServerProfile { Id = "erp" };
        var plain = new ServerProfile { Id = "erp" };
        plain.EngineSettings[SqlServerSettings.EncryptKey] = "false";

        var factory = new SqlConnectionFactory();

        Assert.Equal(SqlConnectionEncryptOption.Mandatory, new SqlConnectionStringBuilder(factory.Describe(encrypted).ConnectionString).Encrypt);
        Assert.Equal(SqlConnectionEncryptOption.Optional, new SqlConnectionStringBuilder(factory.Describe(plain).ConnectionString).Encrypt);
        Assert.True(SqlServerSettings.From(encrypted).Encrypt);
        Assert.False(SqlServerSettings.From(plain).Encrypt);
    }

    [Theory]
    [InlineData("16.0.4135.4", "Standard Edition (64-bit)", "SQL Server 2022 Standard")]
    [InlineData("15.0.2000.5", "Developer Edition (64-bit)", "SQL Server 2019 Developer")]
    [InlineData("17.0.100.1", "Enterprise Edition: Core-based Licensing (64-bit)", "SQL Server 2025 Enterprise Edition: Core-based Licensing")]
    [InlineData("10.50.1600.1", "Express Edition", "SQL Server Express")]
    public void ProductNamesUseTheReleaseYearAndTheShortEdition(string version, string edition, string expected)
        => Assert.Equal(expected, SqlServerProduct.Name(version, edition));

    [Theory]
    [InlineData("FULL", "full")]
    [InlineData("SIMPLE", "simple")]
    [InlineData("BULK_LOGGED", "bulk-logged")]
    [InlineData(null, null)]
    public void RecoveryModelsBecomeStableCodes(string? description, string? expected)
        => Assert.Equal(expected, SqlServerProduct.RecoveryModel(description));

    [Theory]
    [InlineData("Linux", "3f1a2b4c5d6e", ServerPlatform.Linux, true)]
    [InlineData("Linux", "sql-linux-01", ServerPlatform.Linux, false)]
    [InlineData("Windows", "ERP-SQL-01", ServerPlatform.Windows, false)]
    [InlineData(null, "ERP-SQL-01", ServerPlatform.Unknown, null)]
    public void TheHostPlatformAndContainerAreDetected(string? platform, string machine, ServerPlatform expected, bool? container)
    {
        var environment = new SqlServerEnvironment
        {
            MachineName = machine,
            Edition = "Standard Edition (64-bit)",
            ProductVersion = "16.0.4135.4",
            LoginName = "sa",
            HostPlatform = platform,
            DefaultDomain = "CORP",
            ServiceAccount = "NT Service\\MSSQLSERVER",
        }.ToEngineEnvironment();

        Assert.Equal(expected, environment.Platform);
        Assert.Equal(container, environment.InContainer);
        Assert.Equal("CORP", environment.Domain);
        Assert.Equal("NT Service\\MSSQLSERVER", environment.ServiceAccount);
    }

    [Theory]
    [InlineData(SignInMode.ServiceAccount, true, false)]
    [InlineData(SignInMode.Password, true, true)]
    [InlineData(SignInMode.Password, false, false)]
    public void StoredSettingsReadBackAsTheChoicesThatWroteThem(SignInMode signIn, bool encrypt, bool accept)
    {
        var engine = Engine();
        var choices = new ConnectionChoices { SignIn = signIn, Encrypt = encrypt, AcceptUnverifiedCertificate = accept };
        var profile = new ServerProfile { Engine = engine.Id, EngineSettings = new Dictionary<string, string>(engine.ConnectionSettings(choices), StringComparer.OrdinalIgnoreCase) };

        Assert.Equal(choices, engine.ConnectionChoicesFrom(profile));
    }
}
