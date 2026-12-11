using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Principal;
using Laganor.Core;
using Laganor.Core.Platform;
using Laganor.Core.Staging;

namespace Laganor.Platform.Machine;

[SupportedOSPlatform("windows")]
public sealed partial class WindowsMachineFacts : IMachineFacts
{
    private const int PrimaryDomainInfoBasic = 1;

    public MachineFacts Describe()
    {
        var (role, domain) = ReadRole();
        var kind = Kind(role);
        var host = Environment.MachineName;
        using var identity = WindowsIdentity.GetCurrent();
        var account = identity.Name;
        var elevated = identity.IsSystem || new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
        return new MachineFacts
        {
            HostName = host,
            Domain = kind is MachineKind.DomainMember or MachineKind.DomainController ? domain : null,
            Kind = kind,
            OperatingSystem = HostOperatingSystem.Windows,
            Account = account,
            NetworkAccount = NetworkAccount(account, kind, domain, host),
            IsElevated = elevated,
        };
    }

    public static MachineKind Kind(int role) => role switch
    {
        1 or 3 => MachineKind.DomainMember,
        4 or 5 => MachineKind.DomainController,
        _ => MachineKind.StandAlone,
    };

    public static string? NetworkAccount(string account, MachineKind kind, string? domain, string host)
    {
        ArgumentNullException.ThrowIfNull(account);
        if (WindowsAccounts.IsLocalService(account))
        {
            return null;
        }

        var inDomain = kind is MachineKind.DomainMember or MachineKind.DomainController && !string.IsNullOrWhiteSpace(domain);
        if (WindowsAccounts.IsVirtualOrMachine(account))
        {
            return inDomain ? WindowsAccounts.MachineAccount(domain!, host) : null;
        }

        return account;
    }

    private static (int Role, string? Domain) ReadRole()
    {
        var status = DsRoleGetPrimaryDomainInformation(null, PrimaryDomainInfoBasic, out var buffer);
        if (status != 0 || buffer == IntPtr.Zero)
        {
            return (0, null);
        }

        try
        {
            var info = Marshal.PtrToStructure<PrimaryDomainInfo>(buffer);
            return (info.MachineRole, info.DomainNameFlat == IntPtr.Zero ? null : Marshal.PtrToStringUni(info.DomainNameFlat));
        }
        finally
        {
            DsRoleFreeMemory(buffer);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PrimaryDomainInfo
    {
        public int MachineRole;
        public uint Flags;
        public IntPtr DomainNameFlat;
        public IntPtr DomainNameDns;
        public IntPtr DomainForestName;
        public Guid DomainGuid;
    }

    [LibraryImport("netapi32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int DsRoleGetPrimaryDomainInformation(string? server, int infoLevel, out IntPtr buffer);

    [LibraryImport("netapi32.dll")]
    private static partial void DsRoleFreeMemory(IntPtr buffer);
}
