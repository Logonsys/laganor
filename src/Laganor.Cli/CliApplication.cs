using System.Globalization;
using Laganor.Cli.Remote;
using Laganor.Core;

namespace Laganor.Cli;

internal sealed class CliApplication
{
    public const string LanguageOption = "--lang";
    public const string LanguageVariable = "LAGANOR_LANG";
    public const string VersionOption = "--version";
    public const string LocalCommandName = "local";

    private static readonly CultureInfo _english = CultureInfo.GetCultureInfo("en");
    private static readonly CultureInfo _turkish = CultureInfo.GetCultureInfo("tr");

    private readonly TextWriter _out;
    private readonly TextWriter _error;
    private readonly IPassphraseReader _passphrases;
    private readonly Func<string, string?> _environment;

    public CliApplication(TextWriter output, TextWriter error, IPassphraseReader passphrases, Func<string, string?> environment)
    {
        _out = output;
        _error = error;
        _passphrases = passphrases;
        _environment = environment;
    }

    public System.Collections.IDictionary? Variables { get; init; }

    public TextReader? Input { get; init; }

    public HttpMessageHandler? Handler { get; init; }

    public IServiceProvider? Platform { get; init; }

    public async Task<int> RunAsync(IReadOnlyList<string> arguments, CancellationToken cancellationToken)
    {
        var text = new Text(CultureInfo.CurrentUICulture);
        string? command = null;
        try
        {
            var remaining = ExtractLanguage(arguments, out var culture);
            text = new Text(culture);
            command = remaining.Count > 0 && IsCommand(remaining[0]) ? remaining[0] : null;
            return await DispatchAsync(remaining, new CliContext(_out, _error, text, _passphrases, Variables ?? Environment.GetEnvironmentVariables()) { Input = Input, Handler = Handler, Platform = Platform }, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (CliFailure failure)
        {
            _error.WriteLine(text.Format(failure.TextKey, [.. failure.Arguments]));
            if (failure.ExitCode == ExitCodes.Usage && command is not null)
            {
                _error.WriteLine(text.Format(TextKeys.HelpHint, command));
            }

            return failure.ExitCode;
        }
        catch (OperationCanceledException)
        {
            _error.WriteLine(text[TextKeys.ErrorInterrupted]);
            return ExitCodes.Interrupted;
        }
        catch (Exception ex)
        {
            _error.WriteLine(text.Format(TextKeys.ErrorUnexpected, ex.GetType().Name));
            return ExitCodes.Unexpected;
        }
    }

    private static async Task<int> DispatchAsync(List<string> arguments, CliContext context, CancellationToken cancellationToken)
    {
        switch (arguments)
        {
            case []:
            case [OptionParser.HelpOption]:
            case [OptionParser.ShortHelpOption]:
                context.Out.WriteLine(context.Text[TextKeys.Usage]);
                return ExitCodes.Success;
            case [VersionOption]:
                context.Out.WriteLine(context.Text.Format(TextKeys.VersionLine, ProductInfo.Name, ProductInfo.Version));
                return ExitCodes.Success;
        }

        var command = arguments[0];
        var rest = arguments.Skip(1).ToList();
        switch (command)
        {
            case DecryptCommand.Name when OptionParser.IsHelp(rest):
                WriteHelp(context, TextKeys.DecryptHelp);
                return ExitCodes.Success;
            case DecryptCommand.Name:
                return await DecryptCommand.RunAsync(rest, context, cancellationToken).ConfigureAwait(false);
            case InspectCommand.Name when OptionParser.IsHelp(rest):
                WriteHelp(context, TextKeys.InspectHelp);
                return ExitCodes.Success;
            case InspectCommand.Name:
                return await InspectCommand.RunAsync(rest, context, cancellationToken).ConfigureAwait(false);
            case LoginCommand.Name when OptionParser.IsHelp(rest):
                WriteHelp(context, TextKeys.LoginHelp);
                return ExitCodes.Success;
            case LoginCommand.Name:
                return await LoginCommand.RunAsync(rest, context, cancellationToken).ConfigureAwait(false);
            case LogoutCommand.Name when OptionParser.IsHelp(rest):
                WriteHelp(context, TextKeys.LogoutHelp);
                return ExitCodes.Success;
            case LogoutCommand.Name:
                return await LogoutCommand.RunAsync(rest, context, cancellationToken).ConfigureAwait(false);
            case StatusCommand.Name when OptionParser.IsHelp(rest):
                WriteHelp(context, TextKeys.StatusHelp);
                return ExitCodes.Success;
            case StatusCommand.Name:
                return await StatusCommand.RunAsync(rest, context, cancellationToken).ConfigureAwait(false);
            case ProfilesCommand.Name when OptionParser.IsHelp(rest):
                WriteHelp(context, TextKeys.ProfilesHelp);
                return ExitCodes.Success;
            case ProfilesCommand.Name:
                return ProfilesCommand.Run(rest, context);
            case var name when CliOperations.Group(name) is { } group:
                return await DispatchGroupAsync(group, rest, context, cancellationToken).ConfigureAwait(false);
            case LocalCommandName when OptionParser.IsHelp(rest) || rest.Count == 0:
                WriteHelp(context, TextKeys.LocalHelp);
                return ExitCodes.Success;
            case LocalCommandName:
                return await DispatchLocalAsync(rest, context, cancellationToken).ConfigureAwait(false);
        }

        if (command.StartsWith(OptionParser.OptionPrefix, StringComparison.Ordinal))
        {
            var name = OptionParser.OptionName(command);
            OptionParser.RejectSecretOption(name);
            throw OptionParser.Usage(TextKeys.ErrorUnknownOption, name);
        }

        throw OptionParser.Usage(TextKeys.ErrorUnknownCommand);
    }

    private static async Task<int> DispatchGroupAsync(CliOperationGroup group, List<string> arguments, CliContext context, CancellationToken cancellationToken)
    {
        if (arguments.Count == 0 || OptionParser.IsHelp(arguments))
        {
            RemoteHelp.Group(group, context);
            return ExitCodes.Success;
        }

        var command = CliOperations.Find(group.Name, arguments[0]) ?? throw OptionParser.Usage(TextKeys.ErrorUnknownAction, arguments[0], group.Name);
        var rest = arguments.Skip(1).ToList();
        if (rest.Contains(OptionParser.HelpOption, StringComparer.Ordinal) || rest.Contains(OptionParser.ShortHelpOption, StringComparer.Ordinal))
        {
            RemoteHelp.Command(command, context);
            return ExitCodes.Success;
        }

        return await ApiCommand.RunAsync(command, rest, context, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<int> DispatchLocalAsync(List<string> arguments, CliContext context, CancellationToken cancellationToken)
    {
        var command = arguments[0];
        var rest = arguments.Skip(1).ToList();
        switch (command)
        {
            case SsoLocalCommand.Name when OptionParser.IsHelp(rest) || (rest.Count > 1 && OptionParser.IsHelp(rest.Skip(1).ToList())):
                WriteHelp(context, TextKeys.SsoHelp);
                return ExitCodes.Success;
            case SsoLocalCommand.Name:
                return await SsoLocalCommand.RunAsync(rest, context, cancellationToken).ConfigureAwait(false);
            case StagingApplyCommand.Name when OptionParser.IsHelp(rest) || (rest.Count > 1 && OptionParser.IsHelp(rest.Skip(1).ToList())):
                WriteHelp(context, TextKeys.StagingHelp);
                return ExitCodes.Success;
            case StagingApplyCommand.Name:
                return await StagingApplyCommand.RunAsync(rest, context, cancellationToken).ConfigureAwait(false);
            case PrepareServiceCommand.Name when OptionParser.IsHelp(rest):
                WriteHelp(context, TextKeys.PrepareServiceHelp);
                return ExitCodes.Success;
            case PrepareServiceCommand.Name:
                return PrepareServiceCommand.Run(rest, context);
            case SetupTokenCommand.Name when OptionParser.IsHelp(rest):
                WriteHelp(context, TextKeys.SetupTokenHelp);
                return ExitCodes.Success;
            case SetupTokenCommand.Name:
                return await SetupTokenCommand.RunAsync(rest, context, cancellationToken).ConfigureAwait(false);
            case ResetPasswordCommand.Name when OptionParser.IsHelp(rest):
                WriteHelp(context, TextKeys.ResetPasswordHelp);
                return ExitCodes.Success;
            case ResetPasswordCommand.Name:
                return await ResetPasswordCommand.RunAsync(rest, context, cancellationToken).ConfigureAwait(false);
            case ResetSecondFactorCommand.Name when OptionParser.IsHelp(rest):
                WriteHelp(context, TextKeys.ResetSecondFactorHelp);
                return ExitCodes.Success;
            case ResetSecondFactorCommand.Name:
                return await ResetSecondFactorCommand.RunAsync(rest, context, cancellationToken).ConfigureAwait(false);
            case NetworkCommand.Name when OptionParser.IsHelp(rest) || (rest.Count > 1 && OptionParser.IsHelp(rest.Skip(1).ToList())):
                WriteHelp(context, TextKeys.NetworkHelp);
                return ExitCodes.Success;
            case NetworkCommand.Name:
                return await NetworkCommand.RunAsync(rest, context, cancellationToken).ConfigureAwait(false);
            case CatalogCommand.Name when OptionParser.IsHelp(rest) || (rest.Count > 1 && OptionParser.IsHelp(rest.Skip(1).ToList())):
                WriteHelp(context, TextKeys.CatalogHelp);
                return ExitCodes.Success;
            case CatalogCommand.Name:
                return await CatalogCommand.RunAsync(rest, context, cancellationToken).ConfigureAwait(false);
        }

        throw OptionParser.Usage(TextKeys.ErrorUnknownCommand);
    }

    private static void WriteHelp(CliContext context, string helpKey)
    {
        context.Out.WriteLine(context.Text[helpKey]);
        context.Out.WriteLine();
        context.Out.WriteLine(context.Text[TextKeys.ExitCodes]);
    }

    private static bool IsCommand(string token)
        => token is DecryptCommand.Name or InspectCommand.Name or LocalCommandName or LoginCommand.Name or LogoutCommand.Name or StatusCommand.Name or ProfilesCommand.Name
            || CliOperations.Group(token) is not null;

    private List<string> ExtractLanguage(IReadOnlyList<string> arguments, out CultureInfo culture)
    {
        string? requested = null;
        var remaining = new List<string>(arguments.Count);
        for (var i = 0; i < arguments.Count; i++)
        {
            var token = arguments[i];
            if (OptionParser.OptionName(token) != LanguageOption)
            {
                remaining.Add(token);
                continue;
            }

            if (requested is not null)
            {
                throw OptionParser.Usage(TextKeys.ErrorDuplicateOption, LanguageOption);
            }

            if (token.Length > LanguageOption.Length)
            {
                requested = token[(LanguageOption.Length + 1)..];
            }
            else if (i + 1 < arguments.Count)
            {
                requested = arguments[++i];
            }
            else
            {
                throw OptionParser.Usage(TextKeys.ErrorMissingValue, LanguageOption);
            }

            if (string.IsNullOrWhiteSpace(requested))
            {
                throw OptionParser.Usage(TextKeys.ErrorMissingValue, LanguageOption);
            }
        }

        requested ??= _environment(LanguageVariable);
        if (string.IsNullOrWhiteSpace(requested))
        {
            culture = CultureInfo.CurrentUICulture;
            return remaining;
        }

        culture = ResolveLanguage(requested)
            ?? throw OptionParser.Usage(TextKeys.ErrorUnknownLanguage);
        return remaining;
    }

    private static CultureInfo? ResolveLanguage(string requested)
    {
        var name = requested.Trim();
        if (name.Equals("en", StringComparison.OrdinalIgnoreCase) || name.StartsWith("en-", StringComparison.OrdinalIgnoreCase))
        {
            return _english;
        }

        if (name.Equals("tr", StringComparison.OrdinalIgnoreCase) || name.StartsWith("tr-", StringComparison.OrdinalIgnoreCase))
        {
            return _turkish;
        }

        return null;
    }
}
