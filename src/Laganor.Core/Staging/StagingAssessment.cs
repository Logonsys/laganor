using Laganor.Core.Engines;
using Laganor.Core.Platform;

namespace Laganor.Core.Staging;

public enum StagingScenario
{
    NotRequired,
    Unknown,
    SameMachine,
    DomainMember,
    DomainController,
    Workgroup,
    Mixed,
    ServerInContainer,
    LinuxAgentWindowsServer,
    LinuxServer,
}

public enum ServerLocation
{
    Unknown,
    ThisMachine,
    OtherMachine,
    Container,
}

public enum NetworkIdentityKind
{
    Unknown,
    Local,
    Account,
    MachineAccount,
    MirroredLocalAccount,
    None,
}

public sealed record DatabaseServerFacts
{
    public string MachineName { get; init; } = "";

    public string? Domain { get; init; }

    public ServerPlatform Platform { get; init; }

    public bool? InContainer { get; init; }

    public string? ServiceAccount { get; init; }

    public bool? IsThisMachine { get; init; }

    public static DatabaseServerFacts From(EngineEnvironment environment, bool? isThisMachine)
    {
        ArgumentNullException.ThrowIfNull(environment);
        return new DatabaseServerFacts
        {
            MachineName = environment.MachineName,
            Domain = environment.Domain,
            Platform = environment.Platform,
            InContainer = environment.InContainer,
            ServiceAccount = environment.ServiceAccount,
            IsThisMachine = isThisMachine,
        };
    }
}

public sealed record StagingAssessment
{
    public required StagingScenario Scenario { get; init; }

    public required ServerLocation Location { get; init; }

    public required MachineFacts Agent { get; init; }

    public DatabaseServerFacts? Server { get; init; }

    public string? WritesAs { get; init; }

    public string? SeenAs { get; init; }

    public NetworkIdentityKind SeenAsKind { get; init; }

    public string ShareName { get; init; } = StagingNames.DefaultShareName;
}

public static class WindowsAccounts
{
    public const string LocalSystem = "LocalSystem";
    public const string NtAuthority = "NT AUTHORITY";
    public const string NtService = "NT SERVICE";
    public const string Workgroup = "WORKGROUP";

    public static (string? Domain, string Name) Split(string account)
    {
        ArgumentNullException.ThrowIfNull(account);
        var index = account.IndexOf('\\', StringComparison.Ordinal);
        return index < 0 ? (null, account.Trim()) : (account[..index].Trim(), account[(index + 1)..].Trim());
    }

    public static bool IsVirtualOrMachine(string account)
    {
        var (domain, name) = Split(account);
        if (string.Equals(name, LocalSystem, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (string.Equals(domain, NtService, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return string.Equals(domain, NtAuthority, StringComparison.OrdinalIgnoreCase)
               && (name.Equals("SYSTEM", StringComparison.OrdinalIgnoreCase)
                   || name.Equals("NETWORK SERVICE", StringComparison.OrdinalIgnoreCase)
                   || name.Equals("NetworkService", StringComparison.OrdinalIgnoreCase));
    }

    public static bool IsLocalService(string account)
    {
        var (domain, name) = Split(account);
        return string.Equals(domain, NtAuthority, StringComparison.OrdinalIgnoreCase)
               && (name.Equals("LOCAL SERVICE", StringComparison.OrdinalIgnoreCase) || name.Equals("LocalService", StringComparison.OrdinalIgnoreCase));
    }

    public static bool IsLocalAccount(string account, string machineName)
    {
        var (domain, _) = Split(account);
        return domain is null or "." || string.Equals(domain, machineName, StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsRealDomain(string? domain, string machineName)
        => !string.IsNullOrWhiteSpace(domain)
           && !string.Equals(domain, Workgroup, StringComparison.OrdinalIgnoreCase)
           && !string.Equals(domain, machineName, StringComparison.OrdinalIgnoreCase);

    public static string MachineAccount(string domain, string machineName)
        => domain.ToUpperInvariant() + "\\" + machineName.ToUpperInvariant() + "$";

    public static bool SameDomain(string? left, string? right)
        => !string.IsNullOrWhiteSpace(left) && !string.IsNullOrWhiteSpace(right)
           && (string.Equals(left, right, StringComparison.OrdinalIgnoreCase)
               || string.Equals(FirstLabel(left), FirstLabel(right), StringComparison.OrdinalIgnoreCase));

    private static string FirstLabel(string domain)
    {
        var dot = domain.IndexOf('.', StringComparison.Ordinal);
        return dot < 0 ? domain : domain[..dot];
    }
}

public static class StagingAnalyzer
{
    public static StagingAssessment Analyze(MachineFacts agent, DatabaseServerFacts? server, bool requiresSharedStaging)
    {
        ArgumentNullException.ThrowIfNull(agent);
        if (!requiresSharedStaging)
        {
            return new StagingAssessment { Scenario = StagingScenario.NotRequired, Location = Location(server), Agent = agent, Server = server };
        }

        if (server is null || string.IsNullOrWhiteSpace(server.MachineName))
        {
            return new StagingAssessment { Scenario = StagingScenario.Unknown, Location = ServerLocation.Unknown, Agent = agent, Server = server };
        }

        var location = Location(server);
        var writesAs = string.IsNullOrWhiteSpace(server.ServiceAccount) ? null : server.ServiceAccount.Trim();
        var agentIsWindows = agent.OperatingSystem == HostOperatingSystem.Windows;
        var serverIsLinux = server.Platform == ServerPlatform.Linux;

        if (location == ServerLocation.Container)
        {
            return new StagingAssessment
            {
                Scenario = StagingScenario.ServerInContainer,
                Location = location,
                Agent = agent,
                Server = server,
                WritesAs = writesAs,
                SeenAs = agentIsWindows ? null : ContainerUser,
                SeenAsKind = agentIsWindows ? NetworkIdentityKind.Unknown : NetworkIdentityKind.Account,
            };
        }

        if (location == ServerLocation.ThisMachine)
        {
            return new StagingAssessment
            {
                Scenario = agentIsWindows ? StagingScenario.SameMachine : StagingScenario.LinuxServer,
                Location = location,
                Agent = agent,
                Server = server,
                WritesAs = writesAs,
                SeenAs = writesAs,
                SeenAsKind = writesAs is null ? NetworkIdentityKind.Unknown : NetworkIdentityKind.Local,
            };
        }

        if (serverIsLinux)
        {
            return new StagingAssessment
            {
                Scenario = StagingScenario.LinuxServer,
                Location = location,
                Agent = agent,
                Server = server,
                WritesAs = writesAs,
            };
        }

        if (!agentIsWindows)
        {
            return new StagingAssessment
            {
                Scenario = StagingScenario.LinuxAgentWindowsServer,
                Location = location,
                Agent = agent,
                Server = server,
                WritesAs = writesAs,
                SeenAs = writesAs,
                SeenAsKind = writesAs is null ? NetworkIdentityKind.Unknown : NetworkIdentityKind.Local,
            };
        }

        var serverInDomain = WindowsAccounts.IsRealDomain(server.Domain, server.MachineName);
        var scenario = (agent.InDomain, serverInDomain) switch
        {
            (true, true) => agent.Kind == MachineKind.DomainController ? StagingScenario.DomainController : StagingScenario.DomainMember,
            (false, false) => StagingScenario.Workgroup,
            _ => StagingScenario.Mixed,
        };
        var (seenAs, kind) = NetworkIdentity(writesAs, server, agent, serverInDomain);
        return new StagingAssessment
        {
            Scenario = scenario,
            Location = location,
            Agent = agent,
            Server = server,
            WritesAs = writesAs,
            SeenAs = seenAs,
            SeenAsKind = kind,
        };
    }

    public const string ContainerUser = "10001";

    public static ServerLocation Location(DatabaseServerFacts? server)
    {
        if (server is null)
        {
            return ServerLocation.Unknown;
        }

        if (server.InContainer == true && server.IsThisMachine != true)
        {
            return ServerLocation.Container;
        }

        return server.IsThisMachine switch
        {
            true => ServerLocation.ThisMachine,
            false => ServerLocation.OtherMachine,
            _ => ServerLocation.Unknown,
        };
    }

    private static (string? Account, NetworkIdentityKind Kind) NetworkIdentity(
        string? writesAs,
        DatabaseServerFacts server,
        MachineFacts agent,
        bool serverInDomain)
    {
        if (writesAs is null)
        {
            return (null, NetworkIdentityKind.Unknown);
        }

        if (WindowsAccounts.IsLocalService(writesAs))
        {
            return (null, NetworkIdentityKind.None);
        }

        if (WindowsAccounts.IsVirtualOrMachine(writesAs))
        {
            return serverInDomain
                ? (WindowsAccounts.MachineAccount(DomainLabel(server.Domain!), server.MachineName), NetworkIdentityKind.MachineAccount)
                : (null, NetworkIdentityKind.None);
        }

        if (WindowsAccounts.IsLocalAccount(writesAs, server.MachineName))
        {
            var (_, name) = WindowsAccounts.Split(writesAs);
            return (agent.HostName.ToUpperInvariant() + "\\" + name, NetworkIdentityKind.MirroredLocalAccount);
        }

        return (writesAs, NetworkIdentityKind.Account);
    }

    private static string DomainLabel(string domain)
    {
        var dot = domain.IndexOf('.', StringComparison.Ordinal);
        return dot < 0 ? domain : domain[..dot];
    }
}
