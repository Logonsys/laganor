using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using Laganor.Core.Platform;

namespace Laganor.Platform.Windows;

[SupportedOSPlatform("windows")]
internal static class WindowsAccessPolicy
{
    private const string SidPrefix = "S-1-";

    public static SecurityIdentifier[] BasePrincipals(bool includeCurrentAccount = true)
    {
        var principals = new List<SecurityIdentifier>
        {
            new(WellKnownSidType.LocalSystemSid, null),
            new(WellKnownSidType.BuiltinAdministratorsSid, null),
        };

        if (includeCurrentAccount && CurrentUser() is { } user && !principals.Contains(user))
        {
            principals.Add(user);
        }

        return [.. principals];
    }

    public static SecurityIdentifier? CurrentUser()
    {
        using var identity = WindowsIdentity.GetCurrent();
        return identity.User;
    }

    public static bool CurrentProcessIsElevatedAdministrator()
    {
        using var identity = WindowsIdentity.GetCurrent();
        return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
    }

    public static SecurityIdentifier Resolve(string principal)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(principal);

        var trimmed = principal.Trim();
        try
        {
            if (trimmed.StartsWith(SidPrefix, StringComparison.OrdinalIgnoreCase))
            {
                return new SecurityIdentifier(trimmed);
            }

            return (SecurityIdentifier)new NTAccount(trimmed).Translate(typeof(SecurityIdentifier));
        }
        catch (Exception ex) when (ex is IdentityNotMappedException or ArgumentException or SystemException)
        {
            throw new ArgumentException($"The account '{trimmed}' cannot be resolved to a Windows security identifier.", nameof(principal), ex);
        }
    }

    public static SecurityIdentifier[] Union(IEnumerable<SecurityIdentifier> first, IReadOnlyCollection<string>? names)
    {
        var result = new List<SecurityIdentifier>(first);
        foreach (var name in names ?? [])
        {
            var sid = Resolve(name);
            if (!result.Contains(sid))
            {
                result.Add(sid);
            }
        }

        return [.. result];
    }

    public static DirectorySecurity DirectorySecurityFor(IEnumerable<SecurityIdentifier> principals)
    {
        var security = new DirectorySecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        foreach (var principal in principals)
        {
            security.AddAccessRule(new FileSystemAccessRule(
                principal,
                FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                PropagationFlags.None,
                AccessControlType.Allow));
        }

        return security;
    }

    public static SecurityIdentifier[] RootPrincipals(IEnumerable<SecurityIdentifier> trusted)
    {
        var includeCurrentAccount = !CurrentProcessIsElevatedAdministrator();
        return [.. BasePrincipals(includeCurrentAccount).Union(trusted)];
    }

    public static DirectorySecurity RootSecurityFor(IEnumerable<SecurityIdentifier> fullControl)
    {
        var security = DirectorySecurityFor(fullControl);
        security.AddAccessRule(new FileSystemAccessRule(
            new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null),
            FileSystemRights.ReadAndExecute | FileSystemRights.Synchronize,
            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
            PropagationFlags.None,
            AccessControlType.Allow));
        return security;
    }

    public static void CreateRootDirectory(string directory, IEnumerable<SecurityIdentifier> fullControl)
    {
        var info = new DirectoryInfo(Path.GetFullPath(directory));
        if (info.Exists)
        {
            return;
        }

        if (info.Parent is { } parent)
        {
            Directory.CreateDirectory(parent.FullName);
        }

        info.Create(RootSecurityFor(fullControl));
    }

    public static SecurityIdentifier? OwnerOf(FileSystemSecurity security)
        => security.GetOwner(typeof(SecurityIdentifier)) as SecurityIdentifier;

    public static HardeningFinding? InspectOwner(string path, FileSystemSecurity security, IReadOnlyCollection<SecurityIdentifier> expectedOwners)
    {
        var owner = OwnerOf(security);
        if (owner is not null && expectedOwners.Contains(owner))
        {
            return null;
        }

        return HardeningFinding.Create(
            HardeningFindings.WrongOwner,
            (HardeningFindings.PathArgument, path),
            (HardeningFindings.OwnerArgument, owner is null ? "unknown" : DisplayName(owner)));
    }

    public static FileSecurity FileSecurityFor(IEnumerable<SecurityIdentifier> principals)
    {
        var security = new FileSecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        foreach (var principal in principals)
        {
            security.AddAccessRule(new FileSystemAccessRule(principal, FileSystemRights.FullControl, AccessControlType.Allow));
        }

        return security;
    }

    public static bool HasProtectedAcl(string directory)
    {
        try
        {
            var info = new DirectoryInfo(directory);
            return info.Exists && info.GetAccessControl(AccessControlSections.Access).AreAccessRulesProtected;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or InvalidOperationException)
        {
            return false;
        }
    }

    public static List<HardeningFinding> Inspect(
        string path,
        FileSystemSecurity security,
        IReadOnlyCollection<SecurityIdentifier> expected,
        bool requireProtected)
    {
        var findings = new List<HardeningFinding>();
        if (requireProtected && !security.AreAccessRulesProtected)
        {
            findings.Add(HardeningFinding.Create(
                HardeningFindings.InheritsPermissions,
                (HardeningFindings.PathArgument, path)));
        }

        var others = AllowedPrincipals(security)
            .Where(sid => !expected.Contains(sid))
            .Select(DisplayName)
            .Order(StringComparer.Ordinal)
            .ToList();
        if (others.Count > 0)
        {
            findings.Add(HardeningFinding.Create(
                HardeningFindings.OtherAccountsHaveAccess,
                (HardeningFindings.PathArgument, path),
                (HardeningFindings.AccountsArgument, string.Join(", ", others))));
        }

        return findings;
    }

    public static IEnumerable<SecurityIdentifier> AllowedPrincipals(FileSystemSecurity security)
        => security.GetAccessRules(includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier))
            .OfType<FileSystemAccessRule>()
            .Where(r => r.AccessControlType == AccessControlType.Allow)
            .Select(r => (SecurityIdentifier)r.IdentityReference)
            .Distinct();

    public static FileSystemRights RightsFor(FileAccess access) => access switch
    {
        FileAccess.Read => FileSystemRights.Read | FileSystemRights.Synchronize,
        FileAccess.Write => FileSystemRights.Write | FileSystemRights.Synchronize,
        _ => FileSystemRights.Read | FileSystemRights.Write | FileSystemRights.Synchronize,
    };

    public static string DisplayName(SecurityIdentifier sid)
    {
        try
        {
            return sid.Translate(typeof(NTAccount)).Value;
        }
        catch (IdentityNotMappedException)
        {
            return sid.Value;
        }
        catch (SystemException)
        {
            return sid.Value;
        }
    }
}
