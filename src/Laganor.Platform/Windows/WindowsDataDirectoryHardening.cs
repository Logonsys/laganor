using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using Laganor.Core.Platform;
using Laganor.Core.Secrets;
using Microsoft.Extensions.Options;

namespace Laganor.Platform.Windows;

[SupportedOSPlatform("windows")]
public sealed class WindowsDataDirectoryHardening : IDataDirectoryHardening
{
    private const int BufferSize = 4096;

    private readonly SecurityIdentifier[] _trusted;
    private readonly SecurityIdentifier[] _principals;
    private readonly bool _trustCurrentAccountAsOwner;

    public WindowsDataDirectoryHardening()
        : this([])
    {
    }

    public WindowsDataDirectoryHardening(IOptions<SecretVaultOptions> options)
        : this(options?.Value.PrivateDirectoryAccounts ?? throw new ArgumentNullException(nameof(options)))
    {
    }

    internal WindowsDataDirectoryHardening(IReadOnlyCollection<string> trustedAccounts, bool trustCurrentAccountAsOwner = true)
    {
        ArgumentNullException.ThrowIfNull(trustedAccounts);
        _trusted = WindowsAccessPolicy.Union([], trustedAccounts);
        _principals = [.. WindowsAccessPolicy.BasePrincipals().Union(_trusted)];
        _trustCurrentAccountAsOwner = trustCurrentAccountAsOwner;
    }

    public IReadOnlyList<SecurityIdentifier> Principals => _principals;

    public void CreateRoot(string directory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        WindowsAccessPolicy.CreateRootDirectory(directory, WindowsAccessPolicy.RootPrincipals(_trusted));
    }

    public void Apply(string directory, IReadOnlyCollection<string>? additionalPrincipals = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);

        var info = new DirectoryInfo(Path.GetFullPath(directory));
        var security = WindowsAccessPolicy.DirectorySecurityFor(PrincipalsForApply(additionalPrincipals));
        if (!info.Exists)
        {
            if (info.Parent is { Exists: false } parent)
            {
                CreateRoot(parent.FullName);
            }

            info.Create(security);
        }
        else if (WindowsAccessPolicy.InspectOwner(info.FullName, info.GetAccessControl(AccessControlSections.Owner), ExpectedOwners(additionalPrincipals)) is { } finding
                 && !AdoptFromAdministrator(info, finding))
        {
            throw new DataDirectoryException(
                DataDirectoryErrors.ForeignOwner,
                $"{info.FullName} belongs to {finding.Arguments[HardeningFindings.OwnerArgument]}, which is neither an administrator nor one of Laganor's accounts. Remove it or give it to the Administrators group, then try again.");
        }

        info.SetAccessControl(security);
    }

    private static bool AdoptFromAdministrator(DirectoryInfo directory, HardeningFinding finding)
    {
        try
        {
            return WindowsAdministrators.Adopt(directory);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or InvalidOperationException or IOException or PrivilegeNotHeldException)
        {
            throw new DataDirectoryException(
                DataDirectoryErrors.ForeignOwner,
                $"The directory {directory.FullName} is owned by the administrator {finding.Arguments[HardeningFindings.OwnerArgument]} and could not be given to the Administrators group ({ex.Message}). Run this as an administrator.",
                ex);
        }
    }

    public void AllowWrite(string path, IReadOnlyCollection<string> principals)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentNullException.ThrowIfNull(principals);
        var info = new FileInfo(Path.GetFullPath(path));
        var security = info.GetAccessControl(AccessControlSections.Access);
        foreach (var principal in WindowsAccessPolicy.Union([], principals))
        {
            security.AddAccessRule(new FileSystemAccessRule(
                principal,
                FileSystemRights.Write | FileSystemRights.ReadAndExecute | FileSystemRights.Synchronize,
                AccessControlType.Allow));
        }

        info.SetAccessControl(security);
    }

    public HardeningReport Check(string directory, IReadOnlyCollection<string>? additionalPrincipals = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);

        var info = new DirectoryInfo(Path.GetFullPath(directory));
        if (!info.Exists)
        {
            return Missing(info.FullName);
        }

        try
        {
            var security = info.GetAccessControl(AccessControlSections.Access | AccessControlSections.Owner);
            var findings = WindowsAccessPolicy.Inspect(info.FullName, security, Expected(additionalPrincipals), requireProtected: true);
            if (WindowsAccessPolicy.InspectOwner(info.FullName, security, ExpectedOwners(additionalPrincipals)) is { } owner)
            {
                findings.Add(owner);
            }

            return new HardeningReport(info.FullName, findings);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or InvalidOperationException)
        {
            return CheckFailed(info.FullName, ex);
        }
    }

    public HardeningReport CheckPrivateFile(string path, IReadOnlyCollection<string>? additionalPrincipals = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);

        var info = new FileInfo(Path.GetFullPath(path));
        if (!info.Exists)
        {
            return Missing(info.FullName);
        }

        try
        {
            return new HardeningReport(
                info.FullName,
                WindowsAccessPolicy.Inspect(info.FullName, info.GetAccessControl(), Expected(additionalPrincipals), requireProtected: false));
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or InvalidOperationException)
        {
            return CheckFailed(info.FullName, ex);
        }
    }

    public FileStream CreatePrivateFile(string path, FileMode mode, FileAccess access, FileShare share)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);

        var full = Path.GetFullPath(path);
        if (Path.GetDirectoryName(full) is { } parent && WindowsAccessPolicy.HasProtectedAcl(parent))
        {
            return new FileStream(full, mode, access, share, BufferSize);
        }

        return new FileInfo(full).Create(
            mode,
            WindowsAccessPolicy.RightsFor(access),
            share,
            BufferSize,
            FileOptions.None,
            WindowsAccessPolicy.FileSecurityFor(_principals));
    }

    private SecurityIdentifier[] PrincipalsForApply(IReadOnlyCollection<string>? additionalPrincipals)
    {
        if (additionalPrincipals is not { Count: > 0 })
        {
            return _principals;
        }

        var includeCurrentAccount = !WindowsAccessPolicy.CurrentProcessIsElevatedAdministrator();
        return WindowsAccessPolicy.Union(
            WindowsAccessPolicy.BasePrincipals(includeCurrentAccount).Union(_trusted),
            additionalPrincipals);
    }

    private SecurityIdentifier[] Expected(IReadOnlyCollection<string>? additionalPrincipals)
        => additionalPrincipals is { Count: > 0 } ? WindowsAccessPolicy.Union(_principals, additionalPrincipals) : _principals;

    private SecurityIdentifier[] ExpectedOwners(IReadOnlyCollection<string>? additionalPrincipals)
        => WindowsAccessPolicy.Union(
            WindowsAccessPolicy.BasePrincipals(_trustCurrentAccountAsOwner).Union(_trusted),
            additionalPrincipals);

    private static HardeningReport Missing(string path)
        => new(path, [HardeningFinding.Create(HardeningFindings.PathMissing, (HardeningFindings.PathArgument, path))]);

    private static HardeningReport CheckFailed(string path, Exception ex)
        => new(path, [HardeningFinding.Create(
            HardeningFindings.CheckFailed,
            (HardeningFindings.PathArgument, path),
            (HardeningFindings.ReasonArgument, ex.GetType().Name))]);
}
