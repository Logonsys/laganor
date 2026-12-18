using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;

namespace Laganor.Platform.Windows;

[SupportedOSPlatform("windows")]
internal static partial class WindowsAdministrators
{
    private const int MaxPreferredLength = -1;

    public static SecurityIdentifier Group { get; } = new(WellKnownSidType.BuiltinAdministratorsSid, null);

    public static bool Contains(SecurityIdentifier account)
    {
        ArgumentNullException.ThrowIfNull(account);
        if (account == Group)
        {
            return true;
        }

        var name = ((NTAccount)Group.Translate(typeof(NTAccount))).Value;
        var status = NetLocalGroupGetMembers(null, name[(name.IndexOf('\\', StringComparison.Ordinal) + 1)..], 0, out var buffer, MaxPreferredLength, out var read, out _, IntPtr.Zero);
        try
        {
            if (status != 0)
            {
                return false;
            }

            for (var i = 0; i < read; i++)
            {
                if (new SecurityIdentifier(Marshal.ReadIntPtr(buffer, i * IntPtr.Size)) == account)
                {
                    return true;
                }
            }

            return false;
        }
        finally
        {
            if (buffer != IntPtr.Zero)
            {
                _ = NetApiBufferFree(buffer);
            }
        }
    }

    public static bool Adopt(DirectoryInfo directory)
    {
        ArgumentNullException.ThrowIfNull(directory);
        if (WindowsAccessPolicy.OwnerOf(directory.GetAccessControl(AccessControlSections.Owner)) is not { } owner || !Contains(owner))
        {
            return false;
        }

        GiveToGroup(directory);
        foreach (var entry in directory.EnumerateFileSystemInfos("*", SearchOption.AllDirectories))
        {
            var security = entry is DirectoryInfo child
                ? (FileSystemSecurity)child.GetAccessControl(AccessControlSections.Owner)
                : ((FileInfo)entry).GetAccessControl(AccessControlSections.Owner);
            if (WindowsAccessPolicy.OwnerOf(security) is { } entryOwner && entryOwner != Group && Contains(entryOwner))
            {
                GiveToGroup(entry);
            }
        }

        return true;
    }

    private static void GiveToGroup(FileSystemInfo entry)
    {
        if (entry is DirectoryInfo directory)
        {
            var security = new DirectorySecurity();
            security.SetOwner(Group);
            directory.SetAccessControl(security);
        }
        else
        {
            var security = new FileSecurity();
            security.SetOwner(Group);
            ((FileInfo)entry).SetAccessControl(security);
        }
    }

    [LibraryImport("netapi32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int NetLocalGroupGetMembers(string? serverName, string localGroupName, int level, out IntPtr buffer, int preferredMaximumLength, out int entriesRead, out int totalEntries, IntPtr resumeHandle);

    [LibraryImport("netapi32.dll")]
    private static partial int NetApiBufferFree(IntPtr buffer);
}
