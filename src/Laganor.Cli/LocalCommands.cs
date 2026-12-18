using System.Collections;
using System.Globalization;
using System.Text.Json.Nodes;
using Laganor.Core;
using Laganor.Core.Configuration;
using Laganor.Core.Identity;
using Laganor.Core.Platform;
using Laganor.Core.Secrets;
using Laganor.Engines.MySql;
using Laganor.Engines.PostgreSql;
using Laganor.Persistence;
using Laganor.Persistence.Audit;
using Laganor.Persistence.Identity;
using Laganor.Persistence.Initialization;
using Laganor.Platform;
using Laganor.Secrets.Aws;
using Laganor.Secrets.Azure;
using Laganor.Secrets.Google;
using Laganor.Secrets.HashiCorp;
using Laganor.Storage.AzureBlob;
using Laganor.Storage.FileSystem;
using Laganor.Storage.S3;
using Microsoft.Extensions.DependencyInjection;

namespace Laganor.Cli;

internal sealed class LocalDataDirectory : IAsyncDisposable
{
    private readonly ServiceProvider _provider;

    private LocalDataDirectory(ServiceProvider provider, AppPaths paths)
    {
        _provider = provider;
        Paths = paths;
    }

    public AppPaths Paths { get; }

    public T Get<T>()
        where T : notnull
        => _provider.GetRequiredService<T>();

    public static async Task<LocalDataDirectory> OpenAsync(IDictionary environment, CancellationToken cancellationToken)
    {
        IReadOnlyDictionary<string, string?> file;
        IReadOnlyDictionary<string, string?> variables;
        try
        {
            variables = BootstrapConfiguration.ReadEnvironment(environment);
            var home = variables.GetValueOrDefault(BootstrapConfiguration.HomeKey);
            file = BootstrapConfiguration.ReadFile(AppPaths.FromHome(home).BootstrapConfigurationPath);
        }
        catch (BootstrapConfigurationException ex)
        {
            throw new CliFailure(ExitCodes.Usage, TextKeys.ErrorBootstrap, [ex.Code], ex);
        }

        var settings = new Dictionary<string, string?>(file, StringComparer.OrdinalIgnoreCase);
        foreach (var (key, value) in variables)
        {
            settings[key] = value;
        }

        var paths = AppPaths.FromHome(settings.GetValueOrDefault(BootstrapConfiguration.HomeKey));
        if (!Directory.Exists(paths.PrivateDirectory))
        {
            throw new CliFailure(ExitCodes.DataDirectoryUnavailable, TextKeys.ErrorDataDirectoryMissing, [paths.RootDirectory]);
        }

        var services = new ServiceCollection();
        services.AddSingleton(paths);
        services.AddLogging();
        services.AddLaganorCore();
        services.AddLaganorPlatform();
        services.AddLaganorPersistence();
        services.AddLaganorFileSystemStorage();
        services.AddLaganorAzureBlobStorage();
        services.AddLaganorS3Storage();
        services.AddLaganorPostgreSqlEngine();
        services.AddLaganorMySqlEngines();
        services.AddSingleton<IBootstrapValues>(new BootstrapValues(key => settings.GetValueOrDefault(key)));
        services.AddLaganorAwsSecrets();
        services.AddLaganorAzureSecrets();
        services.AddLaganorHashiCorpSecrets();
        services.AddLaganorGoogleSecrets();
        services.Configure<SecretVaultOptions>(options => Apply(settings, options));
        services.Configure<PersistenceOptions>(options => Apply(settings, options));
        services.AddSingleton<IPasswordHasher, Pbkdf2PasswordHasher>();
        services.AddSingleton<SetupTokenFile>();
        var provider = services.BuildServiceProvider();
        var local = new LocalDataDirectory(provider, paths);
        try
        {
            await local.VerifyAsync(cancellationToken).ConfigureAwait(false);
            return local;
        }
        catch
        {
            await local.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    public ValueTask DisposeAsync() => _provider.DisposeAsync();

    private async Task VerifyAsync(CancellationToken cancellationToken)
    {
        try
        {
            Get<DataDirectoryLayout>().RequireTrustedOwner();
            var vault = Get<ISecretVault>().GetStatus();
            if (vault.ErrorCode is { } code)
            {
                throw new CliFailure(ExitCodes.DataDirectoryUnavailable, TextKeys.ErrorVault, [code]);
            }

            if (!vault.Exists)
            {
                throw new CliFailure(ExitCodes.DataDirectoryUnavailable, TextKeys.ErrorDataDirectoryMissing, [Paths.RootDirectory]);
            }

            var database = await Get<IDatabaseInitializer>().GetStatusAsync(cancellationToken).ConfigureAwait(false);
            if (!database.IsCurrent)
            {
                throw new CliFailure(ExitCodes.DataDirectoryUnavailable, TextKeys.ErrorDatabaseNotCurrent);
            }
        }
        catch (DataDirectoryException ex)
        {
            throw new CliFailure(ExitCodes.DataDirectoryUnavailable, TextKeys.ErrorDataDirectoryAccess, [Paths.PrivateDirectory], ex);
        }
        catch (SecretVaultException ex)
        {
            throw new CliFailure(ExitCodes.DataDirectoryUnavailable, TextKeys.ErrorVault, [ex.Code], ex);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
            throw new CliFailure(ExitCodes.DataDirectoryUnavailable, TextKeys.ErrorDataDirectoryAccess, [Paths.PrivateDirectory], ex);
        }
        catch (PersistenceException ex)
        {
            throw new CliFailure(ExitCodes.DataDirectoryUnavailable, TextKeys.ErrorDatabaseNotCurrent, innerException: ex);
        }
    }

    private static void Apply(Dictionary<string, string?> settings, SecretVaultOptions options)
    {
        if (settings.GetValueOrDefault("Secrets:Protector") is { Length: > 0 } protector)
        {
            options.Protector = protector.Trim();
        }

        if (settings.GetValueOrDefault("Secrets:KeyFile") is { Length: > 0 } keyFile)
        {
            options.KeyFile = keyFile.Trim();
        }

        if (BootstrapConfiguration.ParseDuration("Secrets:LockTimeout", settings.GetValueOrDefault("Secrets:LockTimeout")) is { } timeout)
        {
            options.LockTimeout = timeout;
        }

        if (settings.GetValueOrDefault("Secrets:KeyCacheMinutes") is { Length: > 0 } cache)
        {
            options.KeyCacheMinutes = BootstrapConfiguration.ParseMinutes("Secrets:KeyCacheMinutes", cache, SecretVaultOptions.MaxKeyCacheMinutes);
        }

        options.PrivateDirectoryAccounts =
        [
            .. settings
                .Where(p => p.Key.StartsWith("Secrets:PrivateDirectoryAccounts:", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(p.Value))
                .OrderBy(p => int.TryParse(p.Key[(p.Key.LastIndexOf(':') + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out var i) ? i : int.MaxValue)
                .Select(p => p.Value!.Trim()),
        ];
    }

    private static void Apply(Dictionary<string, string?> settings, PersistenceOptions options)
    {
        if (settings.GetValueOrDefault("Persistence:DatabasePath") is { Length: > 0 } path)
        {
            options.DatabasePath = Path.GetFullPath(path.Trim());
        }

        if (BootstrapConfiguration.ParseDuration("Persistence:BusyTimeout", settings.GetValueOrDefault("Persistence:BusyTimeout")) is { } busy)
        {
            options.BusyTimeout = busy;
        }
    }
}

internal static class PrepareServiceCommand
{
    public const string Name = "prepare-service";
    public const string AccountOption = "--account";
    public const string PortOption = "--port";

    private static readonly string[] _valueOptions = [AccountOption, PortOption];

    public static int Run(IReadOnlyList<string> arguments, CliContext context)
    {
        var options = OptionParser.Parse(arguments, position: 2, _valueOptions, []);
        var account = options.Value(AccountOption)?.Trim();
        var port = PortOf(options.Value(PortOption));
        AppPaths paths;
        IReadOnlyDictionary<string, string?> variables;
        try
        {
            variables = BootstrapConfiguration.ReadEnvironment(context.Environment);
            paths = AppPaths.FromHome(variables.GetValueOrDefault(BootstrapConfiguration.HomeKey));
        }
        catch (BootstrapConfigurationException ex)
        {
            throw new CliFailure(ExitCodes.Usage, TextKeys.ErrorBootstrap, [ex.Code], ex);
        }

        var services = new ServiceCollection();
        services.AddSingleton(paths);
        services.AddLogging();
        services.AddLaganorCore();
        services.AddLaganorPlatform();
        using var provider = services.BuildServiceProvider();
        string[] principals = string.IsNullOrEmpty(account) ? [] : [account];
        bool? portWritten = null;
        try
        {
            var layout = provider.GetRequiredService<DataDirectoryLayout>();
            layout.Prepare(principals);
            if (port is { } chosen)
            {
                portWritten = WritePort(paths, variables, provider.GetRequiredService<IDataDirectoryHardening>(), chosen);
            }

            layout.PrepareConsoleAddress(ConsoleAddressFile.LocalUrl(port ?? NetworkConfigurationFile.DefaultPort), overwrite: portWritten == true, principals);
        }
        catch (DataDirectoryException ex)
        {
            throw new CliFailure(ExitCodes.DataDirectoryUnavailable, TextKeys.ErrorDataDirectoryPrepare, [ex.Message], ex);
        }
        catch (BootstrapConfigurationException ex)
        {
            throw new CliFailure(ExitCodes.Usage, TextKeys.ErrorBootstrap, [ex.Code], ex);
        }

        context.Out.WriteLine(string.IsNullOrEmpty(account)
            ? context.Text.Format(TextKeys.PrepareServiceDone, paths.RootDirectory)
            : context.Text.Format(TextKeys.PrepareServiceDoneForAccount, paths.RootDirectory, account));
        if (port is { } shown)
        {
            context.Out.WriteLine(portWritten == false
                ? context.Text.Format(TextKeys.PrepareServicePortKept, shown)
                : context.Text.Format(TextKeys.PrepareServicePort, shown, ConsoleAddressFile.LocalUrl(shown)));
        }

        return ExitCodes.Success;
    }

    private static int? PortOf(string? text)
    {
        if (text is null)
        {
            return null;
        }

        return int.TryParse(text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var port) && port is >= 1 and <= 65535
            ? port
            : throw OptionParser.Usage(TextKeys.ErrorPortInvalid, text);
    }

    private static bool WritePort(AppPaths paths, IReadOnlyDictionary<string, string?> variables, IDataDirectoryHardening hardening, int port)
    {
        var file = NetworkConfigurationFile.Read(paths);
        if (NetworkConfigurationFile.SetsListen(variables)
            || NetworkConfigurationFile.SetsListen(BootstrapConfiguration.ReadFile(paths.BootstrapConfigurationPath))
            || NetworkConfigurationFile.SetsListen(file.Values))
        {
            return false;
        }

        if (port != NetworkConfigurationFile.DefaultPort)
        {
            var values = new Dictionary<string, string?>(file.Values, StringComparer.OrdinalIgnoreCase)
            {
                [NetworkConfigurationFile.ListenKey + ":0"] = "localhost:" + port.ToString(CultureInfo.InvariantCulture),
            };
            NetworkConfigurationFile.Write(paths, hardening, values, file.Version + 1);
        }

        return true;
    }
}

internal static class SetupTokenCommand
{
    public const string Name = "setup-token";
    public const string RegenerateOption = "--regenerate";
    public const string RegeneratedAction = "setup.token-regenerated";

    private static readonly string[] _flagOptions = [RegenerateOption];

    public static async Task<int> RunAsync(IReadOnlyList<string> arguments, CliContext context, CancellationToken cancellationToken)
    {
        var options = OptionParser.Parse(arguments, position: 2, [], _flagOptions);
        var local = await LocalDataDirectory.OpenAsync(context.Environment, cancellationToken).ConfigureAwait(false);
        await using (local.ConfigureAwait(false))
        {
            if (await local.Get<IUserStore>().AnyEnabledAdministratorAsync(cancellationToken).ConfigureAwait(false))
            {
                throw new CliFailure(ExitCodes.SetupCompleted, TextKeys.ErrorSetupCompleted);
            }

            var tokens = local.Get<SetupTokenFile>();
            string token;
            if (options.Flags.Contains(RegenerateOption))
            {
                token = tokens.Regenerate();
                await local.Get<IAuditLog>().AppendAsync(
                        new AuditEntry
                        {
                            Action = RegeneratedAction,
                            Actor = LocalActor(),
                            Outcome = AuditOutcome.Success,
                            Detail = new JsonObject { ["via"] = "cli" },
                        },
                        cancellationToken)
                    .ConfigureAwait(false);
                context.Error.WriteLine(context.Text[TextKeys.SetupTokenRegenerated]);
            }
            else
            {
                token = tokens.ReadOrCreate();
            }

            context.Out.WriteLine(context.Text.Format(TextKeys.SetupTokenShown, token));
            return ExitCodes.Success;
        }
    }

    public static AuditActor LocalActor() => new(null, $"local:{Environment.UserName}");
}

internal static class ResetPasswordCommand
{
    public const string Name = "reset-password";
    public const string UserOption = "--user";
    public const string ResetAction = "user.password-reset";

    private static readonly string[] _valueOptions = [UserOption];

    public static async Task<int> RunAsync(IReadOnlyList<string> arguments, CliContext context, CancellationToken cancellationToken)
    {
        var options = OptionParser.Parse(arguments, position: 2, _valueOptions, []);
        var userName = options.Required(UserOption);
        var local = await LocalDataDirectory.OpenAsync(context.Environment, cancellationToken).ConfigureAwait(false);
        await using (local.ConfigureAwait(false))
        {
            var users = local.Get<IUserStore>();
            var credential = await users.FindCredentialByNameAsync(userName, cancellationToken).ConfigureAwait(false)
                ?? throw new CliFailure(ExitCodes.UserNotFound, TextKeys.ErrorUserNotFound);
            if (credential.User.SignsInWithSso)
            {
                throw new CliFailure(ExitCodes.PasswordRejected, TextKeys.ErrorUserSignsInWithSso);
            }

            var user = credential.User;

            var password = context.Passphrases.Read(context.Text[TextKeys.NewPasswordPrompt]);
            var confirmation = context.Passphrases.Read(context.Text[TextKeys.ConfirmPasswordPrompt]);
            if (!string.Equals(password, confirmation, StringComparison.Ordinal))
            {
                throw new CliFailure(ExitCodes.PasswordRejected, TextKeys.ErrorPasswordMismatch);
            }

            var minimum = local.Get<Microsoft.Extensions.Options.IOptionsMonitor<Laganor.Core.Configuration.LaganorOptions>>().CurrentValue.Security.MinimumPasswordLength;
            if (PasswordPolicy.Check(password, user.UserName, minimum) is { } rule)
            {
                throw new CliFailure(ExitCodes.PasswordRejected, TextKeys.ErrorPasswordRejected, [context.Text[RuleText(rule)]]);
            }

            var hash = local.Get<IPasswordHasher>().Hash(password);
            await users.SetPasswordAsync(user.Id, hash, null, cancellationToken).ConfigureAwait(false);
            var revoked = await local.Get<ISessionStore>().DeleteForUserAsync(user.Id, null, cancellationToken).ConfigureAwait(false);
            await local.Get<IAuditLog>().AppendAsync(
                    new AuditEntry
                    {
                        Action = ResetAction,
                        Actor = SetupTokenCommand.LocalActor(),
                        TargetType = "user",
                        TargetId = user.Id,
                        Outcome = AuditOutcome.Success,
                        Detail = new JsonObject { ["via"] = "cli", ["sessionsRevoked"] = revoked },
                    },
                    cancellationToken)
                .ConfigureAwait(false);
            context.Out.WriteLine(context.Text.Format(TextKeys.PasswordReset, user.UserName));
            return ExitCodes.Success;
        }
    }

    private static string RuleText(string code) => code switch
    {
        IdentityCodes.PasswordRequired => TextKeys.PasswordRuleRequired,
        IdentityCodes.PasswordTooShort => TextKeys.PasswordRuleTooShort,
        IdentityCodes.PasswordTooLong => TextKeys.PasswordRuleTooLong,
        IdentityCodes.PasswordMatchesUserName => TextKeys.PasswordRuleMatchesUserName,
        IdentityCodes.PasswordCompromised => TextKeys.PasswordRuleCompromised,
        _ => TextKeys.PasswordRuleInvalidCharacters,
    };
}
