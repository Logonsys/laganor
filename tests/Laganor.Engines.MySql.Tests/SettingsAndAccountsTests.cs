using Laganor.Core.Configuration;
using Laganor.Core.Engines;
using MySqlConnector;
using Xunit;

namespace Laganor.Engines.MySql.Tests;

public sealed class MySqlSettingsTests
{
    private static ServerProfile Profile(params (string Key, string Value)[] settings)
    {
        var profile = new ServerProfile { Id = "db", Engine = MySqlEngine.EngineId, Connection = new ConnectionOptions { Host = "db", UserName = "backup" } };
        foreach (var (key, value) in settings)
        {
            profile.EngineSettings[key] = value;
        }

        return profile;
    }

    [Fact]
    public void DefaultsAreSafe()
    {
        var settings = MySqlSettings.From(Profile());

        Assert.Equal(ConnectionTransport.Tcp, settings.Transport);
        Assert.Equal(TlsMode.Preferred, settings.TlsMode);
        Assert.Equal(ConsistencyMode.SingleTransaction, settings.Consistency);
        Assert.True(settings.RecordBinaryLogPosition);
        Assert.False(settings.BackupGlobals);
        Assert.False(settings.TrialLoad);
        Assert.False(settings.AllowPublicKeyRetrieval);
        Assert.Equal(DefinerHandling.Strip, settings.RestoreDefiners);
        Assert.Equal(RestoredEventState.Disabled, settings.RestoredEvents);
        Assert.Equal(TimeSpan.FromMinutes(720), settings.RunTimeout);
    }

    [Fact]
    public void ReadsEverySetting()
    {
        var settings = MySqlSettings.From(Profile(
            ("transport", "socket"),
            ("SocketPath", "/run/mysqld/mysqld.sock"),
            ("TlsMode", "verify-full"),
            ("TlsCaPath", "/etc/ca.pem"),
            ("Consistency", "lock-tables"),
            ("BackupGlobals", "true"),
            ("TrialLoad", "true"),
            ("RestoreDefiners", "keep"),
            ("RestoredEvents", "keep"),
            ("RunTimeoutMinutes", "0"),
            ("ClientToolsDirectory", "/opt/tools")));

        Assert.Equal(ConnectionTransport.Socket, settings.Transport);
        Assert.Equal(TlsMode.VerifyFull, settings.TlsMode);
        Assert.Equal(ConsistencyMode.LockTables, settings.Consistency);
        Assert.True(settings.BackupGlobals);
        Assert.True(settings.TrialLoad);
        Assert.Equal(DefinerHandling.Keep, settings.RestoreDefiners);
        Assert.Equal(RestoredEventState.Keep, settings.RestoredEvents);
        Assert.Null(settings.RunTimeout);
        Assert.Equal("/opt/tools", settings.ClientToolsDirectory);
    }

    [Theory]
    [InlineData("TlsMode", "sometimes")]
    [InlineData("Consistency", "eventual")]
    [InlineData("Transport", "socket")]
    [InlineData("TlsMode", "verify-ca")]
    [InlineData("RunTimeoutMinutes", "-1")]
    public void RefusesInvalidSettings(string key, string value)
    {
        var error = Assert.Throws<EngineOperationException>(() => MySqlSettings.From(Profile((key, value))));

        Assert.Equal(EngineErrorCodes.InvalidSetting, error.Code);
    }

    [Fact]
    public void RoundTripsThroughTheProfile()
    {
        var profile = new ServerProfile { Id = "db" };
        var original = new MySqlSettings { TlsMode = TlsMode.VerifyCa, TlsCaPath = "/ca.pem", Consistency = ConsistencyMode.LockTables, BackupGlobals = true, ClientToolsDirectory = "/t" };

        original.ApplyTo(profile, EngineFlavor.MariaDb);
        var read = MySqlSettings.From(profile);

        Assert.Equal(MariaDbEngine.EngineId, profile.Engine);
        Assert.Equal(original.ToDictionary(), read.ToDictionary());
    }
}

public sealed class ConnectionFactoryTests
{
    private static ServerProfile Profile(string engine = MySqlEngine.EngineId) => new()
    {
        Id = "shop",
        Engine = engine,
        Connection = new ConnectionOptions { Host = "db.example", Port = 3307, UserName = "backup", ConnectTimeoutSeconds = 9 },
    };

    [Fact]
    public void BuildsTheConnectionWithThePasswordFromTheVault()
    {
        var secrets = new InMemorySecretStore();
        secrets.SetString("db-password-shop", "pw'1");
        var profile = Profile();
        profile.EngineSettings[MySqlSettings.TlsModeKey] = "required";

        var builder = new MySqlConnectionFactory(secrets).Describe(profile, database: "shop");

        Assert.Equal("db.example", builder.Server);
        Assert.Equal(3307u, builder.Port);
        Assert.Equal("backup", builder.UserID);
        Assert.Equal("pw'1", builder.Password);
        Assert.Equal(MySqlSslMode.Required, builder.SslMode);
        Assert.Equal(9u, builder.ConnectionTimeout);
        Assert.Equal("shop", builder.Database);
        Assert.False(builder.PersistSecurityInfo);
    }

    [Fact]
    public void UsesUnixSocketsAndNamedPipes()
    {
        var socket = Profile();
        socket.EngineSettings[MySqlSettings.TransportKey] = "socket";
        socket.EngineSettings[MySqlSettings.SocketPathKey] = "/run/mysqld/mysqld.sock";
        var pipe = Profile();
        pipe.EngineSettings[MySqlSettings.TransportKey] = "pipe";
        pipe.EngineSettings[MySqlSettings.SocketPathKey] = "MYSQL";
        var credential = TransientCredential.WithPassword("admin", "x");
        var factory = new MySqlConnectionFactory();

        Assert.Equal(MySqlConnectionProtocol.UnixSocket, factory.Describe(socket, credential).ConnectionProtocol);
        Assert.Equal("/run/mysqld/mysqld.sock", factory.Describe(socket, credential).Server);
        Assert.Equal(MySqlConnectionProtocol.NamedPipe, factory.Describe(pipe, credential).ConnectionProtocol);
        Assert.Equal("MYSQL", factory.Describe(pipe, credential).PipeName);
    }

    [Fact]
    public void AMissingSecretOrStoreIsATypedError()
    {
        Assert.Equal(EngineErrorCodes.PasswordUnavailable, Assert.Throws<EngineOperationException>(() => new MySqlConnectionFactory().Describe(Profile())).Code);
        Assert.Equal(EngineErrorCodes.PasswordUnavailable, Assert.Throws<EngineOperationException>(() => new MySqlConnectionFactory(new InMemorySecretStore()).Describe(Profile())).Code);
    }

    [Fact]
    public void IntegratedAuthenticationIsRefusedWithTheEnginesCode()
    {
        var error = Assert.Throws<EngineOperationException>(() => new MySqlConnectionFactory().Describe(Profile(MariaDbEngine.EngineId), TransientCredential.Integrated()));

        Assert.Equal("mariadb.integrated-authentication-unsupported", error.Code);
    }

    [Theory]
    [InlineData(TlsMode.None, MySqlSslMode.None)]
    [InlineData(TlsMode.Preferred, MySqlSslMode.Preferred)]
    [InlineData(TlsMode.VerifyCa, MySqlSslMode.VerifyCA)]
    [InlineData(TlsMode.VerifyFull, MySqlSslMode.VerifyFull)]
    public void MapsTlsModes(TlsMode mode, MySqlSslMode expected)
    {
        Assert.Equal(expected, MySqlConnectionFactory.SslModeOf(mode));
    }

    [Fact]
    public void RecognizesManagedServicesByTheirVariables()
    {
        Assert.Equal("Amazon Aurora", MySqlCatalog.ManagedServiceOf(new Dictionary<string, string> { ["aurora_version"] = "3.05" }));
        Assert.Equal("Amazon RDS", MySqlCatalog.ManagedServiceOf(new Dictionary<string, string> { ["basedir"] = "/rdsdbbin/mysql-8.0.35/" }));
        Assert.Equal("Google Cloud SQL", MySqlCatalog.ManagedServiceOf(new Dictionary<string, string> { ["cloudsql_iam_authentication"] = "OFF" }));
        Assert.Equal("Azure Database", MySqlCatalog.ManagedServiceOf(new Dictionary<string, string> { ["azure_server_name"] = "x" }));
        Assert.Null(MySqlCatalog.ManagedServiceOf(new Dictionary<string, string> { ["basedir"] = "/usr/" }));
    }
}

public sealed class AccountsDumpTests
{
    private static readonly AccountStatements[] _accounts =
    [
        new(new AccountEntry("reporting", null, AccountKind.Role), "CREATE ROLE IF NOT EXISTS `reporting`", ["GRANT SELECT ON `shop`.* TO `reporting`"], []),
        new(
            new AccountEntry("app\u00e7", "10.0.%", AccountKind.User),
            "CREATE USER IF NOT EXISTS `app\u00e7`@`10.0.%` IDENTIFIED BY PASSWORD '*AB'",
            ["GRANT USAGE ON *.* TO `app\u00e7`@`10.0.%`", "GRANT `reporting` TO `app\u00e7`@`10.0.%`"],
            ["SET DEFAULT ROLE `reporting` FOR `app\u00e7`@`10.0.%`"]),
    ];

    [Fact]
    public void WritesAndReadsTheSameAccounts()
    {
        var text = AccountsDump.Write(MariaDbEngine.EngineId, "MariaDB 13.1.2", _accounts, new DateTimeOffset(2026, 12, 1, 1, 2, 3, TimeSpan.Zero));

        var document = AccountsDump.Parse(text);

        Assert.True(document.Completed);
        Assert.Equal(MariaDbEngine.EngineId, document.EngineId);
        Assert.Equal(2, document.Accounts.Count);
        Assert.Equal(_accounts[0].Account, document.Accounts[0].Account);
        Assert.Equal(_accounts[1].Account, document.Accounts[1].Account);
        Assert.Equal(_accounts[1].Create, document.Accounts[1].Create);
        Assert.Equal(_accounts[1].Grants, document.Accounts[1].Grants);
        Assert.Equal(_accounts[1].Defaults, document.Accounts[1].Defaults);
        Assert.StartsWith(AccountsDump.Header, text, StringComparison.Ordinal);
        Assert.True(AccountsDump.LooksLikeAccountsDump(System.Text.Encoding.UTF8.GetBytes(text)));
        Assert.Contains("app\u00e7@10.0.%", document.Accounts[1].Account.Display, StringComparison.Ordinal);
    }

    [Fact]
    public void ATruncatedAccountsDumpIsNotComplete()
    {
        var text = AccountsDump.Write(MySqlEngine.EngineId, "MySQL", _accounts, DateTimeOffset.UnixEpoch);

        Assert.False(AccountsDump.Parse(text[..text.IndexOf(AccountsDump.CompletionMarker, StringComparison.Ordinal)]).Completed);
        Assert.Throws<FormatException>(() => AccountsDump.Parse("-- MySQL dump\n"));
    }

    [Theory]
    [InlineData("CREATE USER `a`@`%` IDENTIFIED WITH 'caching_sha2_password' AS 0x24", "CREATE USER IF NOT EXISTS `a`@`%` IDENTIFIED WITH 'caching_sha2_password' AS 0x24")]
    [InlineData("CREATE USER IF NOT EXISTS `a`@`%`", "CREATE USER IF NOT EXISTS `a`@`%`")]
    [InlineData("CREATE ROLE `r`", "CREATE ROLE IF NOT EXISTS `r`")]
    public void CreateStatementsBecomeIdempotent(string statement, string expected)
    {
        Assert.Equal(expected, AccountsDump.AddIfNotExists(statement));
    }

    [Fact]
    public void StatementsAreKeptOnOneLine()
    {
        Assert.Equal("CREATE USER `a`@`%` ATTRIBUTE '{\"x\":  1}'", AccountsDump.SingleLine("CREATE USER `a`@`%` ATTRIBUTE '{\"x\":\r\n 1}'"));
    }

    [Fact]
    public async Task RecognizesAnAccountsDumpOnDisk()
    {
        using var temp = new TempDirectory();
        var accounts = Path.Combine(temp.Path, "a.sql");
        var dump = Path.Combine(temp.Path, "d.sql");
        await File.WriteAllTextAsync(accounts, AccountsDump.Write(MySqlEngine.EngineId, "MySQL", _accounts, DateTimeOffset.UnixEpoch), TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(dump, "-- MySQL dump\n", TestContext.Current.CancellationToken);

        Assert.True(await MySqlBackupService.IsAccountsDumpAsync(accounts, TestContext.Current.CancellationToken));
        Assert.False(await MySqlBackupService.IsAccountsDumpAsync(dump, TestContext.Current.CancellationToken));
    }
}
