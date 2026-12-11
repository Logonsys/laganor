using Laganor.Core.Platform;
using Laganor.Core.Preflight;
using Laganor.Core.Secrets;
using Laganor.Core.Tests.Fakes;
using Xunit;

namespace Laganor.Core.Tests.Secrets;

public sealed class VaultMaintenanceTests : IDisposable
{
    private readonly VaultTestContext _context = new();

    public void Dispose() => _context.Dispose();

    [Fact]
    public void StatusOfAnAbsentVault()
    {
        var status = _context.CreateStore().GetStatus();

        Assert.False(status.Exists);
        Assert.Equal("test", status.ConfiguredProtectorId);
        Assert.Null(status.ProtectorId);
        Assert.Null(status.SecretCount);
        Assert.Null(status.ErrorCode);
        Assert.Equal(HardeningFindings.PathMissing, Assert.Single(status.Hardening.Findings).Code);
        Assert.False(Directory.Exists(_context.DataDirectory));
    }

    [Fact]
    public void InitializeCreatesAnEmptyHardenedVault()
    {
        var store = _context.CreateStore();

        var status = store.Initialize();

        Assert.True(status.Exists);
        Assert.Equal("test", status.ProtectorId);
        Assert.Equal(0, status.SecretCount);
        Assert.Equal(1, status.FormatVersion);
        Assert.Equal(VaultTestContext.Start, status.CreatedUtc);
        Assert.Equal(VaultTestContext.Start, status.UpdatedUtc);
        Assert.False(status.PreviousCopyExists);
        Assert.Equal(CheckStatus.Ok, status.Hardening.Status);
        Assert.Null(status.ErrorCode);
        Assert.Contains(Path.GetFullPath(_context.DataDirectory), _context.Hardening.Applied);
        using var key = _context.Protector.LoadKey(VaultKeySlot.Current);
        Assert.Equal(key.Id, status.VaultKeyId);
    }

    [Fact]
    public void InitializeTwiceIsRejected()
    {
        var store = _context.CreateStore();
        store.Initialize();

        Assert.Equal(SecretVaultErrors.AlreadyInitialized, Assert.Throws<SecretVaultException>(() => store.Initialize()).Code);
    }

    [Fact]
    public void TheFirstWriteHardensADirectoryLaganorCreates()
    {
        _context.CreateStore().SetBytes("a", [1]);

        Assert.All(_context.Hardening.Applied, p => Assert.Equal(Path.GetFullPath(_context.DataDirectory), p));
        Assert.NotEmpty(_context.Hardening.Applied);
    }

    [Fact]
    public void ADirectoryHoldingOnlyLaganorEntriesIsHardened()
    {
        Directory.CreateDirectory(Path.Combine(_context.DataDirectory, "logs"));
        Directory.CreateDirectory(Path.Combine(_context.DataDirectory, "locks"));
        File.WriteAllBytes(Path.Combine(_context.DataDirectory, AppPaths.DatabaseFileName), []);
        File.WriteAllBytes(Path.Combine(_context.DataDirectory, AppPaths.DatabaseFileName + "-wal"), []);

        _context.CreateStore().SetBytes("a", [1]);

        Assert.Contains(Path.GetFullPath(_context.DataDirectory), _context.Hardening.Applied);
    }

    [Fact]
    public void AStagingFolderIsNotTreatedAsLaganorsOwnPrivateEntry()
    {
        Directory.CreateDirectory(Path.Combine(_context.DataDirectory, "staging"));
        _context.Hardening.CheckFindings = [HardeningFinding.Create(HardeningFindings.OtherAccountsHaveAccess)];

        var ex = Assert.Throws<SecretVaultException>(() => _context.CreateStore().SetBytes("a", [1]));

        Assert.Equal(SecretVaultErrors.DirectoryNotOwned, ex.Code);
        Assert.Empty(_context.Hardening.Applied);
    }

    [Fact]
    public void InitializeGrantsTheAdditionalPrincipalsWhenItHardens()
    {
        string[] principals = ["NT SERVICE\\laganord"];

        _context.CreateStore().Initialize(additionalPrincipals: principals);

        Assert.NotEmpty(_context.Hardening.AppliedPrincipals);
        Assert.All(_context.Hardening.AppliedPrincipals, p => Assert.Equal(principals, p));
    }

    [Fact]
    public void InitializeTreatsTheAdditionalPrincipalsAsExpectedWhenItOnlyChecks()
    {
        Directory.CreateDirectory(_context.DataDirectory);
        File.WriteAllText(Path.Combine(_context.DataDirectory, "someone-elses.txt"), "x");
        string[] principals = ["NT SERVICE\\laganord"];

        _context.CreateStore().Initialize(additionalPrincipals: principals);

        Assert.Empty(_context.Hardening.Applied);
        Assert.Contains(_context.Hardening.CheckedPrincipals, p => p is not null && p.SequenceEqual(principals));
    }

    [Fact]
    public void AForeignWeakDirectoryIsNotSilentlyChanged()
    {
        Directory.CreateDirectory(_context.DataDirectory);
        File.WriteAllText(Path.Combine(_context.DataDirectory, "someone-elses.txt"), "x");
        _context.Hardening.CheckFindings = [HardeningFinding.Create(HardeningFindings.OtherAccountsHaveAccess)];
        var store = _context.CreateStore();

        var implicitCreate = Assert.Throws<SecretVaultException>(() => store.SetBytes("a", [1]));
        var explicitCreate = Assert.Throws<SecretVaultException>(() => store.Initialize());

        Assert.Equal(SecretVaultErrors.DirectoryNotOwned, implicitCreate.Code);
        Assert.Equal(SecretVaultErrors.DirectoryNotOwned, explicitCreate.Code);
        Assert.Contains(HardeningFindings.OtherAccountsHaveAccess, implicitCreate.Message, StringComparison.Ordinal);
        Assert.Empty(_context.Hardening.Applied);
        Assert.False(File.Exists(_context.VaultPath));
    }

    [Fact]
    public void AForeignWeakDirectoryIsHardenedWhenExplicitlyRequested()
    {
        Directory.CreateDirectory(_context.DataDirectory);
        File.WriteAllText(Path.Combine(_context.DataDirectory, "someone-elses.txt"), "x");
        _context.Hardening.CheckFindings = [HardeningFinding.Create(HardeningFindings.OtherAccountsHaveAccess)];

        var status = _context.CreateStore().Initialize(hardenExistingDirectory: true);

        Assert.True(status.Exists);
        Assert.Contains(Path.GetFullPath(_context.DataDirectory), _context.Hardening.Applied);
    }

    [Fact]
    public void AForeignDirectoryThatIsAlreadyHardenedIsUsedAsIs()
    {
        Directory.CreateDirectory(_context.DataDirectory);
        File.WriteAllText(Path.Combine(_context.DataDirectory, "someone-elses.txt"), "x");

        _context.CreateStore().SetBytes("a", [1]);

        Assert.Empty(_context.Hardening.Applied);
        Assert.True(File.Exists(_context.VaultPath));
    }

    [Fact]
    public void LaterStartsOnlyReportAWeakenedDirectory()
    {
        var store = _context.CreateStore();
        store.SetBytes("a", [1]);
        var appliedBefore = _context.Hardening.Applied.Count;
        _context.Hardening.CheckFindings = [HardeningFinding.Create(HardeningFindings.InheritsPermissions)];

        var status = _context.CreateStore().GetStatus();
        _context.CreateStore().SetBytes("b", [2]);

        Assert.Equal(CheckStatus.Warning, status.Hardening.Status);
        Assert.Equal(HardeningFindings.InheritsPermissions, Assert.Single(status.Hardening.Findings).Code);
        Assert.Equal(appliedBefore, _context.Hardening.Applied.Count);
    }

    [Fact]
    public void StatusDoesNotRevealSecrets()
    {
        var store = _context.CreateStore();
        store.SetString("db-password-main", "correct horse battery staple");

        var text = store.GetStatus().ToString();

        Assert.DoesNotContain("correct horse", text, StringComparison.Ordinal);
        Assert.DoesNotContain("db-password-main", text, StringComparison.Ordinal);
    }

    [Fact]
    public void StatusReportsAProtectorMismatchInsteadOfThrowing()
    {
        _context.CreateStore().SetBytes("a", [1]);

        var status = _context.CreateStore(_context.Protector.SharingKeysAs("other")).GetStatus();

        Assert.True(status.Exists);
        Assert.Equal("test", status.ProtectorId);
        Assert.Equal("other", status.ConfiguredProtectorId);
        Assert.Equal(SecretVaultErrors.ProtectorMismatch, status.ErrorCode);
        Assert.Null(status.SecretCount);
    }

    [Fact]
    public void RotateKeyReEncryptsEverythingUnderANewKey()
    {
        var store = _context.CreateStore();
        store.SetBytes("a", [1]);
        store.SetBytes("b", [2]);
        var before = store.GetStatus();
        _context.Time.Advance(TimeSpan.FromDays(1));

        var after = store.RotateKey();

        Assert.NotEqual(before.VaultKeyId, after.VaultKeyId);
        Assert.Equal(2, after.SecretCount);
        Assert.Equal(before.CreatedUtc, after.CreatedUtc);
        Assert.Equal(VaultTestContext.Start.AddDays(1), after.UpdatedUtc);
        Assert.Equal([1], _context.CreateStore().GetBytes("a"));
        Assert.Equal([2], _context.CreateStore().GetBytes("b"));
        using var key = _context.Protector.LoadKey(VaultKeySlot.Current);
        Assert.Equal(key.Id, after.VaultKeyId);
    }

    [Fact]
    public void ThePreviousCopyAfterRotationIsReadableWithTheNewKey()
    {
        var store = _context.CreateStore();
        store.SetBytes("a", [1]);
        store.RotateKey();

        File.Copy(_context.PreviousPath, _context.VaultPath, overwrite: true);

        Assert.Equal([1], _context.CreateStore().GetBytes("a"));
    }

    [Fact]
    public void RotateKeyNeedsAnExistingVault()
    {
        Assert.Equal(
            SecretVaultErrors.NotInitialized,
            Assert.Throws<SecretVaultException>(() => _context.CreateStore().RotateKey()).Code);
    }

    [Fact]
    public void RotateKeyIsRefusedForExternallySuppliedKeys()
    {
        using var key = VaultKey.Generate();
        var external = SlotKeyProtector.External("env", key);
        var store = _context.CreateStore(external);
        store.SetBytes("a", [1]);

        Assert.Equal(SecretVaultErrors.RotationUnsupported, Assert.Throws<SecretVaultException>(() => store.RotateKey()).Code);
        Assert.Equal([1], store.GetBytes("a"));
    }

    [Fact]
    public void ChangeProtectorMovesTheVaultToAnotherProtector()
    {
        var store = _context.CreateStore();
        store.SetBytes("a", [1]);
        var target = new SlotKeyProtector("target");

        var status = store.ChangeProtector(target);

        Assert.Equal("target", status.ProtectorId);
        Assert.Equal("target", store.ProtectorId);
        Assert.Equal([1], store.GetBytes("a"));
        Assert.Equal([1], _context.CreateStore(target).GetBytes("a"));
        Assert.Equal(
            SecretVaultErrors.ProtectorMismatch,
            Assert.Throws<SecretVaultException>(() => _context.CreateStore().GetBytes("a")).Code);
    }

    [Fact]
    public void ChangeProtectorToAnExternalKeyUsesThatKey()
    {
        var store = _context.CreateStore();
        store.SetBytes("a", [1]);
        using var key = VaultKey.Generate();
        var external = SlotKeyProtector.External("env", key);

        var status = store.ChangeProtector(external);

        Assert.Equal(key.Id, status.VaultKeyId);
        Assert.Equal([1], _context.CreateStore(external).GetBytes("a"));
    }

    [Fact]
    public void ChangeProtectorNeedsAnExistingVault()
    {
        Assert.Equal(
            SecretVaultErrors.NotInitialized,
            Assert.Throws<SecretVaultException>(() => _context.CreateStore().ChangeProtector(new SlotKeyProtector("x"))).Code);
    }

    [Fact]
    public void InitializeRefusesWhenOnlyThePreviousCopyIsLeft()
    {
        var store = _context.CreateStore();
        store.SetBytes("a", [1]);
        store.SetBytes("a", [2]);
        File.Delete(_context.VaultPath);

        Assert.Equal(SecretVaultErrors.VaultMissing, Assert.Throws<SecretVaultException>(() => store.Initialize()).Code);
    }
}
