using System.Security.AccessControl;
using System.Security.Principal;
using Laganor.Core.Platform;
using Laganor.Core.Preflight;
using Laganor.Core.Storage;
using Xunit;

namespace Laganor.Storage.FileSystem.Tests;

public sealed class FileSystemConsoleTests : IDisposable
{
    private readonly TempRoot _root = new();

    public void Dispose() => _root.Dispose();

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public void AWindowsFolderGetsAnIcaclsCommandForTheServiceAccountOnly()
    {
        var policy = FileSystemAccessPolicy.Describe(@"D:\Backups\laganor\", @"NT SERVICE\laganord");
        Assert.Equal(
            "icacls \"D:\\Backups\\laganor\" /inheritance:r /grant:r \"NT AUTHORITY\\SYSTEM:(OI)(CI)F\" \"BUILTIN\\Administrators:(OI)(CI)F\" \"NT SERVICE\\laganord:(OI)(CI)M\"\n",
            policy.Content);
        Assert.Equal([FileSystemAccessPolicy.NoteWindows], policy.Notes);
    }

    [Fact]
    public void ANetworkShareAlsoNeedsTheSharePermission()
    {
        var policy = FileSystemAccessPolicy.Describe(@"\\nas\backups\laganor", "CORP\\svc-laganor");
        Assert.Contains(FileSystemAccessPolicy.NoteShare, policy.Notes);
        Assert.StartsWith("icacls \"\\\\nas\\backups\\laganor\"", policy.Content, StringComparison.Ordinal);
    }

    [Fact]
    public void APosixFolderIsOwnedByTheServiceAccountAndClosedToOthers()
    {
        var policy = FileSystemAccessPolicy.Describe("/srv/backups/it's/", "laganor");
        Assert.Equal("chown 'laganor' '/srv/backups/it'\\''s'\nchmod 0700 '/srv/backups/it'\\''s'\n", policy.Content);
        Assert.Equal(FileSystemAccessPolicy.AccountPlaceholder, FileSystemAccessPolicy.Describe("/srv/b", null).Content.Split(' ')[1].Trim('\''));
    }

    [Fact]
    public async Task TheProbeUsesAMebibyteAndTheInspectorReportsBroadWriters()
    {
        var storage = new FileSystemBackupStorage(_root.Path, new FileSystemStorageOptions(), new BroadPlatform(), TimeProvider.System);
        var probe = await storage.ProbeAsync(Token);
        Assert.True(probe.Succeeded);
        Assert.Equal(FileSystemBackupStorage.ProbeSize, probe.ProbeBytes);
        var report = new PreflightReportBuilder();
        await storage.InspectAsync(new StorageInspectionContext(new StorageTarget(), probe), report, Token);
        Assert.Contains(report.Checks, c => c.Finding == StorageFindings.ProtectionNotSupported);
        var permissions = Assert.Single(report.Checks, c => c.Kind == StorageCheckKinds.Permissions);
        Assert.Equal("filesystem.permissions-broad", permissions.Finding);
        Assert.Equal("Everyone", permissions.Arguments![StorageCheckArguments.Reasons]);
        var facts = await storage.ReadProtectionAsync(Token);
        Assert.False(facts.Supported);
        Assert.True(facts.Reachable);
    }

    [Fact]
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    public void TheWindowsPlatformFindsAFolderEveryoneCanWriteTo()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Access control lists of this kind exist only on Windows.");
        var platform = new Laganor.Platform.Storage.WindowsStorageFileSystem();
        Assert.Empty(platform.BroadWriters(_root.Path));
        var directory = new DirectoryInfo(_root.Path);
        var security = directory.GetAccessControl();
        security.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.WorldSid, null), FileSystemRights.Modify, AccessControlType.Allow));
        directory.SetAccessControl(security);
        Assert.Single(platform.BroadWriters(_root.Path));
    }

    [Fact]
    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    public void TheUnixPlatformFindsAFolderOthersCanWriteTo()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Unix file modes do not exist on Windows.");
        var platform = new Laganor.Platform.Storage.UnixStorageFileSystem();
        File.SetUnixFileMode(_root.Path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        Assert.Empty(platform.BroadWriters(_root.Path));
        File.SetUnixFileMode(_root.Path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.OtherWrite | UnixFileMode.OtherExecute);
        Assert.Equal(["others"], platform.BroadWriters(_root.Path));
    }

    private sealed class BroadPlatform : IStorageFileSystem
    {
        public long? TryGetAvailableFreeSpace(string path) => 1_000_000;

        public void RestrictNewDirectory(string path)
        {
        }

        public void RestrictNewFile(string path)
        {
        }

        public IReadOnlyList<string> BroadWriters(string path) => ["Everyone"];
    }
}
