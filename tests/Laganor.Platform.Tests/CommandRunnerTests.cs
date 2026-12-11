using Laganor.Platform.Staging;
using Xunit;

namespace Laganor.Platform.Tests;

public sealed class CommandRunnerTests
{
    [Fact]
    public void SystemToolsAreStartedFromTheSystemDirectoryOnWindows()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "System tool resolution applies to Windows only.");

        Assert.Equal(Path.Combine(Environment.SystemDirectory, "icacls.exe"), ProcessCommandRunner.Resolve("icacls"), ignoreCase: true);
        Assert.StartsWith(Environment.SystemDirectory, ProcessCommandRunner.Resolve(StagingFixExecutor.PowerShell), StringComparison.OrdinalIgnoreCase);
        Assert.Equal(@"D:\tools\icacls.exe", ProcessCommandRunner.Resolve(@"D:\tools\icacls.exe"));
        Assert.Equal("not-a-system-tool", ProcessCommandRunner.Resolve("not-a-system-tool"));
    }

    [Fact]
    public void ProgramNamesAreLeftAloneOutsideWindows()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Windows resolves system tools to the system directory.");

        Assert.Equal("setfacl", ProcessCommandRunner.Resolve("setfacl"));
    }
}
