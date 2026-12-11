using System.Text.Json.Nodes;
using Laganor.Core.Configuration;
using Laganor.Core.Identity;
using Laganor.Core.Secrets;
using Laganor.Persistence.Audit;
using Laganor.Persistence.Identity;

namespace Laganor.Cli;

internal static class ResetSecondFactorCommand
{
    public const string Name = "reset-second-factor";
    public const string UserOption = "--user";
    public const string ResetAction = "auth.second-factor-reset";

    private static readonly string[] _valueOptions = [UserOption];

    public static async Task<int> RunAsync(IReadOnlyList<string> arguments, CliContext context, CancellationToken cancellationToken)
    {
        var options = OptionParser.Parse(arguments, position: 2, _valueOptions, []);
        var userName = options.Required(UserOption);
        var local = await LocalDataDirectory.OpenAsync(context.Environment, cancellationToken).ConfigureAwait(false);
        await using (local.ConfigureAwait(false))
        {
            var credential = await local.Get<IUserStore>().FindCredentialByNameAsync(userName, cancellationToken).ConfigureAwait(false)
                ?? throw new CliFailure(ExitCodes.UserNotFound, TextKeys.ErrorUserNotFound);
            var user = credential.User;
            var wasEnabled = user.SecondFactorEnabled;
            await local.Get<ISecondFactorStore>().DisableAsync(user.Id, null, cancellationToken).ConfigureAwait(false);
            var secrets = local.Get<ISecretStore>();
            secrets.Delete(SecondFactorSecrets.Active(user.Id));
            secrets.Delete(SecondFactorSecrets.Pending(user.Id));
            await local.Get<IAuditLog>().AppendAsync(
                    new AuditEntry
                    {
                        Action = ResetAction,
                        Actor = SetupTokenCommand.LocalActor(),
                        TargetType = "user",
                        TargetId = user.Id,
                        Outcome = AuditOutcome.Success,
                        Detail = new JsonObject { ["via"] = "cli", ["wasEnabled"] = wasEnabled },
                    },
                    cancellationToken)
                .ConfigureAwait(false);
            context.Out.WriteLine(context.Text.Format(wasEnabled ? TextKeys.SecondFactorReset : TextKeys.SecondFactorNotEnabled, user.UserName));
            return ExitCodes.Success;
        }
    }
}

internal static class NetworkCommand
{
    public const string Name = "network";
    public const string ShowCommand = "show";
    public const string ResetCommand = "reset";
    public const string ResetAction = "server.network-reset";

    public static async Task<int> RunAsync(IReadOnlyList<string> arguments, CliContext context, CancellationToken cancellationToken)
    {
        if (arguments.Count == 0 || arguments[0] is not (ShowCommand or ResetCommand))
        {
            throw OptionParser.Usage(TextKeys.ErrorUnknownCommand);
        }

        OptionParser.Parse([.. arguments.Skip(1)], position: 3, [], []);
        var local = await LocalDataDirectory.OpenAsync(context.Environment, cancellationToken).ConfigureAwait(false);
        await using (local.ConfigureAwait(false))
        {
            var path = local.Paths.NetworkConfigurationPath;
            IReadOnlyDictionary<string, string?> values;
            try
            {
                values = BootstrapConfiguration.ReadNetworkFile(path);
            }
            catch (BootstrapConfigurationException ex) when (arguments[0] == ShowCommand)
            {
                throw new CliFailure(ExitCodes.Usage, TextKeys.ErrorBootstrap, [ex.Code], ex);
            }
            catch (BootstrapConfigurationException)
            {
                values = new Dictionary<string, string?> { ["invalid"] = "invalid" };
            }

            if (arguments[0] == ShowCommand)
            {
                if (!File.Exists(path))
                {
                    context.Out.WriteLine(context.Text.Format(TextKeys.NetworkShowEmpty, path));
                    return ExitCodes.Success;
                }

                context.Out.WriteLine(context.Text.Format(TextKeys.NetworkShowHeader, path));
                foreach (var (key, value) in values.Where(p => p.Value is not null).OrderBy(p => p.Key, StringComparer.Ordinal))
                {
                    context.Out.WriteLine(context.Text.Format(TextKeys.NetworkShowLine, key, value));
                }

                return ExitCodes.Success;
            }

            if (!File.Exists(path))
            {
                context.Out.WriteLine(context.Text.Format(TextKeys.NetworkResetNothing, path));
                return ExitCodes.Success;
            }

            File.Delete(path);
            await local.Get<IAuditLog>().AppendAsync(
                    new AuditEntry
                    {
                        Action = ResetAction,
                        Actor = SetupTokenCommand.LocalActor(),
                        TargetType = "server",
                        TargetId = "network",
                        Outcome = AuditOutcome.Success,
                        Detail = new JsonObject { ["via"] = "cli", ["keys"] = values.Count(p => p.Value is not null) },
                    },
                    cancellationToken)
                .ConfigureAwait(false);
            context.Out.WriteLine(context.Text.Format(TextKeys.NetworkReset, path));
            return ExitCodes.Success;
        }
    }
}

internal static class SsoLocalCommand
{
    public const string Name = "sso";
    public const string DisableAction = "disable";

    public static async Task<int> RunAsync(IReadOnlyList<string> arguments, CliContext context, CancellationToken cancellationToken)
    {
        if (arguments is not [DisableAction])
        {
            throw OptionParser.Usage(TextKeys.ErrorUnknownCommand);
        }

        var local = await LocalDataDirectory.OpenAsync(context.Environment, cancellationToken).ConfigureAwait(false);
        await using (local.ConfigureAwait(false))
        {
            var settings = local.Get<Persistence.Settings.ISettingsRepository>();
            var current = await settings.GetAsync(Persistence.Settings.SettingsSections.Sso, cancellationToken).ConfigureAwait(false);
            if (!current.Value.Enabled)
            {
                context.Out.WriteLine(context.Text[TextKeys.SsoAlreadyOff]);
                return ExitCodes.Success;
            }

            var value = Persistence.Settings.SettingsSections.Sso.Clone(current.Value);
            value.Enabled = false;
            var updated = await settings.UpdateAsync(Persistence.Settings.SettingsSections.Sso, value, current.Version, cancellationToken).ConfigureAwait(false);
            await local.Get<IAuditLog>().AppendAsync(
                    new AuditEntry
                    {
                        Action = "settings.updated",
                        Actor = SetupTokenCommand.LocalActor(),
                        TargetType = "settings",
                        TargetId = Persistence.Settings.SettingsSections.Sso.Name,
                        Outcome = AuditOutcome.Success,
                        Detail = new JsonObject { ["via"] = "cli", ["version"] = updated.Version, ["changes"] = new JsonArray(JsonValue.Create("enabled")) },
                    },
                    cancellationToken)
                .ConfigureAwait(false);
            context.Out.WriteLine(context.Text[TextKeys.SsoDisabled]);
            return ExitCodes.Success;
        }
    }
}
