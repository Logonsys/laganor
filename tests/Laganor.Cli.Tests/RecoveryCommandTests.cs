using Laganor.Core;
using Laganor.Core.Identity;
using Laganor.Core.Platform;
using Laganor.Core.Secrets;
using Laganor.Persistence;
using Laganor.Persistence.Audit;
using Laganor.Persistence.Identity;
using Laganor.Persistence.Initialization;
using Laganor.Platform;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Laganor.Cli.Tests;

public sealed class RecoveryCommandTests : IAsyncLifetime
{
    private readonly string _home = Path.Combine(Path.GetTempPath(), "laganor-tests", Guid.NewGuid().ToString("N"));
    private ServiceProvider? _provider;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private IReadOnlyDictionary<string, string> Environment => new Dictionary<string, string>
    {
        ["LAGANOR_HOME"] = _home,
        ["LAGANOR_SECRETS__PROTECTOR"] = "keyfile",
    };

    private ServiceProvider Provider => _provider ?? throw new InvalidOperationException("Not initialised.");

    public async ValueTask InitializeAsync()
    {
        var services = new ServiceCollection();
        services.AddSingleton(new AppPaths(_home));
        services.AddLaganorCore();
        services.AddLaganorPlatform();
        services.AddLaganorPersistence();
        services.Configure<SecretVaultOptions>(o => o.Protector = VaultProtectorIds.KeyFile);
        _provider = services.BuildServiceProvider();
        _provider.GetRequiredService<DataDirectoryLayout>().EnsurePrivateDirectory();
        _provider.GetRequiredService<ISecretVault>().Initialize();
        await _provider.GetRequiredService<IDatabaseInitializer>().InitializeAsync(Ct);
    }

    public async ValueTask DisposeAsync()
    {
        if (_provider is not null)
        {
            await _provider.DisposeAsync();
        }

        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_home))
        {
            Directory.Delete(_home, recursive: true);
        }
    }

    [Fact]
    public async Task SsoDisableSwitchesSingleSignOnOffSoPasswordsWorkAgainAndAudits()
    {
        var settings = Provider.GetRequiredService<Persistence.Settings.ISettingsRepository>();
        var section = Persistence.Settings.SettingsSections.Sso;
        var current = await settings.GetAsync(section, Ct);
        var value = section.Clone(current.Value);
        value.Enabled = true;
        value.DisplayName = "Contoso";
        value.Issuer = "https:" + "/" + "/login.contoso.example/realms/corp";
        value.ClientId = "laganor";
        value.PasswordSignIn = Core.Configuration.SsoPasswordSignIn.Nobody;
        value.RoleMappings = [new Core.Configuration.SsoRoleMapping("admins", UserRole.Administrator)];
        await settings.UpdateAsync(section, value, current.Version, Ct);

        var result = await Cli.RunAsync(["local", "sso", "disable"], environment: Environment, cancellationToken: Ct);
        var again = await Cli.RunAsync(["local", "sso", "disable"], language: "tr", environment: Environment, cancellationToken: Ct);

        Assert.Equal(0, result.ExitCode);
        Assert.Contains("Restart the Laganor service", result.Output, StringComparison.Ordinal);
        Assert.Contains("zaten kapal\u0131", again.Output, StringComparison.Ordinal);
        var stored = (await settings.GetAsync(section, Ct)).Value;
        Assert.False(stored.Enabled);
        Assert.Equal("https:" + "/" + "/login.contoso.example/realms/corp", stored.Issuer);
        Assert.True(stored.PasswordAllowedFor(UserRole.Viewer));
        var record = Assert.Single((await Provider.GetRequiredService<IAuditLog>().QueryAsync(new AuditQuery { Action = "settings.updated" }, Ct)).Items, r => r.TargetId == "sso");
        Assert.StartsWith("local:", record.Actor.Name, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ResetSecondFactorRemovesTheSecretTheRecoveryCodesAndAudits()
    {
        var user = await Provider.GetRequiredService<IUserStore>().CreateFirstAdministratorAsync(new NewUser("admin", null, UserRole.Administrator), new Pbkdf2PasswordHasher().Hash("some-password-123"), Ct);
        var secrets = Provider.GetRequiredService<ISecretStore>();
        secrets.SetBytes(SecondFactorSecrets.Active(user.Id), Totp.NewSecret());
        var codes = RecoveryCodes.Generate();
        await Provider.GetRequiredService<ISecondFactorStore>().EnableAsync(user.Id, 1, [.. codes.Select(c => RecoveryCodes.Hash(c)!)], Ct);

        var result = await Cli.RunAsync(["local", "reset-second-factor", "--user", "Admin"], cancellationToken: Ct, environment: Environment);
        var again = await Cli.RunAsync(["local", "reset-second-factor", "--user", "admin"], language: "tr", cancellationToken: Ct, environment: Environment);
        var unknown = await Cli.RunAsync(["local", "reset-second-factor", "--user", "nobody"], cancellationToken: Ct, environment: Environment);

        Assert.Equal(0, result.ExitCode);
        Assert.Contains("The authenticator app of admin was removed", result.Output, StringComparison.Ordinal);
        Assert.Equal(0, again.ExitCode);
        Assert.Contains("do\u011frulama uygulamas\u0131 yok", again.Output, StringComparison.Ordinal);
        Assert.Equal(14, unknown.ExitCode);
        Assert.False(secrets.Exists(SecondFactorSecrets.Active(user.Id)));
        var state = await Provider.GetRequiredService<ISecondFactorStore>().GetAsync(user.Id, Ct);
        Assert.False(state.Enabled);
        Assert.Equal(0, state.RecoveryCodesRemaining);
        var records = (await Provider.GetRequiredService<IAuditLog>().QueryAsync(new AuditQuery { Action = "auth.second-factor-reset" }, Ct)).Items;
        Assert.Equal(2, records.Count);
        Assert.All(records, r => Assert.StartsWith("local:", r.Actor.Name, StringComparison.Ordinal));
        Assert.All(records, r => Assert.Equal(user.Id, r.TargetId));
    }

    [Fact]
    public async Task NetworkShowPrintsTheStoredSettingsAndResetRemovesThem()
    {
        var path = Path.Combine(_home, "private", "network.json");
        var empty = await Cli.RunAsync(["local", "network", "show"], cancellationToken: Ct, environment: Environment);
        var nothing = await Cli.RunAsync(["local", "network", "reset"], cancellationToken: Ct, environment: Environment);
        await File.WriteAllTextAsync(path, """{ "Version": 2, "Server": { "Listen": [ "0.0.0.0:9443" ], "Tls": { "Mode": "self-signed" } } }""", Ct);

        var shown = await Cli.RunAsync(["local", "network", "show"], cancellationToken: Ct, environment: Environment);
        var reset = await Cli.RunAsync(["local", "network", "reset"], language: "tr", cancellationToken: Ct, environment: Environment);
        var unknown = await Cli.RunAsync(["local", "network", "explode"], cancellationToken: Ct, environment: Environment);
        var help = await Cli.RunAsync(["local", "network", "--help"], cancellationToken: Ct);

        Assert.Equal(0, empty.ExitCode);
        Assert.Contains("has not stored network settings", empty.Output, StringComparison.Ordinal);
        Assert.Equal(0, nothing.ExitCode);
        Assert.Equal(0, shown.ExitCode);
        Assert.Contains("Server:Listen:0 = 0.0.0.0:9443", shown.Output, StringComparison.Ordinal);
        Assert.Contains("Server:Tls:Mode = self-signed", shown.Output, StringComparison.Ordinal);
        Assert.Equal(0, reset.ExitCode);
        Assert.Contains("yeniden ba\u015flat\u0131n", reset.Output, StringComparison.Ordinal);
        Assert.False(File.Exists(path));
        Assert.Equal(2, unknown.ExitCode);
        Assert.Contains("laganor local network reset", help.Output, StringComparison.Ordinal);
        var record = Assert.Single((await Provider.GetRequiredService<IAuditLog>().QueryAsync(new AuditQuery { Action = "server.network-reset" }, Ct)).Items);
        Assert.StartsWith("local:", record.Actor.Name, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ResetPasswordRefusesALeakedPassword()
    {
        var users = Provider.GetRequiredService<IUserStore>();
        var original = new Pbkdf2PasswordHasher().Hash("original-password-1");
        var user = await users.CreateFirstAdministratorAsync(new NewUser("admin", null, UserRole.Administrator), original, Ct);

        var leaked = await Cli.RunAsync(["local", "reset-password", "--user", "admin"], standardInput: "password1234\npassword1234\n", cancellationToken: Ct, environment: Environment);

        Assert.Equal(15, leaked.ExitCode);
        Assert.Contains("known leaked passwords", leaked.Error, StringComparison.Ordinal);
        Assert.Equal(original, (await users.GetCredentialAsync(user.Id, Ct))!.PasswordHash);
    }
}
