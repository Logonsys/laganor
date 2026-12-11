using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using Laganor.Core.Platform;
using Laganor.Platform.Windows;
using Xunit;

namespace Laganor.Platform.Tests;

[SupportedOSPlatform("windows")]
public sealed class WindowsHardeningTests : IDisposable
{
    private const string WindowsOnly = "Windows ACLs exist only on Windows; the Unix equivalent is covered by UnixHardeningTests.";

    private readonly TempDirectory _temp = new();

    public void Dispose() => _temp.Dispose();

    private string Target => Path.Combine(_temp.Path, "data");

    [Fact]
    public void ApplyCreatesTheDirectoryWithExactlyTheExpectedProtectedAcl()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        var hardening = new WindowsDataDirectoryHardening();

        hardening.Apply(Target);

        var security = new DirectoryInfo(Target).GetAccessControl();
        Assert.True(security.AreAccessRulesProtected);
        var rules = security.GetAccessRules(includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier))
            .OfType<FileSystemAccessRule>()
            .ToList();
        Assert.Equal(
            ExpectedSids().Order(StringComparer.Ordinal),
            rules.Select(r => r.IdentityReference.Value).Order(StringComparer.Ordinal));
        Assert.All(rules, rule =>
        {
            Assert.Equal(AccessControlType.Allow, rule.AccessControlType);
            Assert.Equal(FileSystemRights.FullControl, rule.FileSystemRights);
            Assert.Equal(InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, rule.InheritanceFlags);
            Assert.Equal(PropagationFlags.None, rule.PropagationFlags);
            Assert.False(rule.IsInherited);
        });
        Assert.DoesNotContain(rules, r => r.IdentityReference.Value == new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null).Value);
        Assert.DoesNotContain(rules, r => r.IdentityReference.Value == new SecurityIdentifier(WellKnownSidType.AuthenticatedUserSid, null).Value);
        Assert.True(hardening.Check(Target).IsHardened);
    }

    [Fact]
    public void ApplyOnAnExistingDirectoryReplacesItsInheritedAcl()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        Directory.CreateDirectory(Target);
        var hardening = new WindowsDataDirectoryHardening();
        Assert.False(hardening.Check(Target).IsHardened);

        hardening.Apply(Target);

        Assert.True(hardening.Check(Target).IsHardened);
    }

    [Fact]
    public void ChildrenInheritOnlyTheExpectedAccounts()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        var hardening = new WindowsDataDirectoryHardening();
        hardening.Apply(Target);
        var child = Path.Combine(Target, "child.txt");
        File.WriteAllText(child, "x");

        Assert.True(hardening.CheckPrivateFile(child).IsHardened);
    }

    [Fact]
    public void AnExtraAccountIsReportedAsWeaker()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        var hardening = new WindowsDataDirectoryHardening();
        hardening.Apply(Target);
        var info = new DirectoryInfo(Target);
        var security = info.GetAccessControl();
        security.AddAccessRule(new FileSystemAccessRule(
            new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null),
            FileSystemRights.ReadAndExecute,
            AccessControlType.Allow));
        info.SetAccessControl(security);

        var report = hardening.Check(Target);

        var finding = Assert.Single(report.Findings);
        Assert.Equal(HardeningFindings.OtherAccountsHaveAccess, finding.Code);
        Assert.Contains(
            new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null).Translate(typeof(NTAccount)).Value,
            finding.Arguments[HardeningFindings.AccountsArgument],
            StringComparison.OrdinalIgnoreCase);
        Assert.Equal(Core.Preflight.CheckStatus.Warning, report.Status);
    }

    [Fact]
    public void EnabledInheritanceIsReportedAsWeaker()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        var hardening = new WindowsDataDirectoryHardening();
        hardening.Apply(Target);
        var info = new DirectoryInfo(Target);
        var security = info.GetAccessControl();
        security.SetAccessRuleProtection(isProtected: false, preserveInheritance: true);
        info.SetAccessControl(security);

        var codes = hardening.Check(Target).Findings.Select(f => f.Code).ToList();

        Assert.Contains(HardeningFindings.InheritsPermissions, codes);
    }

    [Fact]
    public void CheckDoesNotChangeTheDirectory()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        Directory.CreateDirectory(Target);
        var before = new DirectoryInfo(Target).GetAccessControl().GetSecurityDescriptorSddlForm(AccessControlSections.Access);

        new WindowsDataDirectoryHardening().Check(Target);

        Assert.Equal(before, new DirectoryInfo(Target).GetAccessControl().GetSecurityDescriptorSddlForm(AccessControlSections.Access));
    }

    [Fact]
    public void AMissingDirectoryIsReported()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);

        var report = new WindowsDataDirectoryHardening().Check(Target);

        Assert.Equal(HardeningFindings.PathMissing, Assert.Single(report.Findings).Code);
    }

    [Fact]
    public void PrivateFilesGetAnExplicitProtectedAcl()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        var hardening = new WindowsDataDirectoryHardening();
        var path = Path.Combine(_temp.Path, "private.bin");

        using (var stream = hardening.CreatePrivateFile(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            stream.Write([1, 2, 3]);
            stream.Flush(flushToDisk: true);
        }

        var security = new FileInfo(path).GetAccessControl();
        Assert.True(security.AreAccessRulesProtected);
        Assert.Equal(
            ExpectedSids().Order(StringComparer.Ordinal),
            security.GetAccessRules(true, true, typeof(SecurityIdentifier)).OfType<FileSystemAccessRule>()
                .Select(r => r.IdentityReference.Value).Order(StringComparer.Ordinal));
        Assert.Equal([1, 2, 3], File.ReadAllBytes(path));
        Assert.True(hardening.CheckPrivateFile(path).IsHardened);
    }

    [Fact]
    public void APrivateFileReadableByUsersIsReported()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        var hardening = new WindowsDataDirectoryHardening();
        var path = Path.Combine(_temp.Path, "open.bin");
        File.WriteAllBytes(path, [1]);
        var info = new FileInfo(path);
        var security = info.GetAccessControl();
        security.AddAccessRule(new FileSystemAccessRule(
            new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null),
            FileSystemRights.Read,
            AccessControlType.Allow));
        info.SetAccessControl(security);

        Assert.Contains(hardening.CheckPrivateFile(path).Findings, f => f.Code == HardeningFindings.OtherAccountsHaveAccess);
    }

    private static IEnumerable<string> ExpectedSids()
    {
        using var identity = WindowsIdentity.GetCurrent();
        return new[]
        {
            new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null).Value,
            new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null).Value,
            identity.User!.Value,
        }.Distinct();
    }
}
