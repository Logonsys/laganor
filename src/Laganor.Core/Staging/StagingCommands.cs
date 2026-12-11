using System.Text;

namespace Laganor.Core.Staging;

public sealed record StagingArgument(string Text, bool IsValue);

public sealed record StagingCommand
{
    public required string Name { get; init; }

    public required StagingShell Shell { get; init; }

    public bool IsCmdlet { get; init; }

    public IReadOnlyList<StagingArgument> Arguments { get; init; } = [];

    public string? Pipeline { get; init; }

    public IReadOnlyList<string> ArgumentTexts => [.. Arguments.Select(a => a.Text)];
}

public sealed record StagingScriptText(string Done, string ShareTaken, string CommandFailed);

public static class StagingCommands
{
    public const string Icacls = "icacls.exe";
    public const string SetFacl = "setfacl";
    public const string MkDir = "mkdir";
    public const string Mount = "mount";
    public const string Umount = "umount";
    public const string CredentialsFile = "/etc/laganor/cifs-credentials";

    public static StagingCommand CreateFolder(StagingStep step)
    {
        ArgumentNullException.ThrowIfNull(step);
        Validate(step);
        return step.Shell == StagingShell.PowerShell
            ? Cmdlet("New-Item", ("-ItemType Directory", null), ("-Force", null), ("-Path", step.Path)) with { Pipeline = "Out-Null" }
            : Program(StagingShell.Posix, MkDir, Flag("-p"), Value(step.Path));
    }

    public static StagingCommand FindShare(StagingStep step)
    {
        ArgumentNullException.ThrowIfNull(step);
        Validate(step);
        return Cmdlet("Get-SmbShare", ("-Name", step.ShareName!), ("-ErrorAction SilentlyContinue", null)) with { Pipeline = "Select-Object -ExpandProperty Path" };
    }

    public static StagingCommand CreateShare(StagingStep step)
    {
        ArgumentNullException.ThrowIfNull(step);
        Validate(step);
        return Cmdlet("New-SmbShare", ("-Name", step.ShareName!), ("-Path", step.Path), ("-ChangeAccess", step.Account!)) with { Pipeline = "Out-Null" };
    }

    public static StagingCommand GrantShare(StagingStep step)
    {
        ArgumentNullException.ThrowIfNull(step);
        Validate(step);
        return Cmdlet("Grant-SmbShareAccess", ("-Name", step.ShareName!), ("-AccountName", step.Account!), ("-AccessRight Change", null), ("-Force", null)) with { Pipeline = "Out-Null" };
    }

    public static StagingCommand RemoveShare(StagingStep step)
    {
        ArgumentNullException.ThrowIfNull(step);
        Validate(step);
        return Cmdlet("Remove-SmbShare", ("-Name", step.ShareName!), ("-Force", null));
    }

    public static StagingCommand RevokeShare(StagingStep step)
    {
        ArgumentNullException.ThrowIfNull(step);
        Validate(step);
        return Cmdlet("Revoke-SmbShareAccess", ("-Name", step.ShareName!), ("-AccountName", step.Account!), ("-Force", null));
    }

    public static StagingCommand Apply(StagingStep step)
    {
        ArgumentNullException.ThrowIfNull(step);
        Validate(step);
        return step.Kind switch
        {
            StagingStepKind.CreateFolder => CreateFolder(step),
            StagingStepKind.GrantFolderChange => Program(StagingShell.PowerShell, Icacls, Value(step.Path), Flag("/grant"), Value(step.Account! + ":(OI)(CI)M")),
            StagingStepKind.GrantUnixAccess => Program(StagingShell.Posix, SetFacl, Flag("-m"), Value("u:" + step.Account + ":rwx"), Value(step.Path)),
            StagingStepKind.GrantUnixDefaultAccess => Program(StagingShell.Posix, SetFacl, Flag("-d"), Flag("-m"), Value("u:" + step.Account + ":rwx"), Value(step.Path)),
            StagingStepKind.MountShare => Program(
                StagingShell.Posix,
                Mount,
                Flag("-t"),
                Flag("cifs"),
                Value(step.Remote!),
                Value(step.Path),
                Flag("-o"),
                Value("credentials=" + CredentialsFile + ",uid=" + step.Account + ",file_mode=0640,dir_mode=0750")),
            _ => throw new ArgumentException("The share step has two commands; use CreateShare or GrantShare.", nameof(step)),
        };
    }

    public static StagingCommand? Undo(StagingStep step, bool shareCreated = false)
    {
        ArgumentNullException.ThrowIfNull(step);
        Validate(step);
        return step.Kind switch
        {
            StagingStepKind.CreateFolder => null,
            StagingStepKind.ShareFolder => shareCreated ? RemoveShare(step) : RevokeShare(step),
            StagingStepKind.GrantFolderChange => Program(StagingShell.PowerShell, Icacls, Value(step.Path), Flag("/remove:g"), Value(step.Account!)),
            StagingStepKind.GrantUnixAccess => Program(StagingShell.Posix, SetFacl, Flag("-x"), Value("u:" + step.Account), Value(step.Path)),
            StagingStepKind.GrantUnixDefaultAccess => Program(StagingShell.Posix, SetFacl, Flag("-d"), Flag("-x"), Value("u:" + step.Account), Value(step.Path)),
            StagingStepKind.MountShare => Program(StagingShell.Posix, Umount, Value(step.Path)),
            _ => null,
        };
    }

    public static IReadOnlyList<string> Describe(IReadOnlyList<StagingStep> steps)
    {
        ArgumentNullException.ThrowIfNull(steps);
        var lines = new List<string>();
        foreach (var step in steps)
        {
            if (step.Kind == StagingStepKind.ShareFolder)
            {
                lines.Add(Render(CreateShare(step)));
                lines.Add(Render(GrantShare(step)));
            }
            else
            {
                lines.Add(Render(Apply(step)));
            }
        }

        return lines;
    }

    public static IReadOnlyList<string> DescribeUndo(IReadOnlyList<StagingStep> steps)
    {
        ArgumentNullException.ThrowIfNull(steps);
        var lines = new List<string>();
        foreach (var step in steps.Reverse())
        {
            if (step.Kind == StagingStepKind.ShareFolder)
            {
                lines.Add(Render(RevokeShare(step)));
                lines.Add(Render(RemoveShare(step)));
            }
            else if (Undo(step) is { } undo)
            {
                lines.Add(Render(undo));
            }
        }

        return lines;
    }

    public static string Render(StagingCommand command)
    {
        ArgumentNullException.ThrowIfNull(command);
        var text = new StringBuilder();
        if (command.Shell == StagingShell.PowerShell && !command.IsCmdlet)
        {
            text.Append("& ");
        }

        text.Append(command.Name);
        foreach (var argument in command.Arguments)
        {
            text.Append(' ').Append(argument.IsValue ? Quote(argument.Text, command.Shell) : argument.Text);
        }

        if (command.Pipeline is not null)
        {
            text.Append(" | ").Append(command.Pipeline);
        }

        return text.ToString();
    }

    public static string Quote(string value, StagingShell shell)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (shell == StagingShell.PowerShell)
        {
            var escaped = new StringBuilder(value.Length + 2).Append('\'');
            foreach (var ch in value)
            {
                if (ch is '\'' or '\u2018' or '\u2019' or '\u201a' or '\u201b')
                {
                    escaped.Append(ch);
                }

                escaped.Append(ch);
            }

            return escaped.Append('\'').ToString();
        }

        return "'" + value.Replace("'", "'\\''", StringComparison.Ordinal) + "'";
    }

    public static string PowerShellScript(IReadOnlyList<StagingStep> steps, StagingScriptText text)
    {
        ArgumentNullException.ThrowIfNull(steps);
        ArgumentNullException.ThrowIfNull(text);
        var script = new StringBuilder()
            .Append("#Requires -RunAsAdministrator\n")
            .Append("$ErrorActionPreference = 'Stop'\n")
            .Append("$shareCreated = $false\n");
        foreach (var step in steps)
        {
            switch (step.Kind)
            {
                case StagingStepKind.ShareFolder:
                    script.Append("$existing = Get-SmbShare -Name ").Append(Quote(step.ShareName!, StagingShell.PowerShell)).Append(" -ErrorAction SilentlyContinue\n")
                        .Append("if ($null -eq $existing) {\n")
                        .Append("    ").Append(Render(CreateShare(step))).Append('\n')
                        .Append("    $shareCreated = $true\n")
                        .Append("} elseif ($existing.Path.TrimEnd('\\') -ne ").Append(Quote(step.Path.TrimEnd('\\'), StagingShell.PowerShell)).Append(") {\n")
                        .Append("    throw ").Append(Quote(text.ShareTaken, StagingShell.PowerShell)).Append('\n')
                        .Append("} else {\n")
                        .Append("    ").Append(Render(GrantShare(step))).Append('\n')
                        .Append("}\n");
                    break;
                default:
                    var command = Apply(step);
                    script.Append(Render(command)).Append('\n');
                    if (!command.IsCmdlet)
                    {
                        script.Append("if ($LASTEXITCODE -ne 0) { throw ").Append(Quote(text.CommandFailed, StagingShell.PowerShell)).Append(" }\n");
                    }

                    break;
            }
        }

        script.Append("Write-Output ").Append(Quote(text.Done, StagingShell.PowerShell)).Append('\n');
        foreach (var step in steps.Reverse())
        {
            if (step.Kind == StagingStepKind.ShareFolder)
            {
                script.Append("if ($shareCreated) { Write-Output ").Append(Quote(Render(RemoveShare(step)), StagingShell.PowerShell))
                    .Append(" } else { Write-Output ").Append(Quote(Render(RevokeShare(step)), StagingShell.PowerShell)).Append(" }\n");
            }
            else if (Undo(step) is { } command)
            {
                script.Append("Write-Output ").Append(Quote(Render(command), StagingShell.PowerShell)).Append('\n');
            }
        }

        return script.ToString();
    }

    public static string PosixScript(IReadOnlyList<StagingStep> steps, StagingScriptText text)
    {
        ArgumentNullException.ThrowIfNull(steps);
        ArgumentNullException.ThrowIfNull(text);
        var script = new StringBuilder().Append("#!/bin/sh\n").Append("set -eu\n");
        foreach (var step in steps)
        {
            script.Append(Render(Apply(step))).Append('\n');
        }

        script.Append("echo ").Append(Quote(text.Done, StagingShell.Posix)).Append('\n');
        foreach (var step in steps.Reverse())
        {
            if (Undo(step) is { } command)
            {
                script.Append("echo ").Append(Quote(Render(command), StagingShell.Posix)).Append('\n');
            }
        }

        return script.ToString();
    }

    public static void Validate(StagingStep step)
    {
        ArgumentNullException.ThrowIfNull(step);
        var windows = step.Shell == StagingShell.PowerShell;
        StagingNames.RequirePath(step.Path, windows);
        switch (step.Kind)
        {
            case StagingStepKind.ShareFolder:
                StagingNames.RequireShareName(step.ShareName);
                StagingNames.RequireWindowsAccount(step.Account);
                break;
            case StagingStepKind.GrantFolderChange:
                StagingNames.RequireWindowsAccount(step.Account);
                break;
            case StagingStepKind.GrantUnixAccess or StagingStepKind.GrantUnixDefaultAccess or StagingStepKind.MountShare:
                StagingNames.RequireUnixAccount(step.Account);
                break;
        }

        if (step.Kind == StagingStepKind.MountShare && (step.Remote is null || !StagingNames.IsValidUnixPath(step.Remote[1..]) || !step.Remote.StartsWith(StagingNames.UncSlashes, StringComparison.Ordinal)))
        {
            throw new StagingFixException(StagingFixCodes.InvalidName, "The share address is not valid.");
        }
    }

    private static StagingArgument Flag(string text) => new(text, IsValue: false);

    private static StagingArgument Value(string text) => new(text, IsValue: true);

    private static StagingCommand Program(StagingShell shell, string name, params StagingArgument[] arguments)
        => new() { Name = name, Shell = shell, Arguments = arguments };

    private static StagingCommand Cmdlet(string name, params (string Parameter, string? Value)[] parameters)
    {
        var arguments = new List<StagingArgument>();
        foreach (var (parameter, value) in parameters)
        {
            arguments.Add(Flag(parameter));
            if (value is not null)
            {
                arguments.Add(Value(value));
            }
        }

        return new StagingCommand { Name = name, Shell = StagingShell.PowerShell, IsCmdlet = true, Arguments = arguments };
    }
}
