using Laganor.Core.Configuration;
using Laganor.Core.Engines;
using Microsoft.Data.SqlClient;
using Xunit;

namespace Laganor.Engines.SqlServer.Tests;

public sealed class SqlConnectionFactoryTests
{
    private const string Secret = "S3cret;Password='x'";

    private readonly InMemorySecretStore _secrets = new();

    private static ServerProfile SqlLoginProfile(string? secretName = null)
    {
        var server = new ServerProfile
        {
            Id = "erp",
            Connection = new ConnectionOptions
            {
                Host = " sql01 ",
                Port = 1433,
                UserName = "backup",
                PasswordSecretName = secretName,
                ConnectTimeoutSeconds = 7,
            },
        };
        new SqlServerSettings { IntegratedSecurity = false, CommandTimeoutSeconds = 99 }.ApplyTo(server);
        return server;
    }

    private static SqlConnectionStringBuilder Parse(SqlConnectionSettings settings) => new(settings.ConnectionString);

    [Fact]
    public void IntegratedSecurityHasNoUserOrPassword()
    {
        var settings = new SqlConnectionFactory(_secrets).Describe(new ServerProfile { Id = "erp" });
        var builder = Parse(settings);

        Assert.True(builder.IntegratedSecurity);
        Assert.Equal("", builder.UserID);
        Assert.Equal("", builder.Password);
        Assert.Equal("localhost", builder.DataSource);
        Assert.Equal("master", builder.InitialCatalog);
        Assert.Equal(SqlServerSettings.DefaultCommandTimeoutSeconds, builder.CommandTimeout);
        Assert.Null(settings.UserId);
        Assert.Contains("Authentication = Integrated", settings.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void SqlLoginReadsThePasswordFromTheDefaultSecret()
    {
        _secrets.SetString("db-password-erp", Secret);

        var settings = new SqlConnectionFactory(_secrets).Describe(SqlLoginProfile(), database: "Sales");
        var builder = Parse(settings);

        Assert.False(builder.IntegratedSecurity);
        Assert.Equal("backup", builder.UserID);
        Assert.Equal(Secret, builder.Password);
        Assert.Equal("sql01,1433", builder.DataSource);
        Assert.Equal("Sales", builder.InitialCatalog);
        Assert.Equal(7, builder.ConnectTimeout);
        Assert.Equal(99, builder.CommandTimeout);
    }

    [Theory]
    [InlineData(@"sql01\PROD", null, @"sql01\PROD")]
    [InlineData("sql01", 14330, "sql01,14330")]
    [InlineData(" tcp:sql01 ", null, "tcp:sql01")]
    public void DataSourceCombinesHostAndOptionalPort(string host, int? port, string expected)
        => Assert.Equal(expected, SqlConnectionFactory.DataSourceFor(new ConnectionOptions { Host = host, Port = port }));

    [Fact]
    public void ExplicitSecretNameWins()
    {
        _secrets.SetString("db-password-erp", "wrong");
        _secrets.SetString("custom", Secret);

        var builder = Parse(new SqlConnectionFactory(_secrets).Describe(SqlLoginProfile(" custom ")));

        Assert.Equal(Secret, builder.Password);
    }

    [Fact]
    public void TransientCredentialTakesPrecedenceOverTheProfile()
    {
        _secrets.SetString("db-password-erp", "stored");
        var factory = new SqlConnectionFactory(_secrets);

        var sqlLogin = Parse(factory.Describe(SqlLoginProfile(), TransientCredential.WithPassword("admin", "typed")));
        Assert.Equal("admin", sqlLogin.UserID);
        Assert.Equal("typed", sqlLogin.Password);

        var integrated = Parse(factory.Describe(SqlLoginProfile(), TransientCredential.Integrated()));
        Assert.True(integrated.IntegratedSecurity);
        Assert.Equal("", integrated.Password);
    }

    [Fact]
    public void TransientCredentialNeedsNoSecretStore()
    {
        var builder = Parse(new SqlConnectionFactory().Describe(SqlLoginProfile(), TransientCredential.WithPassword("sa", "pw")));

        Assert.Equal("pw", builder.Password);
    }

    [Fact]
    public void TlsIsMandatoryAndCertificatesAreValidatedByDefault()
    {
        var factory = new SqlConnectionFactory(_secrets);
        var settings = factory.Describe(new ServerProfile { Id = "erp" });
        var builder = Parse(settings);

        Assert.Equal(SqlConnectionEncryptOption.Mandatory, builder.Encrypt);
        Assert.False(builder.TrustServerCertificate);
        Assert.False(builder.PersistSecurityInfo);
        Assert.Equal(PoolBlockingPeriod.NeverBlock, builder.PoolBlockingPeriod);
        Assert.Equal("Laganor", builder.ApplicationName);

        var trusting = new ServerProfile { Id = "erp" };
        trusting.EngineSettings[SqlServerSettings.TrustServerCertificateKey] = "true";
        Assert.True(Parse(factory.Describe(trusting)).TrustServerCertificate);
        Assert.Equal(SqlConnectionEncryptOption.Mandatory, Parse(factory.Describe(trusting)).Encrypt);
    }

    [Fact]
    public void PasswordNeverAppearsInDescriptions()
    {
        _secrets.SetString("db-password-erp", Secret);
        var factory = new SqlConnectionFactory(_secrets);

        var settings = factory.Describe(SqlLoginProfile());
        using var connection = factory.Create(SqlLoginProfile());
        var transient = factory.Describe(SqlLoginProfile(), TransientCredential.WithPassword("admin", Secret));

        Assert.DoesNotContain(Secret, settings.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(Secret, transient.ToString(), StringComparison.Ordinal);
        Assert.Contains("SqlLogin(backup)", settings.ToString(), StringComparison.Ordinal);
        Assert.Contains("SqlLogin(admin)", transient.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(Secret, connection.ToString() ?? "", StringComparison.Ordinal);
    }

    [Fact]
    public void MissingPasswordSecretIsAnExplicitError()
    {
        var missing = Assert.Throws<EngineOperationException>(() => new SqlConnectionFactory(_secrets).Describe(SqlLoginProfile()));
        var noStore = Assert.Throws<EngineOperationException>(() => new SqlConnectionFactory().Describe(SqlLoginProfile()));

        Assert.Equal(EngineErrorCodes.PasswordUnavailable, missing.Code);
        Assert.Equal(EngineErrorCodes.PasswordUnavailable, noStore.Code);
        Assert.Contains("db-password-erp", missing.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void InvalidProfilesAreRejected()
    {
        var factory = new SqlConnectionFactory(_secrets);
        var noServer = new ServerProfile { Id = "erp", Connection = new ConnectionOptions { Host = " " } };
        var noUser = new ServerProfile { Id = "erp" };
        noUser.EngineSettings[SqlServerSettings.IntegratedSecurityKey] = "false";
        var badSetting = new ServerProfile { Id = "erp" };
        badSetting.EngineSettings[SqlServerSettings.CommandTimeoutSecondsKey] = "soon";

        Assert.Throws<ArgumentException>(() => factory.Describe(noServer));
        Assert.Throws<ArgumentException>(() => factory.Describe(noUser));
        Assert.Equal(
            EngineErrorCodes.InvalidSetting,
            Assert.Throws<EngineOperationException>(() => factory.Describe(badSetting)).Code);
    }
}
