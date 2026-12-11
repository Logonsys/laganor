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

public sealed class LocalCommandTests : IAsyncLifetime
{
    private const string NewPassword = "recovered-password-42";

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
        services.AddSingleton<SetupTokenFile>();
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
    public async Task SetupTokenShowsTheStoredTokenAndRegeneratesItOnRequest()
    {
        var existing = Provider.GetRequiredService<SetupTokenFile>().ReadOrCreate();

        var shown = await Cli.RunAsync(["local", "setup-token"], cancellationToken: Ct, environment: Environment);
        var regenerated = await Cli.RunAsync(["local", "setup-token", "--regenerate"], cancellationToken: Ct, environment: Environment);
        var current = Provider.GetRequiredService<SetupTokenFile>().Read();

        Assert.Equal(0, shown.ExitCode);
        Assert.Contains(existing, shown.Output, StringComparison.Ordinal);
        Assert.Equal(0, regenerated.ExitCode);
        Assert.NotNull(current);
        Assert.NotEqual(existing, current);
        Assert.Contains(current, regenerated.Output, StringComparison.Ordinal);
        Assert.Contains("previous one no longer works", regenerated.Error, StringComparison.Ordinal);
        var audit = await Provider.GetRequiredService<IAuditLog>().QueryAsync(new AuditQuery(), Ct);
        var record = Assert.Single(audit.Items);
        Assert.Equal("setup.token-regenerated", record.Action);
        Assert.StartsWith("local:", record.Actor.Name, StringComparison.Ordinal);
        Assert.DoesNotContain(current, record.Detail ?? "", StringComparison.Ordinal);
    }

    [Fact]
    public async Task SetupTokenCreatesATokenWhenNoneExistsYet()
    {
        var result = await Cli.RunAsync(["local", "setup-token"], cancellationToken: Ct, environment: Environment);

        Assert.Equal(0, result.ExitCode);
        var token = Provider.GetRequiredService<SetupTokenFile>().Read();
        Assert.NotNull(token);
        Assert.Contains(token, result.Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SetupTokenFailsOnceAnAdministratorExists()
    {
        await Provider.GetRequiredService<IUserStore>().CreateFirstAdministratorAsync(new NewUser("admin", null, UserRole.Administrator), new Pbkdf2PasswordHasher().Hash("x"), Ct);

        var english = await Cli.RunAsync(["local", "setup-token"], cancellationToken: Ct, environment: Environment);
        var turkish = await Cli.RunAsync(["local", "setup-token"], language: "tr", cancellationToken: Ct, environment: Environment);

        Assert.Equal(13, english.ExitCode);
        Assert.Contains("Setup has already been completed", english.Error, StringComparison.Ordinal);
        Assert.Equal(13, turkish.ExitCode);
        Assert.Contains("Kurulum zaten tamamland\u0131", turkish.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ADataDirectoryThatWasNeverInitialisedIsReported()
    {
        var missing = new Dictionary<string, string>
        {
            ["LAGANOR_HOME"] = Path.Combine(_home, "nowhere"),
            ["LAGANOR_SECRETS__PROTECTOR"] = "keyfile",
        };

        var result = await Cli.RunAsync(["local", "setup-token"], cancellationToken: Ct, environment: missing);

        Assert.Equal(12, result.ExitCode);
        Assert.Contains("has not been initialized", result.Error, StringComparison.Ordinal);
        Assert.False(Directory.Exists(Path.Combine(_home, "nowhere")));
    }

    [Fact]
    public async Task ResetPasswordSetsANewPasswordUnlocksAndSignsTheUserOutEverywhere()
    {
        var users = Provider.GetRequiredService<IUserStore>();
        var hasher = new Pbkdf2PasswordHasher();
        var user = await users.CreateFirstAdministratorAsync(new NewUser("admin", null, UserRole.Administrator), hasher.Hash("forgotten-password-1"), Ct);
        for (var i = 0; i < 5; i++)
        {
            await users.RecordSignInFailureAsync(user.Id, Ct);
        }

        await Provider.GetRequiredService<ISessionStore>().CreateAsync(user.Id, SecureTokens.Hash(SecureTokens.NewToken()), null, null, Ct);

        var result = await Cli.RunAsync(["local", "reset-password", "--user", "ADMIN"], standardInput: $"{NewPassword}\n{NewPassword}\n", cancellationToken: Ct, environment: Environment);

        Assert.Equal(0, result.ExitCode);
        Assert.Contains("The password of admin was reset", result.Output, StringComparison.Ordinal);
        Assert.DoesNotContain(NewPassword, result.All, StringComparison.Ordinal);
        var credential = await users.GetCredentialAsync(user.Id, Ct);
        Assert.Equal(PasswordVerification.Succeeded, new Pbkdf2PasswordHasher().Verify(NewPassword, credential!.PasswordHash));
        Assert.Null(credential.User.LockoutUntilUtc);
        Assert.Equal(0, credential.User.FailedSignInCount);
        Assert.Empty(await Provider.GetRequiredService<ISessionStore>().ListForUserAsync(user.Id, Ct));
        var record = Assert.Single((await Provider.GetRequiredService<IAuditLog>().QueryAsync(new AuditQuery { Action = "user.password-reset" }, Ct)).Items);
        Assert.Equal(user.Id, record.TargetId);
        Assert.StartsWith("local:", record.Actor.Name, StringComparison.Ordinal);
        Assert.DoesNotContain(NewPassword, record.Detail ?? "", StringComparison.Ordinal);
    }

    [Fact]
    public async Task ResetPasswordRejectsMismatchesWeakPasswordsUnknownUsersAndCommandLinePasswords()
    {
        var users = Provider.GetRequiredService<IUserStore>();
        var original = new Pbkdf2PasswordHasher().Hash("original-password-1");
        var user = await users.CreateFirstAdministratorAsync(new NewUser("admin", null, UserRole.Administrator), original, Ct);

        var mismatch = await Cli.RunAsync(["local", "reset-password", "--user", "admin"], standardInput: $"{NewPassword}\nsomething-else-entirely\n", cancellationToken: Ct, environment: Environment);
        var weak = await Cli.RunAsync(["local", "reset-password", "--user", "admin"], standardInput: "short\nshort\n", cancellationToken: Ct, environment: Environment);
        var weakTurkish = await Cli.RunAsync(["local", "reset-password", "--user", "admin"], language: "tr", standardInput: "admin\nadmin\n", cancellationToken: Ct, environment: Environment);
        var unknown = await Cli.RunAsync(["local", "reset-password", "--user", "nobody"], standardInput: $"{NewPassword}\n{NewPassword}\n", cancellationToken: Ct, environment: Environment);
        var onCommandLine = await Cli.RunAsync(["local", "reset-password", "--user", "admin", "--password", NewPassword], cancellationToken: Ct, environment: Environment);

        Assert.Equal(15, mismatch.ExitCode);
        Assert.Contains("do not match", mismatch.Error, StringComparison.Ordinal);
        Assert.Equal(15, weak.ExitCode);
        Assert.Contains("at least 12 characters", weak.Error, StringComparison.Ordinal);
        Assert.Equal(15, weakTurkish.ExitCode);
        Assert.Contains("en az 12 karakter", weakTurkish.Error, StringComparison.Ordinal);
        Assert.Equal(14, unknown.ExitCode);
        Assert.Equal(2, onCommandLine.ExitCode);
        Assert.DoesNotContain(NewPassword, onCommandLine.All, StringComparison.Ordinal);
        Assert.Equal(original, (await users.GetCredentialAsync(user.Id, Ct))!.PasswordHash);
    }

    [Fact]
    public async Task HelpForTheLocalCommandsIsAvailableInBothLanguages()
    {
        var setup = await Cli.RunAsync(["local", "setup-token", "--help"], cancellationToken: Ct);
        var reset = await Cli.RunAsync(["local", "reset-password", "--help"], language: "tr", cancellationToken: Ct);

        Assert.Equal(0, setup.ExitCode);
        Assert.Contains("laganor local setup-token [--regenerate]", setup.Output, StringComparison.Ordinal);
        Assert.Equal(0, reset.ExitCode);
        Assert.Contains("laganor local reset-password --user <ad>", reset.Output, StringComparison.Ordinal);
        Assert.Contains("15   yeni parola kabul edilmedi", reset.Output, StringComparison.Ordinal);
    }
}
