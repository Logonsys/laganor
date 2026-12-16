using Laganor.Core.Engines;
using Laganor.Core.Platform;
using Laganor.Core.Staging;
using Xunit;

namespace Laganor.Core.Tests.Staging;

public sealed class StagingScenarioTests
{
    private const string Folder = @"D:\Laganor\staging\erp-production";

    private static MachineFacts Agent(MachineKind kind, string? domain = "CORP", HostOperatingSystem os = HostOperatingSystem.Windows)
        => new()
        {
            HostName = "BACKUP-01",
            Domain = kind is MachineKind.DomainMember or MachineKind.DomainController ? domain : null,
            Kind = kind,
            OperatingSystem = os,
            Account = os == HostOperatingSystem.Windows ? @"NT SERVICE\laganord" : "laganor",
            UserId = os == HostOperatingSystem.Windows ? null : 990,
        };

    private static DatabaseServerFacts Server(
        string account = @"NT Service\MSSQLSERVER",
        string? domain = "CORP",
        ServerPlatform platform = ServerPlatform.Windows,
        bool? local = false,
        bool? container = false,
        string machine = "ERP-SQL-01")
        => new() { MachineName = machine, Domain = domain, Platform = platform, InContainer = container, ServiceAccount = account, IsThisMachine = local };

    [Fact]
    public void StreamingEnginesNeedNoSharedFolder()
    {
        var assessment = StagingAnalyzer.Analyze(Agent(MachineKind.DomainMember), Server(), requiresSharedStaging: false);

        Assert.Equal(StagingScenario.NotRequired, assessment.Scenario);
        Assert.Equal(ServerLocation.OtherMachine, assessment.Location);
    }

    [Fact]
    public void WithoutServerFactsTheScenarioIsUnknownAndCannotBeApplied()
    {
        var assessment = StagingAnalyzer.Analyze(Agent(MachineKind.DomainMember), null, requiresSharedStaging: true);
        var plan = StagingFixPlanner.Plan(assessment, Folder, null, "erp-production");

        Assert.Equal(StagingScenario.Unknown, assessment.Scenario);
        Assert.False(plan.CanApply);
        Assert.Equal(StagingFixFindings.BlockedUnknown, plan.ApplyBlockedBy);
    }

    [Fact]
    public void SameMachineGrantsTheServiceAccountOnTheFolderWithoutAShare()
    {
        var assessment = StagingAnalyzer.Analyze(Agent(MachineKind.StandAlone), Server(local: true), true);
        var plan = StagingFixPlanner.Plan(assessment, Folder, null, "erp-production");

        Assert.Equal(StagingScenario.SameMachine, assessment.Scenario);
        Assert.Equal(@"NT Service\MSSQLSERVER", assessment.SeenAs);
        Assert.True(plan.CanApply);
        Assert.Equal([StagingStepKind.GrantFolderChange], plan.Steps.Select(s => s.Kind));
        Assert.Null(plan.ShareName);
        Assert.Equal(
            [@"& icacls.exe 'D:\Laganor\staging\erp-production' /grant 'NT Service\MSSQLSERVER:(OI)(CI)M'"],
            StagingCommands.Describe(plan.Steps));
        Assert.Equal(
            [@"& icacls.exe 'D:\Laganor\staging\erp-production' /remove:g 'NT Service\MSSQLSERVER'"],
            StagingCommands.DescribeUndo(plan.Steps));
    }

    [Fact]
    public void DomainMembersShareTheParentAndGrantTheMachineAccountOfTheServer()
    {
        var assessment = StagingAnalyzer.Analyze(Agent(MachineKind.DomainMember), Server(), true);
        var plan = StagingFixPlanner.Plan(assessment, Folder, null, "erp-production");

        Assert.Equal(StagingScenario.DomainMember, assessment.Scenario);
        Assert.Equal(@"CORP\ERP-SQL-01$", assessment.SeenAs);
        Assert.Equal(NetworkIdentityKind.MachineAccount, assessment.SeenAsKind);
        Assert.True(plan.CanApply);
        Assert.Equal(@"D:\Laganor\staging", plan.SharePath);
        Assert.Equal("laganor-staging", plan.ShareName);
        Assert.Equal(@"\\backup-01\laganor-staging\erp-production", plan.Paths!.ServerDirectory);
        Assert.Equal(
            [
                @"New-Item -ItemType Directory -Force -Path 'D:\Laganor\staging\erp-production' | Out-Null",
                @"New-SmbShare -Name 'laganor-staging' -Path 'D:\Laganor\staging' -ChangeAccess 'CORP\ERP-SQL-01$' | Out-Null",
                @"Grant-SmbShareAccess -Name 'laganor-staging' -AccountName 'CORP\ERP-SQL-01$' -AccessRight Change -Force | Out-Null",
                @"& icacls.exe 'D:\Laganor\staging\erp-production' /grant 'CORP\ERP-SQL-01$:(OI)(CI)M'",
            ],
            StagingCommands.Describe(plan.Steps));
        Assert.Equal(
            [
                @"& icacls.exe 'D:\Laganor\staging\erp-production' /remove:g 'CORP\ERP-SQL-01$'",
                @"Revoke-SmbShareAccess -Name 'laganor-staging' -AccountName 'CORP\ERP-SQL-01$' -Force",
                @"Remove-SmbShare -Name 'laganor-staging' -Force",
            ],
            StagingCommands.DescribeUndo(plan.Steps));
    }

    [Fact]
    public void DomainControllersGrantDomainAccountsAndExplainTheServicePolicy()
    {
        var assessment = StagingAnalyzer.Analyze(Agent(MachineKind.DomainController), Server(), true);
        var plan = StagingFixPlanner.Plan(assessment, Folder, null, "erp-production");

        Assert.Equal(StagingScenario.DomainController, assessment.Scenario);
        Assert.Equal(@"CORP\ERP-SQL-01$", plan.Account);
        Assert.True(plan.CanApply);
        Assert.Contains(plan.Checklist, c => c.Code == StagingChecklistCodes.DomainControllerPolicy);
    }

    [Fact]
    public void ADomainControllerCannotHoldAMirroredLocalAccount()
    {
        var assessment = StagingAnalyzer.Analyze(Agent(MachineKind.DomainController), Server(account: @".\sqlsvc", domain: "WORKGROUP"), true);
        var plan = StagingFixPlanner.Plan(assessment, Folder, null, "erp-production");

        Assert.Equal(StagingScenario.Mixed, assessment.Scenario);
        Assert.Equal(NetworkIdentityKind.MirroredLocalAccount, assessment.SeenAsKind);
        Assert.False(plan.CanApply);
        Assert.Equal(StagingFixFindings.BlockedMirroredAccount, plan.ApplyBlockedBy);
    }

    [Fact]
    public void WorkgroupsUseAMirroredLocalAccountOfTheSameName()
    {
        var assessment = StagingAnalyzer.Analyze(Agent(MachineKind.StandAlone), Server(account: @"ERP-SQL-01\sqlsvc", domain: "WORKGROUP"), true);
        var plan = StagingFixPlanner.Plan(assessment, Folder, null, "erp-production");

        Assert.Equal(StagingScenario.Workgroup, assessment.Scenario);
        Assert.Equal(@"BACKUP-01\sqlsvc", assessment.SeenAs);
        Assert.Equal(StagingFixFindings.Workgroup, plan.Finding);
        Assert.True(plan.CanApply);
        Assert.Contains(plan.Checklist, c => c.Code == StagingChecklistCodes.MirrorAccount && c.Arguments["account"] == @"BACKUP-01\sqlsvc");
    }

    [Fact]
    public void VirtualAccountsInAWorkgroupHaveNoNetworkIdentity()
    {
        var assessment = StagingAnalyzer.Analyze(Agent(MachineKind.StandAlone), Server(domain: "WORKGROUP"), true);
        var plan = StagingFixPlanner.Plan(assessment, Folder, null, "erp-production");

        Assert.Equal(StagingScenario.Workgroup, assessment.Scenario);
        Assert.Equal(NetworkIdentityKind.None, assessment.SeenAsKind);
        Assert.Equal(StagingFixFindings.NoNetworkIdentity, plan.Finding);
        Assert.False(plan.CanApply);
        Assert.Contains(plan.Checklist, c => c.Code == StagingChecklistCodes.ChangeServiceAccount);
    }

    [Fact]
    public void AWorkgroupAgentCannotGrantADomainAccount()
    {
        var assessment = StagingAnalyzer.Analyze(Agent(MachineKind.StandAlone), Server(), true);
        var plan = StagingFixPlanner.Plan(assessment, Folder, null, "erp-production");

        Assert.Equal(StagingScenario.Mixed, assessment.Scenario);
        Assert.Equal(StagingFixFindings.NoNetworkIdentity, plan.Finding);
        Assert.False(plan.CanApply);
    }

    [Fact]
    public void DomainAccountsAreGrantedAsThemselves()
    {
        var assessment = StagingAnalyzer.Analyze(Agent(MachineKind.DomainMember), Server(account: @"CORP\svc-sql"), true);

        Assert.Equal(@"CORP\svc-sql", assessment.SeenAs);
        Assert.Equal(NetworkIdentityKind.Account, assessment.SeenAsKind);
    }

    [Fact]
    public void ADomainMemberOffersTheFolderOnTheDatabaseServerAsTheAlternative()
    {
        var agent = Agent(MachineKind.DomainMember) with { NetworkAccount = @"CORP\BACKUP-01$" };
        var assessment = StagingAnalyzer.Analyze(agent, Server(), true);

        var recommended = StagingFixPlanner.Plan(assessment, Folder, null, "erp-production");
        var alternative = StagingFixPlanner.Plan(assessment, Folder, null, "erp-production", StagingLayout.ServerShare);

        Assert.Equal([StagingLayout.AgentShare, StagingLayout.ServerShare], recommended.Layouts);
        Assert.Equal(StagingLayout.AgentShare, recommended.Layout);
        Assert.Contains(recommended.Checklist, c => c.Code == StagingChecklistCodes.SmbToAgent && c.Arguments["server"] == "erp-sql-01");
        Assert.Equal(StagingLayout.ServerShare, alternative.Layout);
        Assert.Equal(StagingFixFindings.ServerShare, alternative.Finding);
        Assert.False(alternative.CanApply);
        Assert.Empty(alternative.Steps);
        Assert.Equal(@"\\erp-sql-01\laganor-staging\erp-production", alternative.Paths!.AgentDirectory);
        Assert.Equal(@"C:\LaganorStaging\erp-production", alternative.Paths.ServerDirectory);
        Assert.Equal(
            [
                @"New-Item -ItemType Directory -Force -Path 'C:\LaganorStaging\erp-production' | Out-Null",
                @"New-SmbShare -Name 'laganor-staging' -Path 'C:\LaganorStaging' -ChangeAccess 'CORP\BACKUP-01$' | Out-Null",
                @"Grant-SmbShareAccess -Name 'laganor-staging' -AccountName 'CORP\BACKUP-01$' -AccessRight Change -Force | Out-Null",
                @"& icacls.exe 'C:\LaganorStaging\erp-production' /grant 'NT Service\MSSQLSERVER:(OI)(CI)M'",
                @"& icacls.exe 'C:\LaganorStaging\erp-production' /grant 'CORP\BACKUP-01$:(OI)(CI)M'",
            ],
            StagingCommands.Describe(alternative.OtherMachineSteps));
        Assert.Equal(
            [StagingChecklistCodes.RunServerScript, StagingChecklistCodes.SmbToServer, StagingChecklistCodes.UsePaths],
            alternative.Checklist.Select(c => c.Code));
    }

    [Fact]
    public void AnAccountThisMachineCannotFindMovesTheFolderToTheDatabaseServer()
    {
        var agent = Agent(MachineKind.DomainMember) with { NetworkAccount = @"CORP\BACKUP-01$" };
        var assessment = StagingAnalyzer.Analyze(agent, Server(account: @"SALES\svc-sql", domain: "SALES"), true) with { SeenAsKnownHere = false };

        var plan = StagingFixPlanner.Plan(assessment, Folder, null, "erp-production", StagingLayout.AgentShare);
        var suggestion = StagingFixPlanner.SuggestPaths(assessment, Folder);

        Assert.Equal([StagingLayout.ServerShare], plan.Layouts);
        Assert.Equal(StagingLayout.ServerShare, plan.Layout);
        Assert.Equal(StagingChecklistCodes.AccountUnknownHere, plan.Checklist[0].Code);
        Assert.Equal(@"SALES\svc-sql", plan.Checklist[0].Arguments["account"]);
        Assert.Equal(@"\\erp-sql-01\laganor-staging\erp-production", suggestion.AgentDirectory);
        Assert.Equal(@"C:\LaganorStaging\erp-production", suggestion.ServerDirectory);
    }

    [Fact]
    public void AnAccountThisMachineCannotFindWithoutAnIdentityOfItsOwnLeavesTheSteps()
    {
        var assessment = StagingAnalyzer.Analyze(Agent(MachineKind.DomainMember), Server(account: @"SALES\svc-sql", domain: "SALES"), true) with { SeenAsKnownHere = false };

        var plan = StagingFixPlanner.Plan(assessment, Folder, null, "erp-production");

        Assert.Empty(plan.Layouts);
        Assert.Equal(StagingFixFindings.AccountUnknownHere, plan.Finding);
        Assert.Equal(@"SALES\svc-sql", plan.Account);
        Assert.False(plan.CanApply);
    }

    [Fact]
    public void AWorkgroupWithAVirtualServiceAccountReadsFromTheDatabaseServerWithAMirroredLaganorAccount()
    {
        var agent = Agent(MachineKind.StandAlone) with { Account = @"BACKUP-01\laganor", NetworkAccount = @"BACKUP-01\laganor" };
        var assessment = StagingAnalyzer.Analyze(agent, Server(domain: "WORKGROUP"), true);

        var plan = StagingFixPlanner.Plan(assessment, Folder, null, "erp-production");

        Assert.Equal([StagingLayout.ServerShare], plan.Layouts);
        Assert.Equal(@"ERP-SQL-01\laganor", plan.Account);
        Assert.Contains(plan.Checklist, c => c.Code == StagingChecklistCodes.MirrorLaganorAccount && c.Arguments["laganorAccount"] == @"BACKUP-01\laganor");
    }

    [Fact]
    public void AWorkgroupWithVirtualAccountsOnBothSidesSuggestsALocalUserForLaganor()
    {
        var assessment = StagingAnalyzer.Analyze(Agent(MachineKind.StandAlone), Server(domain: "WORKGROUP"), true);

        var plan = StagingFixPlanner.Plan(assessment, Folder, null, "erp-production");

        Assert.Empty(plan.Layouts);
        Assert.Equal(StagingFixFindings.NoNetworkIdentity, plan.Finding);
        Assert.Equal(
            [StagingChecklistCodes.ChangeServiceAccount, StagingChecklistCodes.LaganorAsLocalUser, StagingChecklistCodes.InstallOnServer],
            plan.Checklist.Select(c => c.Code));
    }

    [Fact]
    public void TheLocalFolderIsSharedEvenWhenThePathsPointAtTheDatabaseServer()
    {
        var agent = Agent(MachineKind.DomainMember) with { NetworkAccount = @"CORP\BACKUP-01$" };
        var assessment = StagingAnalyzer.Analyze(agent, Server(), true);

        var plan = StagingFixPlanner.Plan(assessment, @"\\erp-sql-01\laganor-staging\erp-production", @"C:\LaganorStaging\erp-production", "erp-production", StagingLayout.AgentShare, Folder);

        Assert.Equal(Folder, plan.Folder);
        Assert.Equal(@"\\backup-01\laganor-staging\erp-production", plan.Paths!.ServerDirectory);
    }

    [Fact]
    public void OnTheSameMachineTheSuggestedServerPathIsTheFolderItself()
    {
        var assessment = StagingAnalyzer.Analyze(Agent(MachineKind.StandAlone), Server(local: true), true);

        var suggestion = StagingFixPlanner.SuggestPaths(assessment, Folder);

        Assert.Equal(Folder, suggestion.AgentDirectory);
        Assert.Equal(Folder, suggestion.ServerDirectory);
    }

    [Fact]
    public void LinuxAgentsWithAWindowsServerGetAChecklistAPathMappingAndTwoScripts()
    {
        var agent = Agent(MachineKind.Linux, os: HostOperatingSystem.Linux);
        var assessment = StagingAnalyzer.Analyze(agent, Server(), true);
        var plan = StagingFixPlanner.Plan(assessment, "/var/lib/laganor/staging/erp-production", null, "erp-production");

        Assert.Equal(StagingScenario.LinuxAgentWindowsServer, assessment.Scenario);
        Assert.False(plan.CanApply);
        Assert.Equal(StagingFixFindings.BlockedOtherMachine, plan.ApplyBlockedBy);
        Assert.Equal("/mnt/laganor-staging/erp-production", plan.Paths!.AgentDirectory);
        Assert.Equal(@"C:\LaganorStaging\erp-production", plan.Paths.ServerDirectory);
        Assert.Equal(
            [
                @"New-Item -ItemType Directory -Force -Path 'C:\LaganorStaging\erp-production' | Out-Null",
                @"New-SmbShare -Name 'laganor-staging' -Path 'C:\LaganorStaging' -ChangeAccess 'NT Service\MSSQLSERVER' | Out-Null",
                @"Grant-SmbShareAccess -Name 'laganor-staging' -AccountName 'NT Service\MSSQLSERVER' -AccessRight Change -Force | Out-Null",
                @"& icacls.exe 'C:\LaganorStaging\erp-production' /grant 'NT Service\MSSQLSERVER:(OI)(CI)M'",
            ],
            StagingCommands.Describe(plan.OtherMachineSteps));
        Assert.Equal(
            [
                "mkdir -p '/mnt/laganor-staging'",
                "mount -t cifs '" + StagingNames.UncSlashes + "erp-sql-01/laganor-staging' '/mnt/laganor-staging' -o 'credentials=/etc/laganor/cifs-credentials,uid=990,file_mode=0640,dir_mode=0750'",
            ],
            StagingCommands.Describe(plan.Steps));
        Assert.Equal([StagingChecklistCodes.RunOnServer, StagingChecklistCodes.MountShare, StagingChecklistCodes.UsePaths], plan.Checklist.Select(c => c.Code));
    }

    [Fact]
    public void LinuxAgentAndLocalLinuxServerUseAccessControlEntries()
    {
        var agent = Agent(MachineKind.Linux, os: HostOperatingSystem.Linux);
        var assessment = StagingAnalyzer.Analyze(agent, Server(account: "mssql", platform: ServerPlatform.Linux, local: true), true);
        var plan = StagingFixPlanner.Plan(assessment, "/var/lib/laganor/staging/erp", null, "erp");

        Assert.Equal(StagingScenario.LinuxServer, assessment.Scenario);
        Assert.True(plan.CanApply);
        Assert.Equal(
            [
                "mkdir -p '/var/lib/laganor/staging/erp'",
                "setfacl -m 'u:mssql:rwx' '/var/lib/laganor/staging/erp'",
                "setfacl -d -m 'u:mssql:rwx' '/var/lib/laganor/staging/erp'",
                "setfacl -d -m 'u:990:rwx' '/var/lib/laganor/staging/erp'",
            ],
            StagingCommands.Describe(plan.Steps));
        Assert.Equal(
            [
                "setfacl -d -x 'u:990' '/var/lib/laganor/staging/erp'",
                "setfacl -d -x 'u:mssql' '/var/lib/laganor/staging/erp'",
                "setfacl -x 'u:mssql' '/var/lib/laganor/staging/erp'",
            ],
            StagingCommands.DescribeUndo(plan.Steps));
    }

    [Fact]
    public void ContainersNeedABindMountAndOnLinuxTheContainerUser()
    {
        var windows = StagingAnalyzer.Analyze(Agent(MachineKind.StandAlone), Server(platform: ServerPlatform.Linux, container: true, machine: "3f1a2b4c5d6e"), true);
        var windowsPlan = StagingFixPlanner.Plan(windows, Folder, null, "erp-production");
        var linux = StagingAnalyzer.Analyze(Agent(MachineKind.Linux, os: HostOperatingSystem.Linux), Server(platform: ServerPlatform.Linux, container: true), true);
        var linuxPlan = StagingFixPlanner.Plan(linux, "/var/lib/laganor/staging/erp", null, "erp");

        Assert.Equal(StagingScenario.ServerInContainer, windows.Scenario);
        Assert.Equal(ServerLocation.Container, windows.Location);
        Assert.False(windowsPlan.CanApply);
        Assert.Equal("/var/opt/laganor-staging/erp-production", windowsPlan.Paths!.ServerDirectory);
        Assert.Contains(windowsPlan.Checklist, c => c.Code == StagingChecklistCodes.BindMount && c.Arguments["agentRoot"] == @"D:\Laganor\staging");
        Assert.True(linuxPlan.CanApply);
        Assert.Contains(linuxPlan.Steps, s => s.Kind == StagingStepKind.GrantUnixAccess && s.Account == "10001");
    }

    [Fact]
    public void RemoteLinuxServersGetAChecklistOnly()
    {
        var assessment = StagingAnalyzer.Analyze(Agent(MachineKind.DomainMember), Server(account: "mssql", platform: ServerPlatform.Linux), true);
        var plan = StagingFixPlanner.Plan(assessment, Folder, null, "erp-production");

        Assert.Equal(StagingScenario.LinuxServer, assessment.Scenario);
        Assert.False(plan.CanApply);
        Assert.Equal(StagingFixFindings.LinuxServer, plan.Finding);
    }

    [Theory]
    [InlineData(@"NT Service\MSSQLSERVER", true)]
    [InlineData(@"NT SERVICE\MSSQL$SQLEXPRESS", true)]
    [InlineData("LocalSystem", true)]
    [InlineData(@"NT AUTHORITY\NETWORK SERVICE", true)]
    [InlineData(@"NT AUTHORITY\LOCAL SERVICE", false)]
    [InlineData(@"CORP\svc-sql", false)]
    public void VirtualAndMachineAccountsAreRecognised(string account, bool expected)
        => Assert.Equal(expected, WindowsAccounts.IsVirtualOrMachine(account));
}
