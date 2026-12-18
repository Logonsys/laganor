using Laganor.Core.Staging;
using Xunit;

namespace Laganor.Core.Tests.Staging;

public sealed class StagingCommandTests
{
    private static readonly StagingScriptText _text = new("Done. To undo these changes, run:", "Share taken.", "A command failed.");

    [Theory]
    [InlineData("plain", "'plain'")]
    [InlineData("it's", "'it''s'")]
    [InlineData("a\u2019b", "'a\u2019\u2019b'")]
    [InlineData("$env:x; rm -rf /", "'$env:x; rm -rf /'")]
    public void PowerShellLiteralsAreSingleQuotedWithDoubledQuotes(string value, string expected)
        => Assert.Equal(expected, StagingCommands.Quote(value, StagingShell.PowerShell));

    [Theory]
    [InlineData("plain", "'plain'")]
    [InlineData("it's", "'it'\\''s'")]
    [InlineData("$(reboot)", "'$(reboot)'")]
    public void PosixLiteralsAreSingleQuoted(string value, string expected)
        => Assert.Equal(expected, StagingCommands.Quote(value, StagingShell.Posix));

    [Theory]
    [InlineData(@"CORP\ERP-SQL-01$", true)]
    [InlineData(@"NT Service\MSSQL$SQLEXPRESS", true)]
    [InlineData(@"NT AUTHORITY\NETWORK SERVICE", true)]
    [InlineData("backup-svc@corp.example.com", true)]
    [InlineData("svc@corp;calc", false)]
    [InlineData("svc@@corp.local", false)]
    [InlineData("@corp.local", false)]
    [InlineData(@"CORP\svc,FULL", false)]
    [InlineData("CORP\\svc\"; Remove-Item", false)]
    [InlineData("CORP\\svc:(F)", false)]
    [InlineData("", false)]
    public void WindowsAccountsAreValidatedBeforeUse(string account, bool valid)
        => Assert.Equal(valid, StagingNames.IsValidWindowsAccount(account));

    [Theory]
    [InlineData(@"D:\Laganor\staging", true)]
    [InlineData(@"\\backup-01\laganor-staging", true)]
    [InlineData(@"D:\Laganor\..\Windows", false)]
    [InlineData(@"D:\a|b", false)]
    [InlineData("relative\\path", false)]
    [InlineData(@"D:\file.txt:stream", false)]
    public void WindowsPathsMustBeAbsoluteAndPlain(string path, bool valid)
        => Assert.Equal(valid, StagingNames.IsValidWindowsPath(path));

    [Fact]
    public void InvalidValuesNeverReachACommand()
    {
        var step = new StagingStep(StagingStepKind.GrantFolderChange, StagingShell.PowerShell, @"D:\Laganor\staging\erp", "CORP\\x:(F) /T");

        var error = Assert.Throws<StagingFixException>(() => StagingCommands.Apply(step));

        Assert.Equal(StagingFixCodes.InvalidName, error.Code);
    }

    [Fact]
    public void ProgramArgumentsKeepValuesWhole()
    {
        var command = StagingCommands.Apply(new StagingStep(StagingStepKind.GrantFolderChange, StagingShell.PowerShell, @"D:\Laganor\staging\my folder", @"CORP\svc sql"));

        Assert.Equal(StagingCommands.Icacls, command.Name);
        Assert.Equal([@"D:\Laganor\staging\my folder", "/grant", @"CORP\svc sql:(OI)(CI)M"], command.ArgumentTexts);
    }

    [Fact]
    public void ThePowerShellScriptCreatesOrReusesTheShareAndPrintsTheMatchingUndo()
    {
        var steps = new List<StagingStep>
        {
            new(StagingStepKind.CreateFolder, StagingShell.PowerShell, @"D:\Laganor\staging\erp"),
            new(StagingStepKind.ShareFolder, StagingShell.PowerShell, @"D:\Laganor\staging", @"CORP\ERP-SQL-01$", "laganor-staging"),
            new(StagingStepKind.GrantFolderChange, StagingShell.PowerShell, @"D:\Laganor\staging\erp", @"CORP\ERP-SQL-01$"),
        };

        var script = StagingCommands.PowerShellScript(steps, _text);

        Assert.Equal(
            "#Requires -RunAsAdministrator\n"
            + "$ErrorActionPreference = 'Stop'\n"
            + "$shareCreated = $false\n"
            + "New-Item -ItemType Directory -Force -Path 'D:\\Laganor\\staging\\erp' | Out-Null\n"
            + "$existing = Get-SmbShare -Name 'laganor-staging' -ErrorAction SilentlyContinue\n"
            + "if ($null -eq $existing) {\n"
            + "    New-SmbShare -Name 'laganor-staging' -Path 'D:\\Laganor\\staging' -ChangeAccess 'CORP\\ERP-SQL-01$' | Out-Null\n"
            + "    $shareCreated = $true\n"
            + "} elseif ($existing.Path.TrimEnd('\\') -ne 'D:\\Laganor\\staging') {\n"
            + "    throw 'Share taken.'\n"
            + "} else {\n"
            + "    Grant-SmbShareAccess -Name 'laganor-staging' -AccountName 'CORP\\ERP-SQL-01$' -AccessRight Change -Force | Out-Null\n"
            + "}\n"
            + "& icacls.exe 'D:\\Laganor\\staging\\erp' /grant 'CORP\\ERP-SQL-01$:(OI)(CI)M'\n"
            + "if ($LASTEXITCODE -ne 0) { throw 'A command failed.' }\n"
            + "Write-Output 'Done. To undo these changes, run:'\n"
            + "Write-Output '& icacls.exe ''D:\\Laganor\\staging\\erp'' /remove:g ''CORP\\ERP-SQL-01$'''\n"
            + "if ($shareCreated) { Write-Output 'Remove-SmbShare -Name ''laganor-staging'' -Force' } else { Write-Output 'Revoke-SmbShareAccess -Name ''laganor-staging'' -AccountName ''CORP\\ERP-SQL-01$'' -Force' }\n",
            script);
    }

    [Fact]
    public void ThePosixScriptStopsOnErrorsAndPrintsTheUndo()
    {
        var steps = new List<StagingStep>
        {
            new(StagingStepKind.GrantUnixAccess, StagingShell.Posix, "/var/lib/laganor/staging/erp", "mssql"),
        };

        var script = StagingCommands.PosixScript(steps, _text);

        Assert.Equal(
            "#!/bin/sh\nset -eu\nsetfacl -m 'u:mssql:rwx' '/var/lib/laganor/staging/erp'\necho 'Done. To undo these changes, run:'\necho 'setfacl -x '\\''u:mssql'\\'' '\\''/var/lib/laganor/staging/erp'\\'''\n",
            script);
    }
}
