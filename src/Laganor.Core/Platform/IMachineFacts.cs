namespace Laganor.Core.Platform;

public enum MachineKind
{
    StandAlone,
    DomainMember,
    DomainController,
    Linux,
    MacOS,
    Container,
}

public sealed record MachineFacts
{
    public required string HostName { get; init; }

    public string? Domain { get; init; }

    public required MachineKind Kind { get; init; }

    public required HostOperatingSystem OperatingSystem { get; init; }

    public required string Account { get; init; }

    public string? NetworkAccount { get; init; }

    public int? UserId { get; init; }

    public bool IsElevated { get; init; }

    public bool InDomain => Kind is MachineKind.DomainMember or MachineKind.DomainController;
}

public interface IMachineFacts
{
    MachineFacts Describe();
}
