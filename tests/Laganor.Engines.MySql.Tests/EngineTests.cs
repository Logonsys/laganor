using System.Globalization;
using System.Reflection;
using Laganor.Core.Catalog;
using Laganor.Core.Configuration;
using Laganor.Core.Engines;
using Laganor.Core.Secrets;
using Laganor.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Laganor.Engines.MySql.Tests;

public sealed class EngineTests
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

    [Fact]
    public void RegistersTwoEnginesThatTheRegistryAccepts()
    {
        using var provider = Build();

        var registry = provider.GetRequiredService<IDatabaseEngineRegistry>();

        Assert.IsType<MySqlEngine>(registry.Resolve("mysql"));
        Assert.IsType<MariaDbEngine>(registry.Resolve("mariadb"));
        Assert.Contains(".sql", registry.ArtifactExtensions);
    }

    [Fact]
    public void RegisteringTwiceAddsEachEngineOnce()
    {
        var services = new ServiceCollection().AddLaganorMySqlEngines().AddLaganorMySqlEngines();

        Assert.Equal(2, services.Count(d => d.ServiceType == typeof(IDatabaseEngine)));
        Assert.All(
            services.Where(d => d.ServiceType != typeof(IDatabaseEngine)),
            d => Assert.Equal(ServiceLifetime.Singleton, d.Lifetime));
    }

    [Fact]
    public void EveryConstructorDependencyIsRegisteredOrOptional()
    {
        var services = new ServiceCollection();
        services.AddSingleton<ILoggerFactory>(NullLoggerFactory.Instance);
        services.AddLaganorCore().AddLaganorMySqlEngines();

        foreach (var descriptor in services.Where(d => d.ImplementationType?.Namespace == typeof(MySqlEngine).Namespace))
        {
            var constructor = descriptor.ImplementationType!.GetConstructors(BindingFlags.Public | BindingFlags.Instance)
                .OrderByDescending(c => c.GetParameters().Length)
                .First();
            foreach (var parameter in constructor.GetParameters())
            {
                Assert.True(
                    parameter.HasDefaultValue || services.Any(d => d.ServiceType == parameter.ParameterType
                                                                   || (parameter.ParameterType.IsGenericType && d.ServiceType == parameter.ParameterType.GetGenericTypeDefinition())),
                    $"{descriptor.ImplementationType.Name} needs an unregistered {parameter.ParameterType.Name}.");
            }
        }
    }

    [Fact]
    public void CapabilitiesAreHonest()
    {
        using var provider = Build();
        var engine = provider.GetServices<IDatabaseEngine>().OfType<MySqlEngine>().Single();

        Assert.Equal(
            [new BackupMethod(BackupKind.Full, BackupUnit.Database, ".sql"), new BackupMethod(BackupKind.Full, BackupUnit.Globals, ".sql"), new BackupMethod(BackupKind.Log, BackupUnit.Database, ".binlog.tar")],
            engine.Capabilities.BackupMethods);
        Assert.False(engine.Capabilities.RequiresSharedStaging);
        Assert.True(engine.Capabilities.SupportsNativeVerify);
        Assert.True(engine.Capabilities.SupportsProvisioning);
        Assert.False(engine.Capabilities.Supports(BackupKind.Differential, BackupUnit.Database));
        Assert.False(engine.Capabilities.Supports(BackupKind.Log, BackupUnit.Instance));
        Assert.NotNull(engine.Provisioner);
        Assert.Equal("mysql.differential-not-supported", engine.Capabilities.UnsupportedReason(BackupKind.Differential));
        Assert.True(engine.Capabilities.Supports(BackupKind.Log, BackupUnit.Database));
        Assert.Null(engine.Capabilities.UnsupportedReason(BackupKind.Log));
        var mariaDb = provider.GetServices<IDatabaseEngine>().OfType<MariaDbEngine>().Single();
        Assert.True(mariaDb.Capabilities.Supports(BackupKind.Log, BackupUnit.Database));
        Assert.NotNull(((IDatabaseEngine)engine).Chain);
        Assert.True(engine.Capabilities.Restore!.PointInTime);
    }

    [Fact]
    public async Task BackupRefusesMethodsItDoesNotHave()
    {
        using var provider = Build();
        var engine = provider.GetServices<IDatabaseEngine>().OfType<MariaDbEngine>().Single();
        using var temp = new TempDirectory();

        var error = await Assert.ThrowsAsync<EngineOperationException>(() => engine.Backup.BackupAsync(
            new BackupRequest
            {
                Server = new ServerProfile { Id = "x", Engine = "mariadb" },
                Database = "shop",
                Method = new BackupMethod(BackupKind.Differential, BackupUnit.Database, ".sql"),
                Staging = new Core.Staging.StagingPathMap(temp.Path),
                FileName = "shop.sql",
            },
            cancellationToken: TestContext.Current.CancellationToken));

        Assert.Equal(EngineErrorCodes.CapabilityNotSupported, error.Code);
    }

    [Fact]
    public async Task RestoringAnAccountsArtifactAsASchemaIsRefused()
    {
        using var provider = Build();
        var engine = provider.GetServices<IDatabaseEngine>().OfType<MySqlEngine>().Single();
        using var temp = new TempDirectory();
        var path = Path.Combine(temp.Path, "a.sql");
        await File.WriteAllTextAsync(path, AccountsDump.Write("mysql", "MySQL", [], DateTimeOffset.UnixEpoch), TestContext.Current.CancellationToken);

        var error = await Assert.ThrowsAsync<EngineOperationException>(() => engine.Backup.RestoreAsNewDatabaseAsync(
            new StagedArtifact(new ServerProfile { Id = "x", Engine = "mysql" }, new Core.Staging.StagingPathMap(temp.Path), path),
            "copy",
            cancellationToken: TestContext.Current.CancellationToken));

        Assert.Equal("mysql.globals-restore-is-separate", error.Code);
        await engine.Backup.VerifyAsync(new StagedArtifact(new ServerProfile { Id = "x" }, new Core.Staging.StagingPathMap(temp.Path), path), TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task VerifyFindsTruncatedAndForeignFiles()
    {
        using var provider = Build();
        var engine = provider.GetServices<IDatabaseEngine>().OfType<MySqlEngine>().Single();
        using var temp = new TempDirectory();
        var truncated = Path.Combine(temp.Path, "t.sql");
        var foreign = Path.Combine(temp.Path, "f.sql");
        await File.WriteAllTextAsync(truncated, "-- MySQL dump 10.13\nINSERT INTO `t` VALUES (1);\n", TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(foreign, "hello\n", TestContext.Current.CancellationToken);
        var server = new ServerProfile { Id = "x", Engine = "mysql" };

        var incomplete = await Assert.ThrowsAsync<EngineOperationException>(() => engine.Backup.VerifyAsync(new StagedArtifact(server, new Core.Staging.StagingPathMap(temp.Path), truncated), TestContext.Current.CancellationToken));
        var notADump = await Assert.ThrowsAsync<EngineOperationException>(() => engine.Backup.VerifyAsync(new StagedArtifact(server, new Core.Staging.StagingPathMap(temp.Path), foreign), TestContext.Current.CancellationToken));

        Assert.Equal("mysql.dump-incomplete", incomplete.Code);
        Assert.Equal("mysql.dump-not-recognized", notADump.Code);
    }
}

public sealed class ProvisionerTests
{
    private static MySqlProvisioner Provisioner(EngineFlavor flavor)
        => new(flavor, new MySqlCatalog(flavor, new MySqlConnectionFactory()), NullLogger.Instance);

    [Fact]
    public void MySqlAccountGetsSchemaPrivilegesAndOnlyTheGlobalOnesItUses()
    {
        var plan = Provisioner(EngineFlavor.MySql).Plan("laganor", "%", new ServerVersion(8, 4, 13), new MySqlSettings(), ["shop_eu", ArtifactNames.GlobalsUnitName], escapeWildcards: true);

        Assert.Equal("`laganor`@`%`", plan.Account);
        Assert.Equal(
            ["GRANT RELOAD, REPLICATION CLIENT ON *.* TO `laganor`@`%`", "GRANT SHOW_ROUTINE ON *.* TO `laganor`@`%`"],
            plan.GlobalGrants);
        var (schema, statement) = Assert.Single(plan.SchemaGrants);
        Assert.Equal("shop_eu", schema);
        Assert.Equal("GRANT SELECT, SHOW VIEW, TRIGGER, EVENT, LOCK TABLES ON `shop\\_eu`.* TO `laganor`@`%`", statement);
    }

    [Fact]
    public void MariaDbAccountUsesBinlogMonitorAndTheRoutinePrivilegeOfItsVersion()
    {
        var old = Provisioner(EngineFlavor.MariaDb).Plan("b", "10.%", new ServerVersion(10, 6, 28), new MySqlSettings(), [], escapeWildcards: true);
        var current = Provisioner(EngineFlavor.MariaDb).Plan("b", "10.%", new ServerVersion(13, 1, 2), new MySqlSettings { BackupGlobals = true, TrialLoad = true }, [], escapeWildcards: true);

        Assert.Equal(["GRANT BINLOG MONITOR ON *.* TO `b`@`10.%`", "GRANT SELECT ON `mysql`.`proc` TO `b`@`10.%`"], old.GlobalGrants);
        Assert.Contains("GRANT SHOW CREATE ROUTINE ON *.* TO `b`@`10.%`", current.GlobalGrants);
        Assert.Contains("GRANT SELECT ON `mysql`.* TO `b`@`10.%`", current.GlobalGrants);
        Assert.Contains("GRANT ALL PRIVILEGES ON `laganor\\_verify\\_%`.* TO `b`@`10.%`", current.GlobalGrants);
    }

    [Theory]
    [InlineData("backup", "backup", "%")]
    [InlineData("backup@10.0.0.%", "backup", "10.0.0.%")]
    [InlineData("we@rd@localhost", "we@rd", "localhost")]
    public void ParsesAccountNames(string login, string user, string host)
    {
        Assert.Equal((user, host), Provisioner(EngineFlavor.MySql).ParseAccount(login));
    }

    [Theory]
    [InlineData("")]
    [InlineData("a-very-long-user-name-of-forty-characters")]
    [InlineData("user@")]
    public void RefusesInvalidAccountNames(string login)
    {
        Assert.Equal("mysql.invalid-name", Assert.Throws<EngineOperationException>(() => Provisioner(EngineFlavor.MySql).ParseAccount(login)).Code);
    }

    [Fact]
    public async Task RefusesIntegratedAccountsAndMissingPasswordsBeforeConnecting()
    {
        var provisioner = Provisioner(EngineFlavor.MySql);
        var admin = TransientCredential.WithPassword("root", "x");
        var server = new ServerProfile { Id = "x", Engine = "mysql" };

        var integrated = await Assert.ThrowsAsync<EngineOperationException>(() => provisioner.EnsureBackupLoginAsync(server, admin, new BackupLoginRequest("b", true, null), [], TestContext.Current.CancellationToken));
        var noPassword = await Assert.ThrowsAsync<EngineOperationException>(() => provisioner.EnsureBackupLoginAsync(server, admin, new BackupLoginRequest("b", false, ""), [], TestContext.Current.CancellationToken));

        Assert.Equal("mysql.integrated-authentication-unsupported", integrated.Code);
        Assert.Equal(EngineErrorCodes.ProvisioningPasswordRequired, noPassword.Code);
    }

    [Theory]
    [InlineData("a_b%c\\d", true, "a\\_b\\%c\\\\d")]
    [InlineData("a_b", false, "a_b")]
    public void EscapesWildcardsInGrantedSchemaNames(string schema, bool escape, string expected)
    {
        Assert.Equal(expected, MySqlProvisioner.EscapeGrantPattern(schema, escape));
    }
}

public sealed class TextTests
{
    private static readonly CultureInfo _english = CultureInfo.GetCultureInfo("en");
    private static readonly CultureInfo _turkish = CultureInfo.GetCultureInfo("tr");

    private static IEnumerable<string> Names(Type type)
        => type.GetFields(BindingFlags.Public | BindingFlags.Static).Where(f => f.IsLiteral).Select(f => (string)f.GetRawConstantValue()!);

    public static TheoryData<string> AllCodes()
    {
        var data = new TheoryData<string>();
        foreach (var name in Names(typeof(MySqlFindingNames)).Concat(Names(typeof(MySqlErrorNames))).Distinct())
        {
            data.Add(name);
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(AllCodes))]
    public void EveryCodeHasEnglishAndTurkishText(string name)
    {
        foreach (var code in new[] { EngineFlavor.MySql.Code(name), EngineFlavor.MariaDb.Code(name) })
        {
            var english = MySqlText.Describe(code, _english);
            var turkish = MySqlText.Describe(code, _turkish);
            Assert.False(string.IsNullOrWhiteSpace(english), code);
            Assert.False(string.IsNullOrWhiteSpace(turkish), code);
            Assert.NotEqual(english, turkish);
        }
    }

    [Theory]
    [MemberData(nameof(AllCodes))]
    public void EveryErrorAndProblemFindingHasAFixInBothLanguages(string name)
    {
        var informational = new[]
        {
            MySqlFindingNames.TlsOn, MySqlFindingNames.ProductMatches, MySqlFindingNames.VersionSupported, MySqlFindingNames.ToolOk,
            MySqlFindingNames.AllTransactional, MySqlFindingNames.NonTransactionalTablesLocked, MySqlFindingNames.PrivilegesSufficient,
            MySqlFindingNames.PacketOk, MySqlFindingNames.NotReplica, MySqlFindingNames.ReplicaUnknown, MySqlFindingNames.BinaryLogOff,
            MySqlFindingNames.BinaryLogPositionExact, MySqlFindingNames.BinaryLogPositionDisabled, MySqlFindingNames.RoutinesVisible,
            MySqlFindingNames.AccountsReadable, MySqlFindingNames.ManagedServiceDetected, MySqlFindingNames.LogBackupReady,
        };
        if (informational.Contains(name))
        {
            return;
        }

        var code = EngineFlavor.MySql.Code(name);
        Assert.False(string.IsNullOrWhiteSpace(MySqlText.Fix(code, _english)), code);
        Assert.False(string.IsNullOrWhiteSpace(MySqlText.Fix(code, _turkish)), code);
    }

    [Theory]
    [InlineData("core.connection-failed")]
    [InlineData("core.scope-empty")]
    [InlineData("core.staging-not-writable")]
    [InlineData("core.disk-space-insufficient")]
    [InlineData("core.database-list-failed")]
    public void CoreProblemsThePreflightReportsHaveEngineSpecificFixes(string code)
    {
        Assert.NotNull(MySqlText.Fix(code, _english));
        Assert.NotNull(MySqlText.Fix(code, _turkish));
    }

    [Fact]
    public void KeysDropTheEngineNamespaceOnly()
    {
        Assert.Equal("tool-not-found", MySqlText.KeyOf("mysql.tool-not-found"));
        Assert.Equal("tool-not-found", MySqlText.KeyOf("mariadb.tool-not-found"));
        Assert.Equal("core.scope-empty", MySqlText.KeyOf("core.scope-empty"));
    }
}
