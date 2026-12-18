using System.Text;
using Laganor.Core.Staging;
using Xunit;

namespace Laganor.Core.Tests.Staging;

public sealed class StagingShareScriptTests
{
    private static readonly StagingShareScriptText _text = new()
    {
        Checking = "Checks that this is {0} and that {1} runs.",
        WrongMachine = "This is {0}, not {1}.",
        ServiceMissing = "{0} is missing.",
        DomainController = "Domain controller.",
        ShareTaken = "{0} points to {1}.",
        PasswordCleared = "Download a new script.",
        CreatingUser = "Creates the local user {0}.",
        UsingAccount = "Uses the account {0}.",
        CreatingFolder = "Creates the folder {0}.",
        Sharing = "Shares it as {0}.",
        EncryptionUnavailable = "No encryption.",
        Firewall = "Allows TCP 445 from {0}.",
        FirewallSkipped = "Leaves the firewall as it is.",
        Testing = "Tests the share.",
        TestFailed = "The test failed: {0}",
        Done = "Ready: {0}",
        Undone = "Removed. {0} stays.",
    };

    private static StagingShareSetup Setup(StagingShareAccountMode mode = StagingShareAccountMode.LocalUser) => new()
    {
        MachineName = "SERVER",
        ServiceName = "MSSQLSERVER",
        ServerRoot = @"C:\LaganorStaging",
        SourceFolder = @"C:\LaganorStaging\erp",
        ShareName = StagingShareSetup.DefaultShareName,
        Mode = mode,
        Account = mode == StagingShareAccountMode.LocalUser ? StagingShareSetup.DefaultLocalUser : @"CORP\laganor-svc",
        Password = mode == StagingShareAccountMode.LocalUser ? StagingShareScript.NewPassword() : null,
        LaganorAddress = "192.168.1.10",
    };

    [Fact]
    public void TheScriptCarriesEveryValueQuotedAndClearsThePasswordAfterItRuns()
    {
        var setup = Setup();
        var script = StagingShareScript.Render(setup, _text);

        Assert.StartsWith("#Requires -RunAsAdministrator\n", script, StringComparison.Ordinal);
        Assert.Contains("$machine = 'SERVER'", script, StringComparison.Ordinal);
        Assert.Contains("$folder = 'C:\\LaganorStaging\\erp'", script, StringComparison.Ordinal);
        Assert.Contains("$relative = 'erp'", script, StringComparison.Ordinal);
        Assert.Contains("$password = '" + setup.Password + "'", script, StringComparison.Ordinal);
        Assert.Contains("$laganorAddress = '192.168.1.10'", script, StringComparison.Ordinal);
        Assert.Contains("Write-Host '[1/6] Checks that this is SERVER and that MSSQLSERVER runs.'", script, StringComparison.Ordinal);
        Assert.Contains("$content.Replace($password, '')", script, StringComparison.Ordinal);
        Assert.Contains("-EncryptData $true", script, StringComparison.Ordinal);
        Assert.Equal(2, script.Split(setup.Password!).Length);
    }

    [Fact]
    public void AnExistingAccountGetsNoPasswordAndNoNewUser()
    {
        var script = StagingShareScript.Render(Setup(StagingShareAccountMode.ExistingAccount), _text);

        Assert.Contains("$localAccount = $false", script, StringComparison.Ordinal);
        Assert.Contains("$account = 'CORP\\laganor-svc'", script, StringComparison.Ordinal);
        Assert.Contains("$password = ''", script, StringComparison.Ordinal);
        Assert.Contains("[2/6] Uses the account CORP\\laganor-svc.", script, StringComparison.Ordinal);
    }

    [Fact]
    public void AnExistingAccountMayBeGivenAsUserAtDomain()
    {
        var script = StagingShareScript.Render(Setup(StagingShareAccountMode.ExistingAccount) with { Account = "laganor-svc@corp.example.com" }, _text);

        Assert.Contains("$account = 'laganor-svc@corp.example.com'", script, StringComparison.Ordinal);
        Assert.Contains("$localAccount = $false", script, StringComparison.Ordinal);
    }

    [Fact]
    public void TranslatedTextWithQuotesStaysInsideItsString()
    {
        var script = StagingShareScript.Render(Setup(), _text with { Testing = "Tests the share; it's done" });

        Assert.Contains("'[6/6] Tests the share; it''s done'", script, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("SERVER'; Remove-Item C:\\", "MSSQLSERVER", "laganor-staging", "laganor-staging")]
    [InlineData("SERVER", "MSSQLSERVER; calc", "laganor-staging", "laganor-staging")]
    [InlineData("SERVER", "MSSQLSERVER", "share$(calc)", "laganor-staging")]
    [InlineData("SERVER", "MSSQLSERVER", "laganor-staging", "CORP\\user")]
    [InlineData("SERVER", "MSSQLSERVER", "laganor-staging", "a-very-long-local-user-name")]
    public void UnsafeValuesAreRefused(string machine, string service, string share, string account)
    {
        var setup = Setup() with { MachineName = machine, ServiceName = service, ShareName = share, Account = account };

        Assert.Throws<StagingFixException>(() => StagingShareScript.Render(setup, _text));
    }

    [Fact]
    public void AFolderOutsideTheSharedRootAndABadAddressAreRefused()
    {
        Assert.Throws<StagingFixException>(() => StagingShareScript.Render(Setup() with { SourceFolder = @"D:\Other\erp" }, _text));
        Assert.Throws<StagingFixException>(() => StagingShareScript.Render(Setup() with { LaganorAddress = "1.2.3.4; calc" }, _text));
        Assert.Throws<StagingFixException>(() => StagingShareScript.Render(Setup() with { Password = "short" }, _text));
        Assert.Throws<StagingFixException>(() => StagingShareScript.Render(Setup() with { LaganorAddress = "fe80::1c5c:3259:b0a3:3606%9" }, _text));
    }

    [Theory]
    [InlineData("192.168.1.10", "192.168.1.10")]
    [InlineData(" 192.168.1.10 ", "192.168.1.10")]
    [InlineData("fe80::1c5c:3259:b0a3:3606%9", "fe80::1c5c:3259:b0a3:3606")]
    [InlineData("::ffff:192.168.1.10", "192.168.1.10")]
    [InlineData("2001:db8::10", "2001:db8::10")]
    [InlineData("<local machine>", null)]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void TheAddressSqlServerSawIsWrittenTheWayTheFirewallTakesIt(string? seen, string? expected)
        => Assert.Equal(expected, StagingShareScript.FirewallAddress(seen));

    [Fact]
    public void ALinkLocalAddressReachesTheScriptWithoutItsZone()
    {
        var script = StagingShareScript.Render(Setup() with { LaganorAddress = StagingShareScript.FirewallAddress("fe80::1c5c:3259:b0a3:3606%9") }, _text);

        Assert.Contains("$laganorAddress = 'fe80::1c5c:3259:b0a3:3606'", script, StringComparison.Ordinal);
        Assert.DoesNotContain("fe80::1c5c:3259:b0a3:3606%", script, StringComparison.Ordinal);
    }

    [Fact]
    public void ANamedInstanceUsesItsServiceNameAndTheFileHasAByteOrderMark()
    {
        var script = StagingShareScript.Render(Setup() with { ServiceName = "MSSQL$ERP" }, _text);
        var bytes = StagingShareScript.Encode(script);

        Assert.Contains("$serviceName = 'MSSQL$ERP'", script, StringComparison.Ordinal);
        Assert.Equal(Encoding.UTF8.GetPreamble(), bytes[..3]);
        Assert.Equal("laganor-staging-server.ps1", StagingShareScript.FileName("SERVER"));
    }

    [Fact]
    public void GeneratedPasswordsAreLongAndDifferent()
    {
        var first = StagingShareScript.NewPassword();
        var second = StagingShareScript.NewPassword();

        Assert.Equal(StagingShareScript.PasswordLength, first.Length);
        Assert.NotEqual(first, second);
    }

    [Theory]
    [InlineData(@"C:\", @"C:\erp")]
    [InlineData(@"D:", @"D:\erp")]
    [InlineData(@"C:\Windows", @"C:\Windows\erp")]
    [InlineData(@"c:\program files\Laganor", @"c:\program files\Laganor\erp")]
    [InlineData(@"C:\ProgramData", @"C:\ProgramData\erp")]
    [InlineData(@"C:\Users", @"C:\Users\erp")]
    [InlineData(@"C:\Users\admin", @"C:\Users\admin\erp")]
    [InlineData(@"\\server\share", @"\\server\share\erp")]
    public void ADriveRootOrSystemFolderIsNeverShared(string root, string folder)
    {
        var setup = Setup() with { ServerRoot = root, SourceFolder = folder };

        var ex = Assert.Throws<StagingFixException>(() => StagingShareScript.Render(setup, _text));

        Assert.Contains(ex.Code, new[] { StagingFixCodes.SystemFolder, StagingFixCodes.InvalidName });
    }

    [Theory]
    [InlineData(@"C:\LaganorStaging")]
    [InlineData(@"D:\Backups\Staging")]
    [InlineData(@"C:\Users\admin\Staging")]
    public void AFolderOfItsOwnMayBeShared(string root)
        => Assert.False(StagingNames.IsSystemWindowsFolder(root));

    [Theory]
    [InlineData(@"C:\LaganorStaging", @"C:\LaganorStaging\erp", "erp")]
    [InlineData(@"C:\LaganorStaging\", @"c:\laganorstaging\ERP\daily", @"ERP\daily")]
    [InlineData(@"C:\LaganorStaging", @"C:\LaganorStaging", "")]
    [InlineData("/laganor/staging", "/laganor/staging/erp", "erp")]
    public void TheShareFolderIsThePathBelowTheSharedRoot(string root, string path, string expected)
        => Assert.Equal(expected, StagingPathMap.ShareFolderOf(root, path));

    [Theory]
    [InlineData(@"C:\LaganorStaging", @"D:\LaganorStaging\erp")]
    [InlineData(@"C:\LaganorStaging", @"C:\LaganorStagingOther\erp")]
    [InlineData(@"C:\LaganorStaging", @"C:\LaganorStaging\..\erp")]
    [InlineData("/laganor/staging", "/Laganor/staging/erp")]
    public void APathOutsideTheSharedRootHasNoShareFolder(string root, string path)
        => Assert.Null(StagingPathMap.ShareFolderOf(root, path));
}
