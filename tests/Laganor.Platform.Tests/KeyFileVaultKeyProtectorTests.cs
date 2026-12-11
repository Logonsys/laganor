using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using Laganor.Core;
using Laganor.Core.Platform;
using Laganor.Core.Secrets;
using Laganor.Platform.Secrets;
using Laganor.Platform.Windows;
using Microsoft.Extensions.Options;
using Xunit;

namespace Laganor.Platform.Tests;

public sealed class KeyFileVaultKeyProtectorTests : IDisposable
{
    private readonly TempDirectory _temp = new();

    public void Dispose() => _temp.Dispose();

    private AppPaths Paths => new(Path.Combine(_temp.Path, "data"));

    [Fact]
    public void TheDefaultKeyFileLivesInTheDataDirectory()
    {
        var protector = new KeyFileVaultKeyProtector(Paths, Options.Create(new SecretVaultOptions()), CreateHardening());

        Assert.Equal(Path.GetFullPath(Paths.DefaultVaultKeyFile), protector.KeyFilePath);
        Assert.Equal("keyfile", protector.Id);
        Assert.True(protector.StoresKey);
        Assert.True(protector.IsAvailable);
    }

    [Fact]
    public void TheVaultGeneratesARaw32ByteKeyFileOnFirstUse()
    {
        var hardening = CreateHardening();
        var protector = new KeyFileVaultKeyProtector(Paths, Options.Create(new SecretVaultOptions()), hardening);
        var store = new VaultSecretStore(Paths.VaultPath, protector, hardening, TimeProvider.System, TimeSpan.FromSeconds(5));

        store.SetBytes("a", [1]);

        Assert.Equal(VaultKey.Size, File.ReadAllBytes(protector.KeyFilePath).Length);
        Assert.False(File.Exists(protector.PendingKeyFilePath));
        using var key = protector.LoadKey(VaultKeySlot.Current);
        Assert.Equal(key.Id, store.GetStatus().VaultKeyId);
        Assert.True(hardening.CheckPrivateFile(protector.KeyFilePath).IsHardened);
    }

    [Fact]
    public void AConfiguredPathOutsideTheDataDirectoryIsCreatedAndUsed()
    {
        var hardening = CreateHardening();
        var keyPath = Path.Combine(_temp.Path, "keys", "laganor.key");
        var protector = new KeyFileVaultKeyProtector(Paths, Options.Create(new SecretVaultOptions { KeyFile = keyPath }), hardening);
        new VaultSecretStore(Paths.VaultPath, protector, hardening, TimeProvider.System, TimeSpan.FromSeconds(5)).SetBytes("a", [1]);

        Assert.True(File.Exists(keyPath));
        Assert.False(File.Exists(Paths.DefaultVaultKeyFile));
        Assert.True(hardening.CheckPrivateFile(keyPath).IsHardened);
        Assert.True(hardening.Check(Path.GetDirectoryName(keyPath)!).IsHardened);
        var reopened = new VaultSecretStore(Paths.VaultPath, protector, hardening, TimeProvider.System, TimeSpan.FromSeconds(5));
        Assert.Equal([1], reopened.GetBytes("a"));
    }

    [Fact]
    public void APreProvisionedKeyFileIsUsedForANewVault()
    {
        var hardening = CreateHardening();
        var protector = new KeyFileVaultKeyProtector(Paths, Options.Create(new SecretVaultOptions()), hardening);
        using var key = VaultKey.Generate();
        protector.SavePendingKey(key);
        protector.PromotePendingKey();

        var status = new VaultSecretStore(Paths.VaultPath, protector, hardening, TimeProvider.System, TimeSpan.FromSeconds(5)).Initialize();

        Assert.Equal(key.Id, status.VaultKeyId);
    }

    [Fact]
    public void AMissingKeyFileIsUnavailableAndNeverRegenerated()
    {
        var hardening = CreateHardening();
        var protector = new KeyFileVaultKeyProtector(Paths, Options.Create(new SecretVaultOptions()), hardening);
        var store = new VaultSecretStore(Paths.VaultPath, protector, hardening, TimeProvider.System, TimeSpan.FromSeconds(5));
        store.SetBytes("a", [1]);
        File.Delete(protector.KeyFilePath);

        Assert.Equal(SecretVaultErrors.KeyUnavailable, Assert.Throws<SecretVaultException>(() => store.GetBytes("a")).Code);
        Assert.Equal(SecretVaultErrors.KeyUnavailable, Assert.Throws<SecretVaultException>(() => store.SetBytes("b", [2])).Code);
        Assert.False(File.Exists(protector.KeyFilePath));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(31)]
    [InlineData(33)]
    [InlineData(44)]
    public void AKeyFileOfTheWrongLengthIsMalformed(int length)
    {
        var hardening = CreateHardening();
        var protector = new KeyFileVaultKeyProtector(Paths, Options.Create(new SecretVaultOptions()), hardening);
        using (var stream = hardening.CreatePrivateFile(Path.Combine(EnsureHardened(hardening), AppPaths.VaultKeyFileName), FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            stream.Write(new byte[length]);
        }

        Assert.Equal(
            SecretVaultErrors.KeyMalformed,
            Assert.Throws<SecretVaultException>(() => protector.LoadKey(VaultKeySlot.Current)).Code);
    }

    [Fact]
    public void OnWindowsAKeyFileReadableByUsersIsRefused()
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Skip("Windows ACLs exist only on Windows; Unix modes are covered by UnixHardeningTests.");
            return;
        }

        RefuseKeyFileReadableByUsers();
    }

    [SupportedOSPlatform("windows")]
    private void RefuseKeyFileReadableByUsers()
    {
        var hardening = new WindowsDataDirectoryHardening();
        var protector = new KeyFileVaultKeyProtector(Paths, Options.Create(new SecretVaultOptions()), hardening);
        new VaultSecretStore(Paths.VaultPath, protector, hardening, TimeProvider.System, TimeSpan.FromSeconds(5)).SetBytes("a", [1]);
        var info = new FileInfo(protector.KeyFilePath);
        var security = info.GetAccessControl();
        security.AddAccessRule(new FileSystemAccessRule(
            new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null),
            FileSystemRights.Read,
            AccessControlType.Allow));
        info.SetAccessControl(security);

        var ex = Assert.Throws<SecretVaultException>(() => protector.LoadKey(VaultKeySlot.Current));

        Assert.Equal(SecretVaultErrors.KeyInsecure, ex.Code);
        Assert.Contains(HardeningFindings.OtherAccountsHaveAccess, ex.Message, StringComparison.Ordinal);
    }

    private string EnsureHardened(IDataDirectoryHardening hardening)
    {
        hardening.Apply(Paths.PrivateDirectory);
        return Paths.PrivateDirectory;
    }

    private static IDataDirectoryHardening CreateHardening() => PlatformServices.Hardening();
}
