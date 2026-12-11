using System.Net;
using Laganor.Core;
using Laganor.Core.Platform;
using Laganor.Core.Staging;
using Laganor.Platform.Machine;
using Laganor.Platform.Staging;
using Xunit;

namespace Laganor.Platform.Tests;

internal sealed class FakeCommandRunner : ICommandRunner
{
    public List<(string Program, IReadOnlyList<string> Arguments, IReadOnlyDictionary<string, string>? Environment)> Calls { get; } = [];

    public Queue<CommandResult> Results { get; } = new();

    public Exception? Throw { get; set; }

    public Task<CommandResult> RunAsync(string program, IReadOnlyList<string> arguments, IReadOnlyDictionary<string, string>? environment, CancellationToken cancellationToken)
    {
        Calls.Add((program, [.. arguments], environment is null ? null : new Dictionary<string, string>(environment)));
        if (Throw is not null)
        {
            throw Throw;
        }

        return Task.FromResult(Results.Count > 0 ? Results.Dequeue() : new CommandResult(0, "", ""));
    }
}

internal sealed class FixedMachine(MachineFacts facts) : IMachineFacts
{
    public MachineFacts Describe() => facts;
}

public sealed class StagingFixExecutorTests
{
    private const string Account = @"CORP\ERP-SQL-01$";
    private const string Share = "laganor-staging";
    private const string Root = @"D:\Laganor\staging";
    private const string Folder = @"D:\Laganor\staging\erp";

    private static MachineFacts Windows(bool elevated = true) => new()
    {
        HostName = "BACKUP-01",
        Domain = "CORP",
        Kind = MachineKind.DomainMember,
        OperatingSystem = HostOperatingSystem.Windows,
        Account = @"NT SERVICE\laganord",
        IsElevated = elevated,
    };

    private static MachineFacts Linux(bool elevated = false) => new()
    {
        HostName = "backup-01",
        Kind = MachineKind.Linux,
        OperatingSystem = HostOperatingSystem.Linux,
        Account = "laganor",
        UserId = 990,
        IsElevated = elevated,
    };

    private static List<StagingStep> ShareSteps() =>
    [
        new(StagingStepKind.CreateFolder, StagingShell.PowerShell, Folder),
        new(StagingStepKind.ShareFolder, StagingShell.PowerShell, Root, Account, Share),
        new(StagingStepKind.GrantFolderChange, StagingShell.PowerShell, Folder, Account),
    ];

    [Fact]
    public async Task ANewShareIsCreatedWithValuesPassedOnlyThroughTheEnvironment()
    {
        var runner = new FakeCommandRunner();
        runner.Results.Enqueue(new CommandResult(0, "", ""));
        runner.Results.Enqueue(new CommandResult(0, "", ""));
        var executor = new StagingFixExecutor(runner, new FixedMachine(Windows()), _ => true);

        var outcome = await executor.ApplyAsync(ShareSteps(), TestContext.Current.CancellationToken);

        Assert.True(outcome.ShareCreated);
        Assert.Equal(4, runner.Calls.Count);
        foreach (var (program, arguments, environment) in runner.Calls.Take(3))
        {
            Assert.Equal(StagingFixExecutor.PowerShell, program);
            var script = arguments[^1];
            Assert.DoesNotContain(Account, script, StringComparison.Ordinal);
            Assert.DoesNotContain(Root, script, StringComparison.Ordinal);
            Assert.NotNull(environment);
        }

        Assert.StartsWith("$ErrorActionPreference = 'Stop'; try { New-Item -ItemType Directory -Force -Path $env:LAGANOR_STAGING_ARG_0 | Out-Null }", runner.Calls[0].Arguments[^1], StringComparison.Ordinal);
        Assert.Equal(Folder, runner.Calls[0].Environment![StagingFixExecutor.ArgumentVariablePrefix + "0"]);
        Assert.Contains("Get-SmbShare -Name $env:LAGANOR_STAGING_ARG_0 -ErrorAction SilentlyContinue", runner.Calls[1].Arguments[^1], StringComparison.Ordinal);
        Assert.Contains("New-SmbShare -Name $env:LAGANOR_STAGING_ARG_0 -Path $env:LAGANOR_STAGING_ARG_1 -ChangeAccess $env:LAGANOR_STAGING_ARG_2", runner.Calls[2].Arguments[^1], StringComparison.Ordinal);
        Assert.Equal([Share, Root, Account], runner.Calls[2].Environment!.OrderBy(e => e.Key, StringComparer.Ordinal).Select(e => e.Value));
        Assert.Equal(StagingCommands.Icacls, runner.Calls[3].Program);
        Assert.Equal([Folder, "/grant", Account + ":(OI)(CI)M"], runner.Calls[3].Arguments);
        Assert.Null(runner.Calls[3].Environment);
        Assert.Equal(
            [
                @"& icacls.exe 'D:\Laganor\staging\erp' /remove:g 'CORP\ERP-SQL-01$'",
                @"Remove-SmbShare -Name 'laganor-staging' -Force",
            ],
            outcome.Undo);
    }

    [Fact]
    public async Task AnExistingShareOfTheSameFolderIsReusedAndOnlyRevokedOnUndo()
    {
        var runner = new FakeCommandRunner();
        runner.Results.Enqueue(new CommandResult(0, "", ""));
        runner.Results.Enqueue(new CommandResult(0, Root + "\\\r\n", ""));
        var executor = new StagingFixExecutor(runner, new FixedMachine(Windows()), _ => true);

        var outcome = await executor.ApplyAsync(ShareSteps(), TestContext.Current.CancellationToken);

        Assert.False(outcome.ShareCreated);
        Assert.Contains("Grant-SmbShareAccess", runner.Calls[2].Arguments[^1], StringComparison.Ordinal);
        Assert.Contains(@"Revoke-SmbShareAccess -Name 'laganor-staging' -AccountName 'CORP\ERP-SQL-01$' -Force", outcome.Undo);
    }

    [Fact]
    public async Task AShareOfAnotherFolderIsNeverTouched()
    {
        var runner = new FakeCommandRunner();
        runner.Results.Enqueue(new CommandResult(0, "", ""));
        runner.Results.Enqueue(new CommandResult(0, @"E:\Other", ""));
        var executor = new StagingFixExecutor(runner, new FixedMachine(Windows()), _ => true);

        var error = await Assert.ThrowsAsync<StagingFixException>(() => executor.ApplyAsync(ShareSteps(), TestContext.Current.CancellationToken));

        Assert.Equal(StagingFixCodes.ShareNameTaken, error.Code);
        Assert.Equal(2, runner.Calls.Count);
        Assert.Single(error.Completed);
    }

    [Fact]
    public async Task WithoutAdministrativeRightsNothingRunsAndTheErrorIsTyped()
    {
        var runner = new FakeCommandRunner();
        var executor = new StagingFixExecutor(runner, new FixedMachine(Windows(elevated: false)), _ => true);

        var error = await Assert.ThrowsAsync<StagingFixException>(() => executor.ApplyAsync(ShareSteps(), TestContext.Current.CancellationToken));

        Assert.Equal(StagingFixCodes.PrivilegeRequired, error.Code);
        Assert.Empty(runner.Calls);
    }

    [Fact]
    public async Task AccessDeniedFromACommandIsReportedAsMissingPrivilege()
    {
        var runner = new FakeCommandRunner();
        runner.Results.Enqueue(new CommandResult(5, "", "Access is denied."));
        var executor = new StagingFixExecutor(runner, new FixedMachine(Windows()), _ => true);

        var error = await Assert.ThrowsAsync<StagingFixException>(
            () => executor.ApplyAsync([new StagingStep(StagingStepKind.GrantFolderChange, StagingShell.PowerShell, Folder, Account)], TestContext.Current.CancellationToken));

        Assert.Equal(StagingFixCodes.PrivilegeRequired, error.Code);
        Assert.Empty(error.Completed);
    }

    [Fact]
    public async Task AnUnknownAccountStopsBeforeAnyCommand()
    {
        var runner = new FakeCommandRunner();
        var executor = new StagingFixExecutor(runner, new FixedMachine(Windows()), _ => false);

        var error = await Assert.ThrowsAsync<StagingFixException>(() => executor.ApplyAsync(ShareSteps(), TestContext.Current.CancellationToken));

        Assert.Equal(StagingFixCodes.AccountNotFound, error.Code);
        Assert.Empty(runner.Calls);
    }

    [Fact]
    public async Task APlanForAnotherOperatingSystemIsRefused()
    {
        var executor = new StagingFixExecutor(new FakeCommandRunner(), new FixedMachine(Linux()), _ => true);

        var error = await Assert.ThrowsAsync<StagingFixException>(() => executor.ApplyAsync(ShareSteps(), TestContext.Current.CancellationToken));

        Assert.Equal(StagingFixCodes.NotApplicable, error.Code);
    }

    [Fact]
    public async Task LinuxGrantsRunSetfaclWithArgumentLists()
    {
        var runner = new FakeCommandRunner();
        var executor = new StagingFixExecutor(runner, new FixedMachine(Linux()), _ => true);
        List<StagingStep> steps =
        [
            new(StagingStepKind.GrantUnixAccess, StagingShell.Posix, "/var/lib/laganor/staging/erp", "mssql"),
            new(StagingStepKind.GrantUnixDefaultAccess, StagingShell.Posix, "/var/lib/laganor/staging/erp", "990"),
        ];

        var outcome = await executor.ApplyAsync(steps, TestContext.Current.CancellationToken);

        Assert.All(runner.Calls, c => Assert.Equal("setfacl", c.Program));
        Assert.Equal(["-m", "u:mssql:rwx", "/var/lib/laganor/staging/erp"], runner.Calls[0].Arguments);
        Assert.Equal(["-d", "-m", "u:990:rwx", "/var/lib/laganor/staging/erp"], runner.Calls[1].Arguments);
        Assert.Equal(["setfacl -d -x 'u:990' '/var/lib/laganor/staging/erp'", "setfacl -x 'u:mssql' '/var/lib/laganor/staging/erp'"], outcome.Undo);
    }

    [Fact]
    public async Task AMissingToolIsReportedAsSuch()
    {
        var runner = new FakeCommandRunner { Throw = new FileNotFoundException("setfacl") };
        var executor = new StagingFixExecutor(runner, new FixedMachine(Linux()), _ => true);

        var error = await Assert.ThrowsAsync<StagingFixException>(
            () => executor.ApplyAsync([new StagingStep(StagingStepKind.GrantUnixAccess, StagingShell.Posix, "/srv/staging", "mssql")], TestContext.Current.CancellationToken));

        Assert.Equal(StagingFixCodes.ToolMissing, error.Code);
    }

    [Fact]
    public void HostIdentityRecognisesThisMachineByNameLabelInstanceAndAddress()
    {
        var identity = new LocalHostIdentity(() => ["BACKUP-01", "backup-01.corp.local"], () => [IPAddress.Parse("10.0.0.5")]);

        Assert.True(identity.IsThisMachine("backup-01"));
        Assert.True(identity.IsThisMachine(@"BACKUP-01\SQLEXPRESS"));
        Assert.True(identity.IsThisMachine("backup-01.corp.local,1433"));
        Assert.True(identity.IsThisMachine("localhost"));
        Assert.True(identity.IsThisMachine("127.0.0.1"));
        Assert.True(identity.IsThisMachine("10.0.0.5"));
        Assert.False(identity.IsThisMachine("erp-sql-01"));
        Assert.False(identity.IsThisMachine("backup-01.other.local"));
        Assert.False(identity.IsThisMachine("10.0.0.6"));
    }
}

[System.Runtime.Versioning.SupportedOSPlatform("windows")]
public sealed class WindowsMachineFactsTests
{
    [Fact]
    public void WindowsRolesAndNetworkAccountsFollowTheDomainMembership()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "The Windows machine facts are only available on Windows.");

        Assert.Equal(MachineKind.StandAlone, WindowsMachineFacts.Kind(0));
        Assert.Equal(MachineKind.DomainMember, WindowsMachineFacts.Kind(3));
        Assert.Equal(MachineKind.DomainController, WindowsMachineFacts.Kind(5));
        Assert.Equal(@"CORP\BACKUP-01$", WindowsMachineFacts.NetworkAccount(@"NT SERVICE\laganord", MachineKind.DomainMember, "CORP", "backup-01"));
        Assert.Null(WindowsMachineFacts.NetworkAccount(@"NT SERVICE\laganord", MachineKind.StandAlone, null, "backup-01"));
        Assert.Equal(@"CORP\svc", WindowsMachineFacts.NetworkAccount(@"CORP\svc", MachineKind.DomainMember, "CORP", "backup-01"));
        var facts = new WindowsMachineFacts().Describe();
        Assert.Equal(HostOperatingSystem.Windows, facts.OperatingSystem);
        Assert.Equal(Environment.MachineName, facts.HostName);
        Assert.False(string.IsNullOrWhiteSpace(facts.Account));
    }
}

[System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
public sealed class UnixMachineFactsTests
{
    [Fact]
    public void ContainersAreRecognisedFromTheirMarkers()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "The Unix machine facts are only available on Linux and macOS.");

        Assert.True(new UnixMachineFacts(p => p == "/.dockerenv", _ => null, new FakeEnvironment()).InContainer());
        Assert.True(new UnixMachineFacts(_ => false, _ => "0::/kubepods/besteffort/pod1", new FakeEnvironment()).InContainer());
        Assert.True(new UnixMachineFacts(_ => false, _ => null, new FakeEnvironment().Set("DOTNET_RUNNING_IN_CONTAINER", "true")).InContainer());
        Assert.False(new UnixMachineFacts(_ => false, _ => "0::/init.scope", new FakeEnvironment()).InContainer());
    }
}
