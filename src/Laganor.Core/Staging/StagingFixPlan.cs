namespace Laganor.Core.Staging;

public enum StagingShell
{
    PowerShell,
    Posix,
}

public enum StagingStepKind
{
    CreateFolder,
    ShareFolder,
    GrantFolderChange,
    GrantUnixAccess,
    GrantUnixDefaultAccess,
    MountShare,
}

public enum StagingLayout
{
    AgentShare,
    ServerShare,
}

public sealed record StagingStep(StagingStepKind Kind, StagingShell Shell, string Path, string? Account = null, string? ShareName = null, string? Remote = null);

public sealed record StagingChecklistItem(string Code, IReadOnlyDictionary<string, string> Arguments);

public sealed record StagingPathSuggestion(string AgentDirectory, string? ServerDirectory);

public sealed record StagingFixPlan
{
    public required StagingScenario Scenario { get; init; }

    public required string Finding { get; init; }

    public IReadOnlyList<StagingStep> Steps { get; init; } = [];

    public IReadOnlyList<StagingStep> OtherMachineSteps { get; init; } = [];

    public IReadOnlyList<StagingChecklistItem> Checklist { get; init; } = [];

    public StagingPathSuggestion? Paths { get; init; }

    public string? Account { get; init; }

    public string? ShareName { get; init; }

    public string? SharePath { get; init; }

    public string? Folder { get; init; }

    public string? ApplyBlockedBy { get; init; }

    public StagingLayout? Layout { get; init; }

    public IReadOnlyList<StagingLayout> Layouts { get; init; } = [];

    public bool CanApply => ApplyBlockedBy is null && Steps.Count > 0;

    public StagingShell Shell => Steps.Count > 0 ? Steps[0].Shell : OtherMachineSteps.Count > 0 ? OtherMachineSteps[0].Shell : StagingShell.PowerShell;
}

public static class StagingFixFindings
{
    public const string ShareAndGrant = "staging.fix.share-and-grant";
    public const string GrantFolder = "staging.fix.grant-folder";
    public const string GrantUnix = "staging.fix.grant-unix";
    public const string LinuxAgentWindowsServer = "staging.fix.linux-agent-windows-server";
    public const string LinuxServer = "staging.fix.linux-server";
    public const string Container = "staging.fix.container";
    public const string Workgroup = "staging.fix.workgroup";
    public const string Mixed = "staging.fix.mixed";
    public const string NoNetworkIdentity = "staging.fix.no-network-identity";
    public const string ServerShare = "staging.fix.server-share";
    public const string AccountUnknownHere = "staging.fix.account-unknown-here";
    public const string Unknown = "staging.fix.unknown";

    public const string BlockedOtherMachine = "staging.apply-blocked.other-machine";
    public const string BlockedNoIdentity = "staging.apply-blocked.no-identity";
    public const string BlockedUnknown = "staging.apply-blocked.unknown";
    public const string BlockedMirroredAccount = "staging.apply-blocked.mirrored-account";
}

public static class StagingChecklistCodes
{
    public const string RunOnServer = "staging.check.run-on-server";
    public const string MountShare = "staging.check.mount-share";
    public const string UsePaths = "staging.check.use-paths";
    public const string BindMount = "staging.check.bind-mount";
    public const string MirrorAccount = "staging.check.mirror-account";
    public const string ChangeServiceAccount = "staging.check.change-service-account";
    public const string InstallOnServer = "staging.check.install-on-server";
    public const string DomainControllerPolicy = "staging.check.domain-controller-policy";
    public const string LinuxServerShare = "staging.check.linux-server-share";
    public const string SmbToAgent = "staging.check.smb-to-agent";
    public const string SmbToServer = "staging.check.smb-to-server";
    public const string RunServerScript = "staging.check.run-server-script";
    public const string MirrorLaganorAccount = "staging.check.mirror-laganor-account";
    public const string LaganorAsLocalUser = "staging.check.laganor-as-local-user";
    public const string AccountUnknownHere = "staging.check.account-unknown-here";
}

public static class StagingFixPlanner
{
    public static IReadOnlyList<StagingLayout> Layouts(StagingAssessment assessment)
    {
        ArgumentNullException.ThrowIfNull(assessment);
        if (!IsWindowsShareScenario(assessment.Scenario))
        {
            return [];
        }

        var layouts = new List<StagingLayout>();
        if (AgentShareWorks(assessment))
        {
            layouts.Add(StagingLayout.AgentShare);
        }

        if (ServerShareIdentity(assessment) is not null)
        {
            layouts.Add(StagingLayout.ServerShare);
        }

        return layouts;
    }

    public static StagingFixPlan Plan(
        StagingAssessment assessment,
        string agentDirectory,
        string? serverDirectory,
        string sourceId,
        StagingLayout? layout = null,
        string? localAgentDirectory = null)
    {
        ArgumentNullException.ThrowIfNull(assessment);
        ArgumentException.ThrowIfNullOrWhiteSpace(agentDirectory);
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceId);

        var agentWindows = assessment.Agent.OperatingSystem == HostOperatingSystem.Windows;
        var folder = LocalFolder(agentDirectory, localAgentDirectory);
        var shareRoot = ParentOf(folder, agentWindows);
        var leaf = LeafOf(folder, agentWindows);
        var host = assessment.Agent.HostName.ToLowerInvariant();
        var share = assessment.ShareName;
        var account = assessment.SeenAs;

        switch (assessment.Scenario)
        {
            case StagingScenario.SameMachine when account is not null:
                return new StagingFixPlan
                {
                    Scenario = assessment.Scenario,
                    Finding = StagingFixFindings.GrantFolder,
                    Account = account,
                    Folder = folder,
                    Steps = [new(StagingStepKind.GrantFolderChange, StagingShell.PowerShell, folder, account)],
                    Paths = new StagingPathSuggestion(folder, null),
                };

            case StagingScenario.DomainMember or StagingScenario.DomainController or StagingScenario.Workgroup or StagingScenario.Mixed:
                {
                    var layouts = Layouts(assessment);
                    StagingLayout? chosen = layout is { } wanted && layouts.Contains(wanted) ? wanted : layouts.Count > 0 ? layouts[0] : null;
                    var plan = chosen switch
                    {
                        StagingLayout.AgentShare => AgentSharePlan(assessment, folder, shareRoot, leaf, host, share, account!),
                        StagingLayout.ServerShare => ServerSharePlan(assessment, leaf, share),
                        _ => NoLayoutPlan(assessment, folder),
                    };
                    return plan with { Layout = chosen, Layouts = layouts };
                }

            case StagingScenario.LinuxServer when assessment.Location == ServerLocation.ThisMachine && account is not null:
                return UnixGrant(assessment, folder, account, null);

            case StagingScenario.ServerInContainer:
                {
                    var serverPath = StagingNames.ContainerServerRoot + "/" + leaf;
                    var bind = Item(StagingChecklistCodes.BindMount, ("agentRoot", shareRoot), ("serverRoot", StagingNames.ContainerServerRoot));
                    if (agentWindows)
                    {
                        return new StagingFixPlan
                        {
                            Scenario = assessment.Scenario,
                            Finding = StagingFixFindings.Container,
                            Folder = folder,
                            Checklist = [bind, Item(StagingChecklistCodes.UsePaths, ("agentPath", folder), ("serverPath", serverPath))],
                            Paths = new StagingPathSuggestion(folder, serverPath),
                            ApplyBlockedBy = StagingFixFindings.BlockedOtherMachine,
                        };
                    }

                    return UnixGrant(assessment, folder, StagingAnalyzer.ContainerUser, serverPath) with
                    {
                        Finding = StagingFixFindings.Container,
                        Checklist = [bind, Item(StagingChecklistCodes.UsePaths, ("agentPath", folder), ("serverPath", serverPath))],
                    };
                }

            case StagingScenario.LinuxAgentWindowsServer:
                {
                    var server = assessment.Server?.MachineName.ToLowerInvariant() ?? "";
                    var serverFolder = StagingNames.WindowsServerRoot + "\\" + leaf;
                    var agentFolder = StagingNames.LinuxMountRoot + "/" + leaf;
                    var serviceAccount = assessment.WritesAs ?? "";
                    return new StagingFixPlan
                    {
                        Scenario = assessment.Scenario,
                        Finding = StagingFixFindings.LinuxAgentWindowsServer,
                        Account = serviceAccount,
                        Folder = agentFolder,
                        ShareName = share,
                        SharePath = StagingNames.WindowsServerRoot,
                        OtherMachineSteps = serviceAccount.Length == 0
                            ? []
                            :
                            [
                                new(StagingStepKind.CreateFolder, StagingShell.PowerShell, serverFolder),
                                new(StagingStepKind.ShareFolder, StagingShell.PowerShell, StagingNames.WindowsServerRoot, serviceAccount, share),
                                new(StagingStepKind.GrantFolderChange, StagingShell.PowerShell, serverFolder, serviceAccount),
                            ],
                        Steps =
                        [
                            new(StagingStepKind.CreateFolder, StagingShell.Posix, StagingNames.LinuxMountRoot),
                            new(
                                StagingStepKind.MountShare,
                                StagingShell.Posix,
                                StagingNames.LinuxMountRoot,
                                assessment.Agent.UserId?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? assessment.Agent.Account,
                                share,
                                StagingNames.UncSlashes + server + "/" + share),
                        ],
                        Checklist =
                        [
                            Item(StagingChecklistCodes.RunOnServer, ("server", server), ("serverRoot", StagingNames.WindowsServerRoot), ("share", share), ("account", serviceAccount)),
                            Item(StagingChecklistCodes.MountShare, ("remote", UncPath(server, share, null).Replace('\\', '/')), ("agentRoot", StagingNames.LinuxMountRoot), ("account", assessment.Agent.Account)),
                            Item(StagingChecklistCodes.UsePaths, ("agentPath", agentFolder), ("serverPath", serverFolder)),
                        ],
                        Paths = new StagingPathSuggestion(agentFolder, serverFolder),
                        ApplyBlockedBy = StagingFixFindings.BlockedOtherMachine,
                    };
                }

            case StagingScenario.LinuxServer:
                return new StagingFixPlan
                {
                    Scenario = assessment.Scenario,
                    Finding = StagingFixFindings.LinuxServer,
                    Account = assessment.WritesAs,
                    Folder = folder,
                    Checklist =
                    [
                        Item(StagingChecklistCodes.LinuxServerShare, ("server", assessment.Server?.MachineName ?? ""), ("account", assessment.WritesAs ?? "")),
                        Item(StagingChecklistCodes.InstallOnServer, ("server", assessment.Server?.MachineName ?? "")),
                    ],
                    ApplyBlockedBy = StagingFixFindings.BlockedOtherMachine,
                };

            default:
                return new StagingFixPlan
                {
                    Scenario = assessment.Scenario,
                    Finding = StagingFixFindings.Unknown,
                    Folder = folder,
                    ApplyBlockedBy = StagingFixFindings.BlockedUnknown,
                };
        }
    }

    public static StagingPathSuggestion SuggestPaths(StagingAssessment assessment, string agentDirectory, string? localAgentDirectory = null)
    {
        ArgumentNullException.ThrowIfNull(assessment);
        ArgumentException.ThrowIfNullOrWhiteSpace(agentDirectory);
        var agentWindows = assessment.Agent.OperatingSystem == HostOperatingSystem.Windows;
        var folder = LocalFolder(agentDirectory, localAgentDirectory);
        var leaf = LeafOf(folder, agentWindows);
        return assessment.Scenario switch
        {
            StagingScenario.DomainMember or StagingScenario.DomainController or StagingScenario.Workgroup or StagingScenario.Mixed
                when Layouts(assessment) is [StagingLayout.ServerShare, ..]
                => new(UncPath(assessment.Server!.MachineName.ToLowerInvariant(), assessment.ShareName, leaf), StagingNames.WindowsServerRoot + "\\" + leaf),
            StagingScenario.DomainMember or StagingScenario.DomainController or StagingScenario.Workgroup or StagingScenario.Mixed
                => new(folder, UncPath(assessment.Agent.HostName.ToLowerInvariant(), assessment.ShareName, leaf)),
            StagingScenario.SameMachine => new(folder, folder),
            StagingScenario.LinuxServer when assessment.Location == ServerLocation.ThisMachine => new(folder, folder),
            StagingScenario.ServerInContainer => new(folder, StagingNames.ContainerServerRoot + "/" + leaf),
            StagingScenario.LinuxAgentWindowsServer => new(StagingNames.LinuxMountRoot + "/" + leaf, StagingNames.WindowsServerRoot + "\\" + leaf),
            _ => new(folder, null),
        };
    }

    private static bool IsWindowsShareScenario(StagingScenario scenario)
        => scenario is StagingScenario.DomainMember or StagingScenario.DomainController or StagingScenario.Workgroup or StagingScenario.Mixed;

    private static bool AgentShareWorks(StagingAssessment assessment)
        => assessment.SeenAs is not null
           && assessment.SeenAsKind != NetworkIdentityKind.None
           && (assessment.Agent.InDomain || assessment.SeenAsKind == NetworkIdentityKind.MirroredLocalAccount)
           && !UnknownHere(assessment);

    private static bool UnknownHere(StagingAssessment assessment)
        => assessment.SeenAsKind is NetworkIdentityKind.Account or NetworkIdentityKind.MachineAccount && assessment.SeenAsKnownHere == false;

    private static (string Account, bool Mirrored)? ServerShareIdentity(StagingAssessment assessment)
    {
        var network = assessment.Agent.NetworkAccount;
        if (assessment.WritesAs is null || assessment.Server is not { MachineName.Length: > 0 } server || string.IsNullOrWhiteSpace(network))
        {
            return null;
        }

        if (WindowsAccounts.IsLocalAccount(network, assessment.Agent.HostName))
        {
            var (_, name) = WindowsAccounts.Split(network);
            return (server.MachineName.ToUpperInvariant() + "\\" + name, true);
        }

        return WindowsAccounts.IsRealDomain(server.Domain, server.MachineName) ? (network, false) : null;
    }

    private static StagingFixPlan AgentSharePlan(StagingAssessment assessment, string folder, string shareRoot, string leaf, string host, string share, string account)
    {
        var checklist = new List<StagingChecklistItem>();
        string? blocked = null;
        var finding = StagingFixFindings.ShareAndGrant;
        if (assessment.Scenario == StagingScenario.DomainController)
        {
            checklist.Add(Item(StagingChecklistCodes.DomainControllerPolicy, ("account", account)));
        }

        if (assessment.SeenAsKind == NetworkIdentityKind.MirroredLocalAccount)
        {
            finding = assessment.Scenario == StagingScenario.Mixed ? StagingFixFindings.Mixed : StagingFixFindings.Workgroup;
            checklist.Add(Item(StagingChecklistCodes.MirrorAccount, ("account", account), ("serviceAccount", assessment.WritesAs ?? ""), ("server", assessment.Server?.MachineName ?? "")));
            blocked = assessment.Agent.Kind == Platform.MachineKind.DomainController ? StagingFixFindings.BlockedMirroredAccount : null;
        }

        var serverPath = UncPath(host, share, leaf);
        checklist.Add(Item(StagingChecklistCodes.SmbToAgent, ("server", assessment.Server?.MachineName.ToLowerInvariant() ?? "")));
        checklist.Add(Item(StagingChecklistCodes.UsePaths, ("agentPath", folder), ("serverPath", serverPath)));
        return new StagingFixPlan
        {
            Scenario = assessment.Scenario,
            Finding = finding,
            Account = account,
            Folder = folder,
            ShareName = share,
            SharePath = shareRoot,
            Steps =
            [
                new(StagingStepKind.CreateFolder, StagingShell.PowerShell, folder),
                new(StagingStepKind.ShareFolder, StagingShell.PowerShell, shareRoot, account, share),
                new(StagingStepKind.GrantFolderChange, StagingShell.PowerShell, folder, account),
            ],
            Checklist = checklist,
            Paths = new StagingPathSuggestion(folder, serverPath),
            ApplyBlockedBy = blocked,
        };
    }

    private static StagingFixPlan ServerSharePlan(StagingAssessment assessment, string leaf, string share)
    {
        var (laganor, mirrored) = ServerShareIdentity(assessment)!.Value;
        var server = assessment.Server!.MachineName.ToLowerInvariant();
        var writesAs = assessment.WritesAs!;
        var serverFolder = StagingNames.WindowsServerRoot + "\\" + leaf;
        var agentFolder = UncPath(server, share, leaf);
        var checklist = new List<StagingChecklistItem>();
        if (UnknownHere(assessment))
        {
            checklist.Add(Item(StagingChecklistCodes.AccountUnknownHere, ("account", assessment.SeenAs!), ("server", server)));
        }

        checklist.Add(Item(StagingChecklistCodes.RunServerScript, ("server", server), ("serverRoot", StagingNames.WindowsServerRoot), ("share", share), ("account", laganor), ("serviceAccount", writesAs)));
        if (mirrored)
        {
            checklist.Add(Item(StagingChecklistCodes.MirrorLaganorAccount, ("account", laganor), ("laganorAccount", assessment.Agent.NetworkAccount!), ("server", server)));
        }

        checklist.Add(Item(StagingChecklistCodes.SmbToServer, ("server", server)));
        checklist.Add(Item(StagingChecklistCodes.UsePaths, ("agentPath", agentFolder), ("serverPath", serverFolder)));
        return new StagingFixPlan
        {
            Scenario = assessment.Scenario,
            Finding = StagingFixFindings.ServerShare,
            Account = laganor,
            Folder = serverFolder,
            ShareName = share,
            SharePath = StagingNames.WindowsServerRoot,
            OtherMachineSteps =
            [
                new(StagingStepKind.CreateFolder, StagingShell.PowerShell, serverFolder),
                new(StagingStepKind.ShareFolder, StagingShell.PowerShell, StagingNames.WindowsServerRoot, laganor, share),
                new(StagingStepKind.GrantFolderChange, StagingShell.PowerShell, serverFolder, writesAs),
                new(StagingStepKind.GrantFolderChange, StagingShell.PowerShell, serverFolder, laganor),
            ],
            Checklist = checklist,
            Paths = new StagingPathSuggestion(agentFolder, serverFolder),
            ApplyBlockedBy = StagingFixFindings.BlockedOtherMachine,
        };
    }

    private static StagingFixPlan NoLayoutPlan(StagingAssessment assessment, string folder)
    {
        var server = assessment.Server?.MachineName ?? "";
        var unknownHere = UnknownHere(assessment);
        var checklist = new List<StagingChecklistItem>
        {
            Item(StagingChecklistCodes.ChangeServiceAccount, ("serviceAccount", assessment.WritesAs ?? ""), ("server", server)),
        };
        if (!unknownHere && assessment.WritesAs is not null && string.IsNullOrWhiteSpace(assessment.Agent.NetworkAccount))
        {
            checklist.Add(Item(StagingChecklistCodes.LaganorAsLocalUser, ("server", server)));
        }

        checklist.Add(Item(StagingChecklistCodes.InstallOnServer, ("server", server)));
        return new StagingFixPlan
        {
            Scenario = assessment.Scenario,
            Finding = unknownHere ? StagingFixFindings.AccountUnknownHere : StagingFixFindings.NoNetworkIdentity,
            Account = unknownHere ? assessment.SeenAs : assessment.WritesAs,
            Folder = folder,
            Checklist = checklist,
            ApplyBlockedBy = StagingFixFindings.BlockedNoIdentity,
        };
    }

    private static string LocalFolder(string agentDirectory, string? localAgentDirectory)
    {
        var folder = agentDirectory.TrimEnd('\\', '/');
        return folder.StartsWith("\\\\", StringComparison.Ordinal) && !string.IsNullOrWhiteSpace(localAgentDirectory)
            ? localAgentDirectory.TrimEnd('\\', '/')
            : folder;
    }

    private static StagingFixPlan UnixGrant(StagingAssessment assessment, string folder, string account, string? serverPath)
        => new()
        {
            Scenario = assessment.Scenario,
            Finding = StagingFixFindings.GrantUnix,
            Account = account,
            Folder = folder,
            Steps =
            [
                new(StagingStepKind.CreateFolder, StagingShell.Posix, folder),
                new(StagingStepKind.GrantUnixAccess, StagingShell.Posix, folder, account),
                new(StagingStepKind.GrantUnixDefaultAccess, StagingShell.Posix, folder, account),
                new(StagingStepKind.GrantUnixDefaultAccess, StagingShell.Posix, folder, assessment.Agent.UserId?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? assessment.Agent.Account),
            ],
            Paths = new StagingPathSuggestion(folder, serverPath),
        };

    private static StagingChecklistItem Item(string code, params (string Key, string Value)[] arguments)
        => new(code, arguments.ToDictionary(a => a.Key, a => a.Value, StringComparer.Ordinal));

    private static string UncPath(string host, string share, string? leaf)
        => "\\\\" + host + "\\" + share + (leaf is null ? "" : "\\" + leaf);

    private static string ParentOf(string folder, bool windows)
    {
        var separator = windows ? '\\' : '/';
        var index = folder.LastIndexOf(separator);
        if (index <= 0)
        {
            return folder;
        }

        var parent = folder[..index];
        return windows && parent.Length == 2 && parent[1] == ':' ? parent + "\\" : parent;
    }

    private static string LeafOf(string folder, bool windows)
    {
        var separator = windows ? '\\' : '/';
        var index = folder.LastIndexOf(separator);
        return index < 0 ? folder : folder[(index + 1)..];
    }
}
