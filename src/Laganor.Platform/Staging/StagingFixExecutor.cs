using System.Globalization;
using System.Text;
using Laganor.Core;
using Laganor.Core.Platform;
using Laganor.Core.Staging;

namespace Laganor.Platform.Staging;

public sealed class StagingFixExecutor : IStagingFixExecutor
{
    public const string PowerShell = "powershell.exe";
    public const string ArgumentVariablePrefix = "LAGANOR_STAGING_ARG_";
    public const int AccessDeniedExitCode = 5;

    private static readonly string[] _privilegeMarkers = ["Access is denied", "Access denied", "Operation not permitted", "Permission denied"];

    private readonly ICommandRunner _runner;
    private readonly IMachineFacts _machine;
    private readonly Func<string, bool> _accountExists;

    public StagingFixExecutor(ICommandRunner runner, IMachineFacts machine)
        : this(runner, machine, DefaultAccountExists)
    {
    }

    public StagingFixExecutor(ICommandRunner runner, IMachineFacts machine, Func<string, bool> accountExists)
    {
        _runner = runner;
        _machine = machine;
        _accountExists = accountExists;
    }

    public async Task<StagingFixOutcome> ApplyAsync(IReadOnlyList<StagingStep> steps, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(steps);
        if (steps.Count == 0)
        {
            throw new StagingFixException(StagingFixCodes.NothingToFix, "The plan has no steps for this machine.");
        }

        foreach (var step in steps)
        {
            StagingCommands.Validate(step);
        }

        var facts = _machine.Describe();
        var windows = facts.OperatingSystem == HostOperatingSystem.Windows;
        if (steps.Any(s => (s.Shell == StagingShell.PowerShell) != windows))
        {
            throw new StagingFixException(StagingFixCodes.NotApplicable, "The plan was made for another operating system.");
        }

        if (steps.Any(s => s.Kind is StagingStepKind.ShareFolder or StagingStepKind.MountShare) && !facts.IsElevated)
        {
            throw new StagingFixException(StagingFixCodes.PrivilegeRequired, "Sharing a folder needs administrative rights that the service does not have.");
        }

        foreach (var account in steps.Where(s => s.Shell == StagingShell.PowerShell && s.Account is not null).Select(s => s.Account!).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (!_accountExists(account))
            {
                throw new StagingFixException(StagingFixCodes.AccountNotFound, "An account named in the plan does not exist for this machine.");
            }
        }

        var applied = new List<string>();
        var undo = new List<string>();
        var shareCreated = false;
        try
        {
            foreach (var step in steps)
            {
                if (step.Kind == StagingStepKind.ShareFolder)
                {
                    shareCreated = await ShareAsync(step, applied, cancellationToken).ConfigureAwait(false);
                    undo.Insert(0, StagingCommands.Render(StagingCommands.Undo(step, shareCreated)!));
                    continue;
                }

                var command = StagingCommands.Apply(step);
                await RunAsync(command, cancellationToken).ConfigureAwait(false);
                applied.Add(StagingCommands.Render(command));
                if (StagingCommands.Undo(step) is { } reverse)
                {
                    undo.Insert(0, StagingCommands.Render(reverse));
                }
            }
        }
        catch (StagingFixException ex)
        {
            throw new StagingFixException(ex.Code, ex.Message, ex) { Completed = applied, Undo = undo };
        }

        return new StagingFixOutcome(applied, undo, shareCreated);
    }

    public static string CmdletScript(StagingCommand command, out Dictionary<string, string> environment)
    {
        ArgumentNullException.ThrowIfNull(command);
        environment = new Dictionary<string, string>(StringComparer.Ordinal);
        var text = new StringBuilder("$ErrorActionPreference = 'Stop'; try { ").Append(command.Name);
        var index = 0;
        foreach (var argument in command.Arguments)
        {
            if (argument.IsValue)
            {
                var name = ArgumentVariablePrefix + index.ToString(CultureInfo.InvariantCulture);
                environment[name] = argument.Text;
                text.Append(" $env:").Append(name);
                index++;
            }
            else
            {
                text.Append(' ').Append(argument.Text);
            }
        }

        if (command.Pipeline is not null)
        {
            text.Append(" | ").Append(command.Pipeline);
        }

        text.Append(" } catch { if ($_.Exception.HResult -eq -2147024891 -or $_.Exception.Message -match 'Access is denied|Access denied') { exit ")
            .Append(AccessDeniedExitCode.ToString(CultureInfo.InvariantCulture))
            .Append(" }; [Console]::Error.WriteLine($_.Exception.Message); exit 1 }");
        return text.ToString();
    }

    private async Task<bool> ShareAsync(StagingStep step, List<string> applied, CancellationToken cancellationToken)
    {
        var found = await RunAsync(StagingCommands.FindShare(step), cancellationToken).ConfigureAwait(false);
        var existing = found.Output.Trim();
        if (existing.Length == 0)
        {
            var create = StagingCommands.CreateShare(step);
            await RunAsync(create, cancellationToken).ConfigureAwait(false);
            applied.Add(StagingCommands.Render(create));
            return true;
        }

        if (!string.Equals(existing.TrimEnd('\\'), step.Path.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
        {
            throw new StagingFixException(StagingFixCodes.ShareNameTaken, "A share with this name already exists for another folder.");
        }

        var grant = StagingCommands.GrantShare(step);
        await RunAsync(grant, cancellationToken).ConfigureAwait(false);
        applied.Add(StagingCommands.Render(grant));
        return false;
    }

    private async Task<CommandResult> RunAsync(StagingCommand command, CancellationToken cancellationToken)
    {
        CommandResult result;
        try
        {
            if (command.IsCmdlet)
            {
                var script = CmdletScript(command, out var environment);
                result = await _runner.RunAsync(PowerShell, ["-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-Command", script], environment, cancellationToken)
                    .ConfigureAwait(false);
            }
            else
            {
                result = await _runner.RunAsync(command.Name, command.ArgumentTexts, null, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (FileNotFoundException ex)
        {
            throw new StagingFixException(StagingFixCodes.ToolMissing, $"The program '{(command.IsCmdlet ? PowerShell : command.Name)}' is not available on this machine.", ex);
        }

        if (result.ExitCode == 0)
        {
            return result;
        }

        var text = result.Error + "\n" + result.Output;
        var denied = result.ExitCode == AccessDeniedExitCode || _privilegeMarkers.Any(m => text.Contains(m, StringComparison.OrdinalIgnoreCase));
        throw denied
            ? new StagingFixException(StagingFixCodes.PrivilegeRequired, $"'{command.Name}' was refused for lack of privilege.")
            : new StagingFixException(StagingFixCodes.CommandFailed, $"'{command.Name}' failed with exit code {result.ExitCode.ToString(CultureInfo.InvariantCulture)}.");
    }

    private static bool DefaultAccountExists(string account)
    {
        if (!OperatingSystem.IsWindows())
        {
            return true;
        }

        try
        {
            _ = Windows.WindowsAccessPolicy.Resolve(account);
            return true;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }
}
