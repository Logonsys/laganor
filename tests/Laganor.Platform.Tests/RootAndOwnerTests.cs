using System.Diagnostics;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using Laganor.Core;
using Laganor.Core.Platform;
using Laganor.Core.Secrets;
using Laganor.Platform.Unix;
using Laganor.Platform.Windows;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Laganor.Platform.Tests;

[SupportedOSPlatform("windows")]
public sealed class WindowsRootAndOwnerTests : IDisposable
{
    private const string WindowsOnly = "Windows ACLs and owners exist only on Windows; the Unix equivalent is covered by UnixRootAndOwnerTests.";
    private const string Elevated = "The process runs elevated, so new directories are owned by Administrators, which is always trusted.";
    private const string GivesAway = "Giving a directory to an account that is not an administrator needs an elevated administrator.";

    private static readonly SecurityIdentifier _users = new(WellKnownSidType.BuiltinUsersSid, null);

    private readonly TempDirectory _temp = new();

    public void Dispose() => _temp.Dispose();

    private string Root => Path.Combine(_temp.Path, "home");

    private string Private => Path.Combine(Root, AppPaths.PrivateDirectoryName);

    [Fact]
    public void TheRootGetsAnExplicitAclWithoutCreateRightsForUsers()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);

        Layout(new WindowsDataDirectoryHardening()).Prepare();

        var security = new DirectoryInfo(Root).GetAccessControl();
        Assert.True(security.AreAccessRulesProtected);
        var rules = security.GetAccessRules(includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier)).OfType<FileSystemAccessRule>().ToList();
        Assert.All(rules, r => Assert.Equal(AccessControlType.Allow, r.AccessControlType));
        Assert.All(rules, r => Assert.False(r.IsInherited));
        Assert.Equal(FileSystemRights.FullControl, Rights(rules, WellKnownSidType.LocalSystemSid));
        Assert.Equal(FileSystemRights.FullControl, Rights(rules, WellKnownSidType.BuiltinAdministratorsSid));
        var users = Rights(rules, WellKnownSidType.BuiltinUsersSid);
        Assert.Equal(FileSystemRights.ReadAndExecute | FileSystemRights.Synchronize, users);
        const FileSystemRights Writes = FileSystemRights.CreateDirectories | FileSystemRights.CreateFiles | FileSystemRights.WriteData
            | FileSystemRights.AppendData | FileSystemRights.Delete | FileSystemRights.ChangePermissions | FileSystemRights.TakeOwnership;
        Assert.Equal((FileSystemRights)0, users & Writes);
        Assert.DoesNotContain(rules, r => r.IdentityReference.Value == new SecurityIdentifier(WellKnownSidType.WorldSid, null).Value);
        Assert.DoesNotContain(rules, r => r.IdentityReference.Value == new SecurityIdentifier(WellKnownSidType.AuthenticatedUserSid, null).Value);
        Assert.True(new WindowsDataDirectoryHardening().Check(Private).IsHardened);
    }

    [Fact]
    public void AnExistingRootIsLeftAlone()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        Directory.CreateDirectory(Root);

        Layout(new WindowsDataDirectoryHardening()).Prepare();

        Assert.False(new DirectoryInfo(Root).GetAccessControl().AreAccessRulesProtected);
    }

    [Fact]
    public void APrivateDirectoryCreatedByLaganorHasATrustedOwner()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        var layout = Layout(new WindowsDataDirectoryHardening());

        layout.Prepare();

        Assert.DoesNotContain(layout.RequireTrustedOwner().Findings, f => f.Code == HardeningFindings.WrongOwner);
    }

    [Fact]
    public void APrivateDirectoryOwnedByAnUntrustedAccountIsReportedRefusedAndLeftUnchanged()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        Directory.CreateDirectory(Private);
        Assert.SkipUnless(GiveTo(Private, _users), GivesAway);
        var hardening = new WindowsDataDirectoryHardening([], trustCurrentAccountAsOwner: false);
        var before = new DirectoryInfo(Private).GetAccessControl().GetSecurityDescriptorSddlForm(AccessControlSections.Access);

        var report = hardening.Check(Private);
        var apply = Assert.Throws<DataDirectoryException>(() => hardening.Apply(Private));
        var layout = Assert.Throws<DataDirectoryException>(Layout(hardening).EnsurePrivateDirectory);

        var finding = Assert.Single(report.Findings, f => f.Code == HardeningFindings.WrongOwner);
        Assert.Equal(_users.Translate(typeof(NTAccount)).Value, finding.Arguments[HardeningFindings.OwnerArgument]);
        Assert.Equal(DataDirectoryErrors.ForeignOwner, apply.Code);
        Assert.Equal(DataDirectoryErrors.ForeignOwner, layout.Code);
        Assert.Equal(before, new DirectoryInfo(Private).GetAccessControl().GetSecurityDescriptorSddlForm(AccessControlSections.Access));
    }

    [Fact]
    public void AnAccountListedAsAdditionalIsATrustedOwner()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        Directory.CreateDirectory(Private);
        using var identity = WindowsIdentity.GetCurrent();
        Assert.SkipUnless(OwnerOf(Private) == identity.User, Elevated);

        var report = new WindowsDataDirectoryHardening([identity.User!.Value], trustCurrentAccountAsOwner: false).Check(Private);

        Assert.DoesNotContain(report.Findings, f => f.Code == HardeningFindings.WrongOwner);
    }

    [Fact]
    public void TheVaultIsNotCreatedInAForeignOwnedPrivateDirectory()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        Directory.CreateDirectory(Private);
        Assert.SkipUnless(GiveTo(Private, _users), GivesAway);
        var services = new ServiceCollection()
            .AddSingleton(new AppPaths(Root))
            .AddSingleton<IDataDirectoryHardening>(new WindowsDataDirectoryHardening([], trustCurrentAccountAsOwner: false));
        services.AddLaganorCore();
        services.AddLaganorPlatform();
        services.Configure<SecretVaultOptions>(o => o.Protector = VaultProtectorIds.KeyFile);
        using var provider = services.BuildServiceProvider();

        Assert.Throws<DataDirectoryException>(() => provider.GetRequiredService<ISecretVault>().Initialize());
        Assert.False(File.Exists(Path.Combine(Private, AppPaths.VaultFileName)));
    }

    private static bool GiveTo(string directory, SecurityIdentifier owner)
    {
        var info = new ProcessStartInfo("icacls.exe") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        info.ArgumentList.Add(directory);
        info.ArgumentList.Add("/setowner");
        info.ArgumentList.Add("*" + owner.Value);
        using var process = Process.Start(info) ?? throw new InvalidOperationException("icacls did not start.");
        var errors = process.StandardError.ReadToEndAsync();
        _ = process.StandardOutput.ReadToEnd();
        _ = errors.GetAwaiter().GetResult();
        process.WaitForExit();
        return process.ExitCode == 0 && OwnerOf(directory) == owner;
    }

    private static SecurityIdentifier? OwnerOf(string directory)
        => new DirectoryInfo(directory).GetAccessControl(AccessControlSections.Owner).GetOwner(typeof(SecurityIdentifier)) as SecurityIdentifier;

    private static FileSystemRights Rights(List<FileSystemAccessRule> rules, WellKnownSidType type)
    {
        var sid = new SecurityIdentifier(type, null).Value;
        return rules.Where(r => r.IdentityReference.Value == sid).Aggregate((FileSystemRights)0, (all, r) => all | r.FileSystemRights);
    }

    private DataDirectoryLayout Layout(IDataDirectoryHardening hardening)
        => new(new AppPaths(Root), hardening, new WindowsStagingDirectoryPermissions());
}

[UnsupportedOSPlatform("windows")]
public sealed class UnixRootAndOwnerTests : IDisposable
{
    private const string UnixOnly = "Unix modes and owners exist only on Unix; the Windows equivalent is covered by WindowsRootAndOwnerTests.";

    private readonly TempDirectory _temp = new();

    public void Dispose() => _temp.Dispose();

    private string Root => Path.Combine(_temp.Path, "home");

    [Fact]
    public void TheRootIsCreatedTraversableButNotWritableByOthers()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), UnixOnly);

        new DataDirectoryLayout(new AppPaths(Root), new UnixDataDirectoryHardening(), new UnixStagingDirectoryPermissions()).Prepare();

        Assert.Equal(UnixDataDirectoryHardening.RootMode, File.GetUnixFileMode(Root));
        Assert.Equal(UnixDataDirectoryHardening.DirectoryMode, File.GetUnixFileMode(Path.Combine(Root, AppPaths.PrivateDirectoryName)));
    }

    [Fact]
    public void ADirectoryOwnedByAnotherAccountIsReportedRefusedAndLeftUnchanged()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), UnixOnly);
        Assert.SkipWhen(Environment.UserName == "root", "Running as root owns nothing foreign that is safe to test against.");
        const string Foreign = "/usr";
        var hardening = new UnixDataDirectoryHardening();
        var before = File.GetUnixFileMode(Foreign);

        var report = hardening.Check(Foreign);
        var ex = Assert.Throws<DataDirectoryException>(() => hardening.Apply(Foreign));

        Assert.Contains(report.Findings, f => f.Code == HardeningFindings.WrongOwner);
        Assert.Equal(DataDirectoryErrors.ForeignOwner, ex.Code);
        Assert.Equal(before, File.GetUnixFileMode(Foreign));
    }
}
