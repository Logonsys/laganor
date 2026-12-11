using Laganor.Core.Configuration;
using Laganor.Core.Engines;
using Laganor.Engines.PostgreSql.Tools;
using Npgsql;
using Xunit;

namespace Laganor.Engines.PostgreSql.Tests;

public sealed class SettingsAndConnectionTests
{
    [Fact]
    public void DefaultsAreSafeAndPortable()
    {
        var settings = PostgreSqlSettings.From(new ServerProfile());

        Assert.Equal(PostgreSqlSslMode.Prefer, settings.SslMode);
        Assert.Equal("postgres", settings.MaintenanceDatabase);
        Assert.Equal(DumpCompressionMethod.Gzip, settings.DumpCompression);
        Assert.Equal(-1, settings.DumpCompressionLevel);
        Assert.Equal(RolePasswordMode.Auto, settings.RolePasswords);
        Assert.Equal(PostgreSqlSettings.DefaultBackupTimeoutSeconds, settings.BackupTimeoutSeconds);
        Assert.True(settings.RestoreExitOnError);
        Assert.True(settings.BackupGlobals);
        Assert.Equal(1, settings.RestoreJobs);
        Assert.Empty(settings.ClientToolsPaths);
    }

    [Fact]
    public void SettingsRoundTripThroughTheProfile()
    {
        var profile = new ServerProfile();
        var written = new PostgreSqlSettings
        {
            SslMode = PostgreSqlSslMode.VerifyFull,
            RootCertificatePath = "/etc/ssl/ca.pem",
            MaintenanceDatabase = "admin",
            ClientToolsPaths = ["/opt/pg/17/bin", "/opt/pg/19/bin"],
            DumpCompression = DumpCompressionMethod.Zstd,
            DumpCompressionLevel = 5,
            BackupTimeoutSeconds = 60,
            LockWaitTimeoutSeconds = 30,
            RolePasswords = RolePasswordMode.Omit,
            RestoreJobs = 4,
            RestoreNoOwner = true,
            RestoreNoPrivileges = true,
            RestoreExitOnError = false,
            BackupGlobals = false,
        };

        written.ApplyTo(profile);
        var read = PostgreSqlSettings.From(profile);

        Assert.Equal(PostgreSqlEngine.EngineId, profile.Engine);
        Assert.Equal("verify-full", profile.EngineSettings[PostgreSqlSettings.SslModeKey]);
        Assert.Equivalent(written, read);
    }

    [Theory]
    [InlineData(PostgreSqlSettings.SslModeKey, "allow")]
    [InlineData(PostgreSqlSettings.DumpCompressionKey, "brotli")]
    [InlineData(PostgreSqlSettings.RolePasswordsKey, "maybe")]
    [InlineData(PostgreSqlSettings.RestoreJobsKey, "0")]
    [InlineData(PostgreSqlSettings.RestoreJobsKey, "65")]
    [InlineData(PostgreSqlSettings.DumpCompressionLevelKey, "23")]
    public void InvalidSettingsAreRefused(string key, string value)
    {
        var profile = new ServerProfile();
        profile.EngineSettings[key] = value;

        var ex = Assert.Throws<EngineOperationException>(() => PostgreSqlSettings.From(profile));

        Assert.Equal(EngineErrorCodes.InvalidSetting, ex.Code);
    }

    [Fact]
    public void ThePasswordComesFromTheVaultAndIsNeverPrinted()
    {
        var secrets = new InMemorySecretStore();
        secrets.SetString(Profiles.SecretName, "s3cr:et\\");
        var parameters = new PostgreSqlConnectionFactory(secrets).Describe(Profiles.Server(), database: "app");

        Assert.Equal("db.example", parameters.Host);
        Assert.Equal(5433, parameters.Port);
        Assert.Equal("backup", parameters.UserName);
        Assert.Equal("app", parameters.Database);
        Assert.Equal("s3cr:et\\", parameters.Password);
        Assert.DoesNotContain("s3cr", parameters.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void TheMaintenanceDatabaseAndDefaultPortAreUsedWhenNothingIsGiven()
    {
        var secrets = new InMemorySecretStore();
        secrets.SetString(Profiles.SecretName, "x");
        var server = Profiles.Server(s => s.MaintenanceDatabase = "maint");
        server.Connection.Port = null;

        var parameters = new PostgreSqlConnectionFactory(secrets).Describe(server);

        Assert.Equal("maint", parameters.Database);
        Assert.Equal(PostgreSqlSettings.DefaultPort, parameters.Port);
    }

    [Fact]
    public void AMissingSecretIsReportedAsUnavailablePassword()
    {
        var ex = Assert.Throws<EngineOperationException>(() => new PostgreSqlConnectionFactory(new InMemorySecretStore()).Describe(Profiles.Server()));

        Assert.Equal(EngineErrorCodes.PasswordUnavailable, ex.Code);
    }

    [Fact]
    public void ATransientCredentialReplacesTheStoredLogin()
    {
        var parameters = new PostgreSqlConnectionFactory().Describe(Profiles.Server(), TransientCredential.WithPassword("admin", "pw"));

        Assert.Equal("admin", parameters.UserName);
        Assert.Equal("pw", parameters.Password);
    }

    [Theory]
    [InlineData(PostgreSqlSslMode.Disable, SslMode.Disable, false)]
    [InlineData(PostgreSqlSslMode.Prefer, SslMode.Prefer, false)]
    [InlineData(PostgreSqlSslMode.Require, SslMode.Require, false)]
    [InlineData(PostgreSqlSslMode.VerifyCa, SslMode.VerifyCA, true)]
    [InlineData(PostgreSqlSslMode.VerifyFull, SslMode.VerifyFull, true)]
    public void TlsModesMapToNpgsqlAndTheRootCertificateIsUsedOnlyForVerification(PostgreSqlSslMode mode, SslMode expected, bool usesRoot)
    {
        var builder = PostgreSqlConnectionFactory.Build(Parameters(mode));

        Assert.Equal(expected, builder.SslMode);
        Assert.Equal(usesRoot ? "/ca.pem" : null, builder.RootCertificate);
        Assert.False(builder.Pooling);
        Assert.Equal(7, builder.Timeout);
        Assert.Equal(9, builder.CommandTimeout);
    }

    [Fact]
    public void TheServiceFileCarriesTheConnectionButNotThePassword()
    {
        var content = ToolConnectionFiles.ServiceFileContent(Parameters(PostgreSqlSslMode.VerifyFull));

        Assert.StartsWith("[laganor]\n", content, StringComparison.Ordinal);
        Assert.Contains("host=db\n", content, StringComparison.Ordinal);
        Assert.Contains("port=5432\n", content, StringComparison.Ordinal);
        Assert.Contains("user=u\n", content, StringComparison.Ordinal);
        Assert.Contains("dbname=d \u00e7\n", content, StringComparison.Ordinal);
        Assert.Contains("sslmode=verify-full\n", content, StringComparison.Ordinal);
        Assert.Contains("sslrootcert=" + Path.GetFullPath("/ca.pem") + "\n", content, StringComparison.Ordinal);
        Assert.Contains("connect_timeout=7\n", content, StringComparison.Ordinal);
        Assert.DoesNotContain("password", content, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("plain", "*:*:*:*:plain\n")]
    [InlineData("a:b\\c", "*:*:*:*:a\\:b\\\\c\n")]
    [InlineData(" spaced ", "*:*:*:*: spaced \n")]
    public void ThePasswordFileEscapesSeparators(string password, string expected)
        => Assert.Equal(expected, ToolConnectionFiles.PassFileContent(password));

    [Theory]
    [InlineData("line\nbreak")]
    [InlineData("carriage\rreturn")]
    public void LineBreaksCannotReachTheToolFiles(string value)
    {
        Assert.Equal(PostgreSqlErrorCodes.UnsupportedValue, Assert.Throws<EngineOperationException>(() => ToolConnectionFiles.PassFileContent(value)).Code);
        Assert.Equal(
            PostgreSqlErrorCodes.UnsupportedValue,
            Assert.Throws<EngineOperationException>(() => ToolConnectionFiles.ServiceFileContent(Parameters(PostgreSqlSslMode.Prefer) with { Database = value })).Code);
    }

    [Fact]
    public void ADatabaseNameWithSurroundingSpacesIsRefusedForTheTools()
        => Assert.Throws<EngineOperationException>(() => ToolConnectionFiles.ServiceFileContent(Parameters(PostgreSqlSslMode.Prefer) with { Database = "db " }));

    [Fact]
    public void ConnectionFilesArePrivateAndDeletedWhenDisposed()
    {
        using var temp = new TempDirectory();
        var hardening = new RecordingHardening();

        string service, pass;
        using (var files = ToolConnectionFiles.Create(Parameters(PostgreSqlSslMode.Require) with { Password = "pw" }, hardening, temp.Path))
        {
            service = files.Environment[ToolConnectionFiles.ServiceFileVariable];
            pass = files.Environment[ToolConnectionFiles.PassFileVariable];
            Assert.Equal(ToolConnectionFiles.ServiceName, files.Environment[ToolConnectionFiles.ServiceVariable]);
            Assert.Equal("C", files.Environment["LC_ALL"]);
            Assert.Equal([service, pass], hardening.PrivateFiles);
            Assert.Equal("*:*:*:*:pw\n", File.ReadAllText(pass));
        }

        Assert.False(File.Exists(service));
        Assert.False(File.Exists(pass));
    }

    private static PostgreSqlConnectionParameters Parameters(PostgreSqlSslMode mode) => new()
    {
        Host = "db",
        Port = 5432,
        UserName = "u",
        Database = "d \u00e7",
        SslMode = mode,
        RootCertificatePath = "/ca.pem",
        ConnectTimeoutSeconds = 7,
        CommandTimeoutSeconds = 9,
    };
}
