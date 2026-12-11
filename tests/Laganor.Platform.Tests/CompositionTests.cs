using Laganor.Core;
using Laganor.Core.Backup;
using Laganor.Core.Configuration;
using Laganor.Core.Crypto;
using Laganor.Core.Engines;
using Laganor.Core.History;
using Laganor.Core.Platform;
using Laganor.Core.Secrets;
using Laganor.Engines.SqlServer;
using Laganor.Persistence;
using Laganor.Persistence.Audit;
using Laganor.Persistence.Configuration;
using Laganor.Persistence.History;
using Laganor.Persistence.Initialization;
using Laganor.Persistence.Profiles;
using Laganor.Platform.Secrets;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace Laganor.Platform.Tests;

public sealed class CompositionTests : IDisposable
{
    private readonly TempDirectory _temp = new();

    public void Dispose() => _temp.Dispose();

    [Fact]
    public async Task CorePlatformAndTheSqlServerEngineResolveTogether()
    {
        var ct = TestContext.Current.CancellationToken;
        var services = new ServiceCollection();
        services.AddSingleton(new AppPaths(Path.Combine(_temp.Path, "data")));
        services.AddSingleton<IEnvironmentVariables>(new FakeEnvironment());
        services.AddSingleton(typeof(ILogger<>), typeof(NullLogger<>));
        services.AddLaganorCore().AddLaganorPlatform().AddLaganorSqlServerEngine();
        await using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });

        var protectorIds = provider.GetServices<IVaultKeyProtector>().Select(p => p.Id).ToList();
        var store = provider.GetRequiredService<ISecretStore>();
        var vault = provider.GetRequiredService<ISecretVault>();
        var keyring = provider.GetRequiredService<IKeyring>();
        var encryptor = provider.GetRequiredService<IBackupEncryptor>();
        var engine = provider.GetRequiredService<IDatabaseEngineRegistry>().Resolve(SqlServerEngine.EngineId);
        var connections = provider.GetRequiredService<SqlConnectionFactory>();

        Assert.IsType<Laganor.Core.Secrets.External.ReferencingSecretStore>(store);
        Assert.Same(provider.GetRequiredService<VaultSecretStore>(), vault);
        Assert.Same(store, provider.GetRequiredService<Laganor.Core.Secrets.External.IExternalSecretReferences>());
        Assert.Contains("env", protectorIds);
        Assert.Contains("systemd", protectorIds);
        Assert.Contains("keyfile", protectorIds);
        Assert.Equal(protectorIds.Contains("dpapi") ? "dpapi" : "keyfile", vault.ProtectorId);
        Assert.Equal(SqlServerEngine.EngineId, engine.Id);
        Assert.IsType<KeyFileVaultKeyProtector>(provider.GetServices<IVaultKeyProtector>().Single(p => p.Id == "keyfile"));

        var key = keyring.CreateFirstKey();
        var plain = new byte[200_000];
        Random.Shared.NextBytes(plain);
        using var encrypted = new MemoryStream();
        await encryptor.EncryptAsync(new MemoryStream(plain), encrypted, ct);
        encrypted.Position = 0;
        using var decrypted = new MemoryStream();
        await encryptor.DecryptAsync(encrypted, decrypted, ct);
        Assert.Equal(plain, decrypted.ToArray());

        var server = new ServerProfile
        {
            Id = "main",
            Engine = SqlServerEngine.EngineId,
            Connection = new ConnectionOptions { Host = "db.example", UserName = "backup" },
        };
        new SqlServerSettings { IntegratedSecurity = false }.ApplyTo(server);
        Assert.Throws<EngineOperationException>(() => connections.Describe(server));
        store.SetString(server.DefaultPasswordSecretName, "pw-from-vault");
        Assert.Equal("backup", connections.Describe(server).UserId);

        var status = vault.GetStatus();
        Assert.Equal(2, status.SecretCount);
        Assert.True(status.Hardening.IsHardened);
        Assert.Equal(key.Id, Assert.Single(keyring.List()).Id);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PersistenceComposesWithCorePlatformAndTheSqlServerEngine(bool persistenceLast)
    {
        var ct = TestContext.Current.CancellationToken;
        var paths = new AppPaths(Path.Combine(_temp.Path, "home"));
        var services = new ServiceCollection();
        services.AddSingleton(paths);
        services.AddSingleton<IEnvironmentVariables>(new FakeEnvironment());
        services.AddSingleton(typeof(ILogger<>), typeof(NullLogger<>));
        if (persistenceLast)
        {
            services.AddLaganorCore().AddLaganorPlatform().AddLaganorSqlServerEngine().AddLaganorPersistence();
        }
        else
        {
            services.AddLaganorPersistence().AddLaganorCore().AddLaganorPlatform().AddLaganorSqlServerEngine();
        }

        await using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        var layout = provider.GetRequiredService<DataDirectoryLayout>();
        layout.Prepare();
        var initialized = await provider.GetRequiredService<IDatabaseInitializer>().InitializeAsync(ct);

        var profile = new ServerProfile
        {
            Id = "main",
            Name = "Main",
            Engine = SqlServerEngine.EngineId,
            Connection = new ConnectionOptions { Host = "db.example", UserName = "backup", PasswordSecretName = "db-password-main" },
        };
        new SqlServerSettings { IntegratedSecurity = false }.ApplyTo(profile);
        await provider.GetRequiredService<IServerProfileRepository>().CreateAsync(profile, ct);
        var monitor = provider.GetRequiredService<IOptionsMonitor<LaganorOptions>>();
        var audit = provider.GetRequiredService<IAuditLog>();
        await audit.AppendAsync(new AuditEntry { Action = "core.server-profile-created", TargetType = "server-profile", TargetId = "main" }, ct);
        await provider.GetRequiredService<IRunHistory>().AppendAsync(
            new BackupRunReport(DateTimeOffset.UnixEpoch.AddYears(56), []) { ServerId = "main", EngineId = SqlServerEngine.EngineId },
            ct);

        Assert.Equal(paths.DatabasePath, initialized.DatabasePath);
        Assert.IsType<DatabaseOptionsMonitor>(monitor);
        Assert.Equal(SqlServerEngine.EngineId, provider.GetRequiredService<IDatabaseEngineRegistry>().Resolve(Assert.Single(monitor.CurrentValue.Servers)).Id);
        Assert.IsType<DatabaseRunHistory>(provider.GetRequiredService<IRunHistory>());
        Assert.True((await audit.VerifyAsync(ct)).IsIntact);
        Assert.Contains(AuditLog.ChainKeySecretName, provider.GetRequiredService<ISecretStore>().Names());
        var report = layout.Check();
        Assert.True(report.Private.IsHardened, string.Join(", ", report.Private.Findings.Select(f => f.Code)));
        Assert.True(report.Staging.Writable);
        Assert.Single((await provider.GetRequiredService<IRunHistoryStore>().QueryAsync(new RunHistoryQuery(), ct)).Items);
    }

    [Fact]
    public void DesignTimeEntityFrameworkToolingIsNotPartOfTheRuntimeOutput()
    {
        var dependencies = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Laganor.Platform.Tests.deps.json"));

        Assert.Contains("Microsoft.EntityFrameworkCore.Sqlite", dependencies, StringComparison.Ordinal);
        Assert.DoesNotContain("Microsoft.EntityFrameworkCore.Design", dependencies, StringComparison.Ordinal);
        Assert.False(File.Exists(Path.Combine(AppContext.BaseDirectory, "Microsoft.EntityFrameworkCore.Design.dll")));
    }
}
