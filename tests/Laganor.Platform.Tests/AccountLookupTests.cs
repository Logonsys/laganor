using System.Runtime.Versioning;
using Laganor.Platform.Machine;
using Xunit;

namespace Laganor.Platform.Tests;

public sealed class AccountLookupTests
{
    [Fact]
    [SupportedOSPlatform("windows")]
    public void WindowsKnowsItsOwnAccountsAndNotAnInventedOne()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Account names are resolved only on Windows.");
        var lookup = new WindowsAccountLookup();

        Assert.True(lookup.IsKnown(@"NT AUTHORITY\SYSTEM"));
        Assert.True(lookup.IsKnown(@"NT SERVICE\TrustedInstaller"));
        Assert.False(lookup.IsKnown(Environment.MachineName + @"\laganor-no-such-user-" + Guid.NewGuid().ToString("N")[..8]));
    }

    [Fact]
    public void OtherSystemsCannotTellWhetherAWindowsAccountExists()
        => Assert.Null(new UnknownAccountLookup().IsKnown(@"CORP\svc-sql"));
}
