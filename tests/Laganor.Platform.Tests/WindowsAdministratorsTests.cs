using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using Laganor.Platform.Windows;
using Xunit;

namespace Laganor.Platform.Tests;

public sealed class WindowsAdministratorsTests
{
    [Fact]
    [SupportedOSPlatform("windows")]
    public void TheGroupAndItsMembersAreAdministratorsAndServicesAreNot()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Local groups exist only on Windows.");

        Assert.True(WindowsAdministrators.Contains(WindowsAdministrators.Group));
        Assert.False(WindowsAdministrators.Contains(new SecurityIdentifier(WellKnownSidType.LocalServiceSid, null)));
        Assert.False(WindowsAdministrators.Contains(new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null)));
    }

    [Fact]
    [SupportedOSPlatform("windows")]
    public void ADirectoryAnAdministratorOwnsIsGivenToTheGroupWithItsFiles()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Owners are Windows security descriptors here.");
        using var identity = WindowsIdentity.GetCurrent();
        Assert.SkipUnless(identity.User is { } user && WindowsAdministrators.Contains(user) && new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator), "Needs an elevated member of the Administrators group.");
        var directory = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "laganor-tests", Guid.NewGuid().ToString("N")));
        try
        {
            var file = new FileInfo(Path.Combine(directory.FullName, "laganor.db"));
            File.WriteAllText(file.FullName, "x");
            var mine = new DirectorySecurity();
            mine.SetOwner(identity.User!);
            directory.SetAccessControl(mine);
            var mineFile = new FileSecurity();
            mineFile.SetOwner(identity.User!);
            file.SetAccessControl(mineFile);

            Assert.True(WindowsAdministrators.Adopt(directory));

            Assert.Equal(WindowsAdministrators.Group, directory.GetAccessControl(AccessControlSections.Owner).GetOwner(typeof(SecurityIdentifier)));
            Assert.Equal(WindowsAdministrators.Group, file.GetAccessControl(AccessControlSections.Owner).GetOwner(typeof(SecurityIdentifier)));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }
}
