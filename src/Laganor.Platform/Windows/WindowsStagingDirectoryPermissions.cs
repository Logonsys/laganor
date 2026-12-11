using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using Laganor.Core.Platform;
using Laganor.Platform.Internal;

namespace Laganor.Platform.Windows;

[SupportedOSPlatform("windows")]
public sealed class WindowsStagingDirectoryPermissions : IStagingDirectoryPermissions
{
    public void Prepare(string directory, IReadOnlyCollection<string>? additionalPrincipals = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);

        var info = new DirectoryInfo(Path.GetFullPath(directory));
        if (info.Exists)
        {
            if (additionalPrincipals is { Count: > 0 })
            {
                Grant(info, WindowsAccessPolicy.Union([], additionalPrincipals));
            }

            return;
        }

        if (info.Parent is { Exists: false } parent)
        {
            WindowsAccessPolicy.CreateRootDirectory(parent.FullName, WindowsAccessPolicy.RootPrincipals([]));
        }

        var includeCurrentAccount = additionalPrincipals is not { Count: > 0 } || !WindowsAccessPolicy.CurrentProcessIsElevatedAdministrator();
        info.Create(WindowsAccessPolicy.DirectorySecurityFor(
            WindowsAccessPolicy.Union(WindowsAccessPolicy.BasePrincipals(includeCurrentAccount), additionalPrincipals)));
    }

    private static void Grant(DirectoryInfo info, IReadOnlyCollection<SecurityIdentifier> principals)
    {
        var security = info.GetAccessControl(AccessControlSections.Access);
        foreach (var principal in principals)
        {
            security.AddAccessRule(new FileSystemAccessRule(
                principal,
                FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                PropagationFlags.None,
                AccessControlType.Allow));
        }

        info.SetAccessControl(security);
    }

    public StagingDirectoryReport Check(string directory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);

        var info = new DirectoryInfo(Path.GetFullPath(directory));
        if (!info.Exists)
        {
            return StagingDirectoryReport.Missing(info.FullName);
        }

        DirectorySecurity security;
        try
        {
            security = info.GetAccessControl(AccessControlSections.Access);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or InvalidOperationException)
        {
            return StagingProbe.Failed(info.FullName, ex);
        }

        var access = security.GetAccessRules(includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier))
            .OfType<FileSystemAccessRule>()
            .Select(r => new StagingAccessEntry(
                WindowsAccessPolicy.DisplayName((SecurityIdentifier)r.IdentityReference),
                $"{r.AccessControlType}:{r.FileSystemRights}"))
            .Distinct()
            .OrderBy(e => e.Principal, StringComparer.Ordinal)
            .ThenBy(e => e.Access, StringComparer.Ordinal)
            .ToList();
        var inherits = !security.AreAccessRulesProtected;
        return StagingProbe.Report(info.FullName, inherits, access);
    }
}
