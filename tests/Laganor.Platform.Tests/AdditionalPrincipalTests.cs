using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using Laganor.Core;
using Laganor.Core.Platform;
using Laganor.Core.Secrets;
using Laganor.Platform.Windows;
using Microsoft.Extensions.Options;
using Xunit;

namespace Laganor.Platform.Tests;

[SupportedOSPlatform("windows")]
public sealed class AdditionalPrincipalTests : IDisposable
{
    private const string WindowsOnly = "Granting additional accounts uses Windows ACLs; on Unix the private directory stays owner-only.";
    private const string NetworkServiceSid = "S-1-5-20";

    private readonly TempDirectory _temp = new();

    public void Dispose() => _temp.Dispose();

    private string Target => Path.Combine(_temp.Path, "private");

    private static SecurityIdentifier NetworkService => new(NetworkServiceSid);

    [Fact]
    public void ApplyGrantsTheAdditionalPrincipalAlongsideTheBaseAccounts()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        var hardening = new WindowsDataDirectoryHardening();

        hardening.Apply(Target, [NetworkServiceSid]);

        var security = new DirectoryInfo(Target).GetAccessControl();
        Assert.True(security.AreAccessRulesProtected);
        var granted = security.GetAccessRules(true, true, typeof(SecurityIdentifier)).OfType<FileSystemAccessRule>()
            .Select(r => r.IdentityReference.Value)
            .Order(StringComparer.Ordinal)
            .ToList();
        Assert.Equal(ExpectedAfterApplyWithAdditional().Order(StringComparer.Ordinal), granted);
    }

    [Fact]
    public void TheCheckTreatsTheAdditionalPrincipalAsExpectedOnlyWhenItIsNamed()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        var hardening = new WindowsDataDirectoryHardening();
        hardening.Apply(Target, [NetworkServiceSid]);

        var unnamed = hardening.Check(Target);
        var bySid = hardening.Check(Target, [NetworkServiceSid]);
        var byName = hardening.Check(Target, [NetworkService.Translate(typeof(NTAccount)).Value]);

        var finding = Assert.Single(unnamed.Findings);
        Assert.Equal(HardeningFindings.OtherAccountsHaveAccess, finding.Code);
        Assert.Contains(NetworkService.Translate(typeof(NTAccount)).Value, finding.Arguments[HardeningFindings.AccountsArgument], StringComparison.OrdinalIgnoreCase);
        Assert.True(bySid.IsHardened);
        Assert.True(byName.IsHardened);
    }

    [Fact]
    public void ConfiguredPrivateDirectoryAccountsAreAlwaysExpected()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        new WindowsDataDirectoryHardening().Apply(Target, [NetworkServiceSid]);
        var configured = new WindowsDataDirectoryHardening(
            Options.Create(new SecretVaultOptions { PrivateDirectoryAccounts = [NetworkServiceSid] }));

        Assert.True(configured.Check(Target).IsHardened);
        Assert.Contains(NetworkService, configured.Principals);
    }

    [Fact]
    public void FilesCreatedInTheHardenedDirectoryInheritTheAdditionalPrincipal()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        var hardening = new WindowsDataDirectoryHardening();
        hardening.Apply(Target, [NetworkServiceSid]);
        var path = Path.Combine(Target, "private.bin");

        using (var stream = hardening.CreatePrivateFile(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            stream.Write([1, 2, 3]);
        }

        var rules = new FileInfo(path).GetAccessControl().GetAccessRules(true, true, typeof(SecurityIdentifier))
            .OfType<FileSystemAccessRule>()
            .ToList();
        Assert.Contains(rules, r => r.IdentityReference.Value == NetworkServiceSid && r.IsInherited);
        Assert.False(hardening.CheckPrivateFile(path).IsHardened);
        Assert.True(hardening.CheckPrivateFile(path, [NetworkServiceSid]).IsHardened);
    }

    [Fact]
    public void AVaultInitializedForAServiceAccountGrantsItTheVaultAndTheWrappedKey()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        var paths = new AppPaths(Path.Combine(_temp.Path, "home"));
        var hardening = new WindowsDataDirectoryHardening();
        var protector = new DpapiVaultKeyProtector(paths, hardening);
        var store = new VaultSecretStore(paths.VaultPath, protector, hardening, TimeProvider.System, TimeSpan.FromSeconds(5));

        var status = store.Initialize(additionalPrincipals: [NetworkServiceSid]);
        store.SetString("db-password-erp", "from-the-service");

        Assert.True(status.Exists);
        foreach (var file in new[] { paths.VaultPath, protector.BlobPath })
        {
            var granted = new FileInfo(file).GetAccessControl().GetAccessRules(true, true, typeof(SecurityIdentifier))
                .OfType<FileSystemAccessRule>()
                .Select(r => r.IdentityReference.Value);
            Assert.Contains(NetworkServiceSid, granted);
        }

        var serviceView = new WindowsDataDirectoryHardening(
            Options.Create(new SecretVaultOptions { PrivateDirectoryAccounts = [NetworkServiceSid] }));
        Assert.True(serviceView.Check(paths.PrivateDirectory).IsHardened);
        Assert.Equal("from-the-service", store.GetString("db-password-erp"));
    }

    [Fact]
    public void AnUnknownAccountIsRejectedBeforeAnythingIsCreated()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        var hardening = new WindowsDataDirectoryHardening();

        var ex = Assert.Throws<ArgumentException>(() => hardening.Apply(Target, ["laganor-no-such-account-7f3a"]));

        Assert.Contains("laganor-no-such-account-7f3a", ex.Message, StringComparison.Ordinal);
        Assert.False(Directory.Exists(Target));
    }

    [Fact]
    public void WithoutAdditionalPrincipalsApplyKeepsTheBaseAccountsOnly()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        var hardening = new WindowsDataDirectoryHardening();

        hardening.Apply(Target, []);

        var granted = new DirectoryInfo(Target).GetAccessControl().GetAccessRules(true, true, typeof(SecurityIdentifier))
            .OfType<FileSystemAccessRule>()
            .Select(r => r.IdentityReference.Value);
        Assert.DoesNotContain(NetworkServiceSid, granted);
        Assert.True(hardening.Check(Target).IsHardened);
    }

    private static IEnumerable<string> ExpectedAfterApplyWithAdditional()
    {
        using var identity = WindowsIdentity.GetCurrent();
        var expected = new List<string>
        {
            new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null).Value,
            new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null).Value,
            NetworkServiceSid,
        };
        if (!new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator))
        {
            expected.Add(identity.User!.Value);
        }

        return expected.Distinct();
    }
}
