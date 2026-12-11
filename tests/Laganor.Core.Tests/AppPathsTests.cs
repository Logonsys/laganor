using Xunit;

namespace Laganor.Core.Tests;

public sealed class AppPathsTests
{
    [Theory]
    [InlineData(HostOperatingSystem.Linux)]
    [InlineData(HostOperatingSystem.MacOS)]
    public void HomeOverrideWinsOnEveryOperatingSystem(HostOperatingSystem operatingSystem)
        => Assert.Equal(
            "/srv/laganor",
            AppPaths.ResolveRootDirectory(" /srv/laganor ", operatingSystem, "/usr/share", "/home/user/.local/share"));

    [Fact]
    public void HomeOverrideWinsOnWindowsWithWindowsSeparators()
    {
        Assert.Equal(@"\srv\laganor", AppPaths.ResolveRootDirectory(" /srv/laganor ", HostOperatingSystem.Windows, @"C:\ProgramData", @"C:\Users\u\AppData\Local"));
        Assert.Equal(@"C:\Users\dev\laganor-home", AppPaths.ResolveRootDirectory("C:/Users/dev/laganor-home", HostOperatingSystem.Windows, @"C:\ProgramData", null));
        Assert.Equal(@"D:\Laganor", AppPaths.ResolveRootDirectory(@"D:\Laganor", HostOperatingSystem.Windows, @"C:\ProgramData", null));
    }

    [Fact]
    public void HomeOverrideKeepsForwardSlashesOutsideWindows()
        => Assert.Equal("/srv/laganor/home", AppPaths.ResolveRootDirectory(" /srv/laganor/home ", HostOperatingSystem.Linux, null, null));

    [Fact]
    public void WindowsDefaultIsUnderProgramData()
        => Assert.Equal(
            Path.Combine("C:\\ProgramData", "Laganor"),
            AppPaths.ResolveRootDirectory(null, HostOperatingSystem.Windows, "C:\\ProgramData", "C:\\Users\\u\\AppData\\Local"));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    public void LinuxDefaultIsVarLibLaganorRegardlessOfSpecialFolders(string? home)
    {
        Assert.Equal("/var/lib/laganor", AppPaths.ResolveRootDirectory(home, HostOperatingSystem.Linux, "/usr/share", "/root/.local/share"));
        Assert.Equal("/var/lib/laganor", AppPaths.ResolveRootDirectory(home, HostOperatingSystem.Linux, null, null));
    }

    [Fact]
    public void MacOSDefaultIsUnderThePerUserApplicationSupportDirectory()
        => Assert.Equal(
            Path.Combine("/Users/dev/Library/Application Support", "Laganor"),
            AppPaths.ResolveRootDirectory(null, HostOperatingSystem.MacOS, "/usr/share", "/Users/dev/Library/Application Support"));

    [Fact]
    public void MissingSpecialFolderIsRejected()
    {
        Assert.Throws<ArgumentException>(() => AppPaths.ResolveRootDirectory(null, HostOperatingSystem.Windows, "", "x"));
        Assert.ThrowsAny<ArgumentException>(() => AppPaths.ResolveRootDirectory(null, HostOperatingSystem.MacOS, "x", null));
    }

    [Fact]
    public void CurrentOperatingSystemMatchesTheRuntime()
    {
        var expected = OperatingSystem.IsWindows()
            ? HostOperatingSystem.Windows
            : OperatingSystem.IsMacOS() ? HostOperatingSystem.MacOS : HostOperatingSystem.Linux;

        Assert.Equal(expected, AppPaths.CurrentOperatingSystem());
    }

    [Theory]
    [InlineData(HostOperatingSystem.Windows, "C:\\ProgramData")]
    [InlineData(HostOperatingSystem.Linux, null)]
    [InlineData(HostOperatingSystem.MacOS, null)]
    public void EveryOperatingSystemGetsTheSameLayoutUnderItsRoot(HostOperatingSystem operatingSystem, string? commonApplicationData)
    {
        var root = AppPaths.ResolveRootDirectory(null, operatingSystem, commonApplicationData, "/Users/dev/Library/Application Support");
        var paths = new AppPaths(root);
        var privateDirectory = Path.Combine(root, "private");

        Assert.Equal(root, paths.RootDirectory);
        Assert.Equal(privateDirectory, paths.PrivateDirectory);
        Assert.Equal(Path.Combine(root, "staging"), paths.StagingDirectory);
        Assert.Equal(Path.Combine(privateDirectory, "secrets.vault"), paths.VaultPath);
        Assert.Equal(Path.Combine(privateDirectory, "vault.key"), paths.DefaultVaultKeyFile);
        Assert.Equal(Path.Combine(privateDirectory, "laganor.db"), paths.DatabasePath);
        Assert.Equal(Path.Combine(privateDirectory, "logs"), paths.LogsDirectory);
        Assert.Equal(Path.Combine(privateDirectory, "locks"), paths.LocksDirectory);
    }

    [Fact]
    public void TheTemporaryDirectoryIsInsideThePrivateDirectory()
    {
        var paths = new AppPaths("base");

        Assert.Equal(Path.Combine(paths.PrivateDirectory, AppPaths.TemporaryDirectoryName), paths.TemporaryDirectory);
        Assert.Equal(paths.PrivateDirectory, Path.GetDirectoryName(paths.TemporaryDirectory));
    }

    [Fact]
    public void StagingIsASiblingOfThePrivateDirectoryAndNotInsideIt()
    {
        var paths = new AppPaths("base");

        Assert.Equal(paths.RootDirectory, Path.GetDirectoryName(paths.StagingDirectory));
        Assert.Equal(paths.RootDirectory, Path.GetDirectoryName(paths.PrivateDirectory));
        Assert.False(paths.StagingDirectory.StartsWith(paths.PrivateDirectory + Path.DirectorySeparatorChar, StringComparison.Ordinal));
        foreach (var privatePath in new[] { paths.VaultPath, paths.DefaultVaultKeyFile, paths.DatabasePath, paths.LogsDirectory, paths.LocksDirectory })
        {
            Assert.Equal(paths.PrivateDirectory, Path.GetDirectoryName(privatePath));
        }
    }

    [Fact]
    public void FromEnvironmentUsesTheLaganorHomeVariableName()
    {
        Assert.Equal("LAGANOR_HOME", AppPaths.HomeEnvironmentVariable);
        Assert.False(string.IsNullOrWhiteSpace(AppPaths.FromEnvironment().RootDirectory));
    }

    [Fact]
    public void EmptyRootDirectoryIsRejected() => Assert.Throws<ArgumentException>(() => new AppPaths(" "));
}
