using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using Laganor.Core;
using Laganor.Core.Platform;
using Laganor.Platform.Unix;
using Laganor.Platform.Windows;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Laganor.Platform.Tests;

public sealed class StagingDirectoryTests : IDisposable
{
    private const string WindowsOnly = "Windows ACLs exist only on Windows; the Unix variant is covered by the Unix staging tests.";
    private const string UnixOnly = "Unix file modes do not exist on Windows; the Windows variant is covered by the Windows staging tests.";

    private readonly TempDirectory _temp = new();

    public void Dispose() => _temp.Dispose();

    private string Target => Path.Combine(_temp.Path, "root", "staging");

    [Fact]
    [SupportedOSPlatform("windows")]
    public void OnWindowsPrepareCreatesAProtectedDirectoryForTheBaseAccountsOnly()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        var staging = new WindowsStagingDirectoryPermissions();

        staging.Prepare(Target);

        var security = new DirectoryInfo(Target).GetAccessControl();
        Assert.True(security.AreAccessRulesProtected);
        using var identity = WindowsIdentity.GetCurrent();
        var expected = new[]
        {
            new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null).Value,
            new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null).Value,
            identity.User!.Value,
        }.Distinct().Order(StringComparer.Ordinal);
        Assert.Equal(
            expected,
            security.GetAccessRules(true, true, typeof(SecurityIdentifier)).OfType<FileSystemAccessRule>()
                .Select(r => r.IdentityReference.Value).Order(StringComparer.Ordinal));

        var report = staging.Check(Target);
        Assert.True(report.Exists);
        Assert.True(report.Writable);
        Assert.False(report.InheritsPermissions);
        Assert.Empty(report.Findings);
        Assert.Contains(report.Access, a => a.Principal == identity.Name);
        Assert.Empty(Directory.GetFileSystemEntries(Target));
    }

    [Fact]
    [SupportedOSPlatform("windows")]
    public void OnWindowsAnAdditionalAccountIsGrantedWhenCreatingAndAddedToAnExistingDirectory()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        const string localService = "S-1-5-19";
        const string networkService = "S-1-5-20";
        var staging = new WindowsStagingDirectoryPermissions();

        staging.Prepare(Target, [localService]);
        staging.Prepare(Target, [networkService]);

        var rules = new DirectoryInfo(Target).GetAccessControl().GetAccessRules(true, true, typeof(SecurityIdentifier)).OfType<FileSystemAccessRule>().ToList();
        Assert.True(new DirectoryInfo(Target).GetAccessControl().AreAccessRulesProtected);
        foreach (var sid in new[] { localService, networkService, new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null).Value })
        {
            Assert.Contains(rules, r => r.IdentityReference.Value == sid && r.FileSystemRights.HasFlag(FileSystemRights.FullControl) && r.AccessControlType == AccessControlType.Allow);
        }
    }

    [Fact]
    [SupportedOSPlatform("windows")]
    public void OnWindowsPrepareLeavesAnExistingDirectoryAlone()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        Directory.CreateDirectory(Target);
        var before = new DirectoryInfo(Target).GetAccessControl().GetSecurityDescriptorSddlForm(AccessControlSections.Access);
        var staging = new WindowsStagingDirectoryPermissions();

        staging.Prepare(Target);
        var report = staging.Check(Target);

        Assert.Equal(before, new DirectoryInfo(Target).GetAccessControl().GetSecurityDescriptorSddlForm(AccessControlSections.Access));
        Assert.True(report.InheritsPermissions);
        Assert.Equal(StagingFindings.InheritsPermissions, Assert.Single(report.Findings).Code);
    }

    [Fact]
    public void AMissingStagingDirectoryIsReported()
    {
        var report = PlatformStaging().Check(Target);

        Assert.False(report.Exists);
        Assert.Equal(StagingFindings.PathMissing, Assert.Single(report.Findings).Code);
    }

    [Fact]
    [UnsupportedOSPlatform("windows")]
    public void OnUnixPrepareCreatesAnOwnerOnlyDirectoryUnderATraversableRoot()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), UnixOnly);
        var staging = new UnixStagingDirectoryPermissions();

        staging.Prepare(Target);

        Assert.Equal((UnixFileMode)Convert.ToInt32("700", 8), File.GetUnixFileMode(Target));
        Assert.NotEqual(UnixFileMode.None, File.GetUnixFileMode(Path.GetDirectoryName(Target)!) & UnixFileMode.OtherExecute);
        var report = staging.Check(Target);
        Assert.True(report.Writable);
        Assert.Empty(report.Findings);
        Assert.Contains(report.Access, a => a.Principal == "other" && a.Access == "---");
    }

    [Fact]
    [UnsupportedOSPlatform("windows")]
    public void OnUnixPrepareLeavesAnExistingDirectoryAlone()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), UnixOnly);
        Directory.CreateDirectory(Target);
        File.SetUnixFileMode(Target, (UnixFileMode)Convert.ToInt32("750", 8));

        new UnixStagingDirectoryPermissions().Prepare(Target);

        Assert.Equal((UnixFileMode)Convert.ToInt32("750", 8), File.GetUnixFileMode(Target));
    }

    [Fact]
    public void TheLayoutHardensOnlyThePrivateDirectory()
    {
        var root = Path.Combine(_temp.Path, "home");
        var paths = new AppPaths(root);
        using var provider = new ServiceCollection().AddSingleton(paths).AddLaganorPlatform()
            .AddSingleton<DataDirectoryLayout>()
            .BuildServiceProvider();
        var layout = provider.GetRequiredService<DataDirectoryLayout>();

        layout.Prepare();
        var report = layout.Check();

        Assert.True(report.Private.IsHardened);
        Assert.True(report.Staging.Exists);
        Assert.True(report.Staging.Writable);
        Assert.Empty(report.Staging.Findings);
        var rootHardening = provider.GetRequiredService<IDataDirectoryHardening>().Check(root);
        Assert.False(rootHardening.IsHardened);
        if (OperatingSystem.IsWindows())
        {
            Assert.True(new DirectoryInfo(root).GetAccessControl().AreAccessRulesProtected);
        }
        else
        {
            Assert.NotEqual(UnixFileMode.None, File.GetUnixFileMode(root) & UnixFileMode.OtherExecute);
            Assert.Equal(UnixFileMode.None, File.GetUnixFileMode(root) & (UnixFileMode.OtherWrite | UnixFileMode.GroupWrite));
        }
    }

    private static IStagingDirectoryPermissions PlatformStaging()
        => new ServiceCollection().AddLaganorPlatform().BuildServiceProvider().GetRequiredService<IStagingDirectoryPermissions>();
}
