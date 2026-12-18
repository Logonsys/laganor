using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Laganor.Core.Staging;

public enum StagingShareAccountMode
{
    LocalUser,
    ExistingAccount,
}

public sealed record StagingShareSetup
{
    public const string DefaultShareName = "laganor-staging";
    public const string DefaultServerRoot = @"C:\LaganorStaging";
    public const string DefaultLocalUser = "laganor-staging";
    public const string FirewallRuleName = "Laganor-Staging-SMB-In";

    public required string MachineName { get; init; }

    public required string ServiceName { get; init; }

    public required string ServerRoot { get; init; }

    public required string SourceFolder { get; init; }

    public required string ShareName { get; init; }

    public required StagingShareAccountMode Mode { get; init; }

    public required string Account { get; init; }

    public string? Password { get; init; }

    public string? LaganorAddress { get; init; }

    public bool RequireEncryption { get; init; } = true;
}

public sealed record StagingShareScriptText
{
    public required string Checking { get; init; }

    public required string WrongMachine { get; init; }

    public required string ServiceMissing { get; init; }

    public required string DomainController { get; init; }

    public required string ShareTaken { get; init; }

    public required string PasswordCleared { get; init; }

    public required string CreatingUser { get; init; }

    public required string UsingAccount { get; init; }

    public required string CreatingFolder { get; init; }

    public required string Sharing { get; init; }

    public required string EncryptionUnavailable { get; init; }

    public required string Firewall { get; init; }

    public required string FirewallSkipped { get; init; }

    public required string Testing { get; init; }

    public required string TestFailed { get; init; }

    public required string Done { get; init; }

    public required string Undone { get; init; }
}

public static partial class StagingShareScript
{
    public const int PasswordLength = 32;
    private const string PasswordAlphabet = "ABCDEFGHJKLMNPQRSTUVWXYZabcdefghijkmnopqrstuvwxyz23456789-_.!#%+=";

    public static string NewPassword() => RandomNumberGenerator.GetString(PasswordAlphabet, PasswordLength);

    public static string FileName(string machineName) => $"laganor-staging-{machineName.ToLowerInvariant()}.ps1";

    public static string? FirewallAddress(string? clientAddress)
    {
        if (string.IsNullOrWhiteSpace(clientAddress) || !IPAddress.TryParse(clientAddress.Trim(), out var address))
        {
            return null;
        }

        if (address.IsIPv4MappedToIPv6)
        {
            address = address.MapToIPv4();
        }

        return new IPAddress(address.GetAddressBytes()).ToString();
    }

    public static void Validate(StagingShareSetup setup)
    {
        ArgumentNullException.ThrowIfNull(setup);
        if (!MachinePattern().IsMatch(setup.MachineName))
        {
            throw new StagingFixException(StagingFixCodes.InvalidName, "The machine name is not valid.");
        }

        if (!ServicePattern().IsMatch(setup.ServiceName))
        {
            throw new StagingFixException(StagingFixCodes.InvalidName, "The service name is not valid.");
        }

        StagingNames.RequirePath(setup.ServerRoot, windows: true);
        StagingNames.RequirePath(setup.SourceFolder, windows: true);
        if (StagingNames.IsSystemWindowsFolder(setup.ServerRoot))
        {
            throw new StagingFixException(StagingFixCodes.SystemFolder, "The shared folder is a drive root or a system folder.");
        }

        if (StagingPathMap.ShareFolderOf(setup.ServerRoot, setup.SourceFolder) is null)
        {
            throw new StagingFixException(StagingFixCodes.InvalidName, "The source folder is not inside the shared folder.");
        }

        StagingNames.RequireShareName(setup.ShareName);
        StagingNames.RequireWindowsAccount(setup.Account);
        if (setup.Mode == StagingShareAccountMode.LocalUser)
        {
            if (setup.Account.Contains('\\', StringComparison.Ordinal) || setup.Account.Length > 20)
            {
                throw new StagingFixException(StagingFixCodes.InvalidName, "A local user name has at most 20 characters and no domain.");
            }

            if (setup.Password is not { Length: >= 16 } || setup.Password.Any(c => PasswordAlphabet.IndexOf(c, StringComparison.Ordinal) < 0))
            {
                throw new StagingFixException(StagingFixCodes.InvalidName, "The generated password is not valid.");
            }
        }

        if (setup.LaganorAddress is { } address && !string.Equals(FirewallAddress(address), address, StringComparison.Ordinal))
        {
            throw new StagingFixException(StagingFixCodes.InvalidName, "The address of Laganor is not valid.");
        }
    }

    public static IReadOnlyList<string> Steps(StagingShareSetup setup, StagingShareScriptText text)
    {
        ArgumentNullException.ThrowIfNull(setup);
        ArgumentNullException.ThrowIfNull(text);
        return
        [
            Format(text.Checking, setup.MachineName, setup.ServiceName),
            setup.Mode == StagingShareAccountMode.LocalUser ? Format(text.CreatingUser, setup.Account) : Format(text.UsingAccount, setup.Account),
            Format(text.CreatingFolder, setup.SourceFolder),
            Format(text.Sharing, setup.ShareName),
            setup.LaganorAddress is { } address ? Format(text.Firewall, address) : text.FirewallSkipped,
            text.Testing,
        ];
    }

    public static string Render(StagingShareSetup setup, StagingShareScriptText text)
    {
        Validate(setup);
        ArgumentNullException.ThrowIfNull(text);
        var local = setup.Mode == StagingShareAccountMode.LocalUser;
        var relative = StagingPathMap.ShareFolderOf(setup.ServerRoot, setup.SourceFolder)!;
        var steps = Steps(setup, text);
        var script = new StringBuilder()
            .Append("#Requires -RunAsAdministrator\n")
            .Append("param([switch]$Undo, [switch]$Force)\n")
            .Append("$ErrorActionPreference = 'Stop'\n")
            .Append("$machine = ").Append(Q(setup.MachineName)).Append('\n')
            .Append("$serviceName = ").Append(Q(setup.ServiceName)).Append('\n')
            .Append("$root = ").Append(Q(setup.ServerRoot.TrimEnd('\\'))).Append('\n')
            .Append("$folder = ").Append(Q(setup.SourceFolder.TrimEnd('\\'))).Append('\n')
            .Append("$relative = ").Append(Q(relative)).Append('\n')
            .Append("$shareName = ").Append(Q(setup.ShareName)).Append('\n')
            .Append("$localAccount = ").Append(local ? "$true" : "$false").Append('\n')
            .Append("$account = ").Append(Q(setup.Account)).Append('\n')
            .Append("$password = ").Append(Q(local ? setup.Password! : "")).Append('\n')
            .Append("$laganorAddress = ").Append(Q(setup.LaganorAddress ?? "")).Append('\n')
            .Append("$encrypt = ").Append(setup.RequireEncryption ? "$true" : "$false").Append('\n')
            .Append("$ruleName = ").Append(Q(StagingShareSetup.FirewallRuleName)).Append('\n')
            .Append("$marker = 'Laganor staging share account'\n")
            .Append("$qualified = if ($localAccount) { \"$env:COMPUTERNAME\\$account\" } else { $account }\n")
            .Append("function Fail([string]$message) { Write-Host $message -ForegroundColor Red; exit 1 }\n")
            .Append("if ($Undo) {\n")
            .Append("    if (Get-SmbShare -Name $shareName -ErrorAction SilentlyContinue) { Remove-SmbShare -Name $shareName -Force }\n")
            .Append("    if (Get-NetFirewallRule -Name $ruleName -ErrorAction SilentlyContinue) { Remove-NetFirewallRule -Name $ruleName }\n")
            .Append("    if ($localAccount) {\n")
            .Append("        $computer = [ADSI]('WinNT:' + ('/' * 2) + $env:COMPUTERNAME + ',computer')\n")
            .Append("        $user = $null; try { $user = $computer.Children.Find($account, 'User') } catch { $user = $null }\n")
            .Append("        if ($user -and $user.Description -eq $marker) { $computer.Delete('User', $account) }\n")
            .Append("    }\n")
            .Append("    Write-Host (").Append(Q(text.Undone)).Append(" -f $root)\n")
            .Append("    exit 0\n")
            .Append("}\n")
            .Append(Say(1, steps[0]))
            .Append("if ($env:COMPUTERNAME -ne $machine -and -not $Force) { Fail (").Append(Q(text.WrongMachine)).Append(" -f $env:COMPUTERNAME, $machine) }\n")
            .Append("$service = Get-CimInstance Win32_Service -Filter (\"Name='\" + $serviceName + \"'\")\n")
            .Append("if ($null -eq $service) { Fail (").Append(Q(text.ServiceMissing)).Append(" -f $serviceName) }\n")
            .Append("$serviceAccount = $service.StartName\n")
            .Append("if ($localAccount -and (Get-CimInstance Win32_ComputerSystem).DomainRole -ge 4) { Fail ").Append(Q(text.DomainController)).Append(" }\n")
            .Append("if ($localAccount -and -not $password) { Fail ").Append(Q(text.PasswordCleared)).Append(" }\n")
            .Append("$existing = Get-SmbShare -Name $shareName -ErrorAction SilentlyContinue\n")
            .Append("if ($existing -and $existing.Path.TrimEnd('\\') -ne $root) { Fail (").Append(Q(text.ShareTaken)).Append(" -f $shareName, $existing.Path) }\n")
            .Append("if ((Get-Service LanmanServer).Status -ne 'Running') { Start-Service LanmanServer }\n")
            .Append(Say(2, steps[1]))
            .Append("if ($localAccount) {\n")
            .Append("    $computer = [ADSI]('WinNT:' + ('/' * 2) + $env:COMPUTERNAME + ',computer')\n")
            .Append("    $user = $null; try { $user = $computer.Children.Find($account, 'User') } catch { $user = $null }\n")
            .Append("    if ($null -eq $user) { $user = $computer.Create('User', $account) }\n")
            .Append("    $user.SetPassword($password)\n")
            .Append("    $user.Put('Description', $marker)\n")
            .Append("    $user.Put('UserFlags', 0x10240)\n")
            .Append("    $user.SetInfo()\n")
            .Append("}\n")
            .Append(Say(3, steps[2]))
            .Append("New-Item -ItemType Directory -Force -Path $folder | Out-Null\n")
            .Append("$acl = New-Object System.Security.AccessControl.DirectorySecurity\n")
            .Append("$acl.SetAccessRuleProtection($true, $false)\n")
            .Append("function Allow($identity, [string]$rights) { $acl.AddAccessRule((New-Object System.Security.AccessControl.FileSystemAccessRule($identity, $rights, 'ContainerInherit,ObjectInherit', 'None', 'Allow'))) }\n")
            .Append("Allow (New-Object System.Security.Principal.SecurityIdentifier 'S-1-5-18') 'FullControl'\n")
            .Append("Allow (New-Object System.Security.Principal.SecurityIdentifier 'S-1-5-32-544') 'FullControl'\n")
            .Append("if ($serviceAccount -and $serviceAccount -ne 'LocalSystem') { Allow (New-Object System.Security.Principal.NTAccount $serviceAccount) 'Modify' }\n")
            .Append("Allow (New-Object System.Security.Principal.NTAccount $qualified) 'Modify'\n")
            .Append("Set-Acl -Path $root -AclObject $acl\n")
            .Append(Say(4, steps[3]))
            .Append("if ($null -eq $existing) { New-SmbShare -Name $shareName -Path $root -ChangeAccess $qualified -FolderEnumerationMode AccessBased -CachingMode None | Out-Null }\n")
            .Append("else { Grant-SmbShareAccess -Name $shareName -AccountName $qualified -AccessRight Change -Force | Out-Null }\n")
            .Append("if ($encrypt) { try { Set-SmbShare -Name $shareName -EncryptData $true -Force } catch { Write-Host ").Append(Q(text.EncryptionUnavailable)).Append(" -ForegroundColor Yellow } }\n")
            .Append(Say(5, steps[4]))
            .Append("if ($laganorAddress) {\n")
            .Append("    if (Get-NetFirewallRule -Name $ruleName -ErrorAction SilentlyContinue) { Set-NetFirewallRule -Name $ruleName -RemoteAddress $laganorAddress -Enabled True }\n")
            .Append("    else { New-NetFirewallRule -Name $ruleName -DisplayName 'Laganor staging (SMB-In)' -Direction Inbound -Protocol TCP -LocalPort 445 -RemoteAddress $laganorAddress -Action Allow -Profile Any | Out-Null }\n")
            .Append("}\n")
            .Append(Say(6, steps[5]))
            .Append("if ($localAccount) {\n")
            .Append("    try {\n")
            .Append("        $credential = New-Object System.Management.Automation.PSCredential($qualified, (ConvertTo-SecureString $password -AsPlainText -Force))\n")
            .Append("        New-PSDrive -Name LaganorTest -PSProvider FileSystem -Root \"\\\\127.0.0.1\\$shareName\" -Credential $credential | Out-Null\n")
            .Append("        $probe = \"\\\\127.0.0.1\\$shareName\\$relative\\laganor-setup-test.tmp\"\n")
            .Append("        [IO.File]::WriteAllText($probe, 'laganor')\n")
            .Append("        [IO.File]::Delete($probe)\n")
            .Append("    } catch { Write-Host (").Append(Q(text.TestFailed)).Append(" -f $_.Exception.Message) -ForegroundColor Yellow }\n")
            .Append("    finally { Remove-PSDrive -Name LaganorTest -ErrorAction SilentlyContinue }\n")
            .Append("    if ($PSCommandPath) { $content = [IO.File]::ReadAllText($PSCommandPath); [IO.File]::WriteAllText($PSCommandPath, $content.Replace($password, ''), (New-Object System.Text.UTF8Encoding $true)) }\n")
            .Append("}\n")
            .Append("Write-Host (").Append(Q(text.Done)).Append(" -f (\"\\\\\" + $env:COMPUTERNAME + \"\\\" + $shareName)) -ForegroundColor Green\n");
        return script.ToString();
    }

    public static byte[] Encode(string script) => [.. Encoding.UTF8.GetPreamble(), .. Encoding.UTF8.GetBytes(script)];

    private static string Say(int number, string line) => "Write-Host " + Q($"[{number}/6] {line}") + "\n";

    private static string Q(string value) => StagingCommands.Quote(value, StagingShell.PowerShell);

    private static string Format(string template, params object[] values)
        => string.Format(System.Globalization.CultureInfo.InvariantCulture, template, values);

    [GeneratedRegex("^[A-Za-z0-9][A-Za-z0-9-]{0,14}$")]
    private static partial Regex MachinePattern();

    [GeneratedRegex(@"^(MSSQLSERVER|MSSQL\$[A-Za-z0-9_]{1,16})$")]
    private static partial Regex ServicePattern();
}
