using Laganor.Core.Secrets;
using Xunit;

namespace Laganor.Core.Tests.Secrets;

public sealed class VaultCrashSafetyTests : IDisposable
{
    private readonly VaultTestContext _context = new();

    public void Dispose() => _context.Dispose();

    [Theory]
    [InlineData(nameof(VaultWriteStage.TempWritten))]
    [InlineData(nameof(VaultWriteStage.PreviousWritten))]
    public void ACrashBeforeTheReplaceKeepsThePreviousVault(string stageName)
    {
        var stage = Enum.Parse<VaultWriteStage>(stageName);
        _context.CreateStore().SetBytes("a", [1]);
        _context.CreateStore().SetBytes("a", [2]);
        var before = File.ReadAllBytes(_context.VaultPath);
        var store = _context.CreateStore();
        store.FaultInjector = s =>
        {
            if (s == stage)
            {
                throw new SimulatedCrashException();
            }
        };

        Assert.Throws<SimulatedCrashException>(() => store.SetBytes("a", [3]));

        Assert.Equal(before, File.ReadAllBytes(_context.VaultPath));
        Assert.Equal([2], _context.CreateStore().GetBytes("a"));
        Assert.Empty(TemporaryFiles());
    }

    [Fact]
    public void StaleTemporaryFilesFromAKilledWriterAreRemovedByTheNextWrite()
    {
        var store = _context.CreateStore();
        store.SetBytes("a", [1]);
        var stale = new[]
        {
            _context.VaultPath + VaultSecretStore.TempMarker + "0011223344556677",
            _context.PreviousPath + VaultSecretStore.TempMarker + "8899aabbccddeeff",
        };
        foreach (var path in stale)
        {
            File.WriteAllBytes(path, [1, 2, 3]);
        }

        Assert.Equal([1], store.GetBytes("a"));
        store.SetBytes("a", [2]);

        Assert.Empty(TemporaryFiles());
        Assert.Equal([2], store.GetBytes("a"));
    }

    [Fact]
    public void ACrashWhileCreatingTheFirstVaultLeavesNoVault()
    {
        var store = _context.CreateStore();
        store.FaultInjector = s =>
        {
            if (s == VaultWriteStage.TempWritten)
            {
                throw new SimulatedCrashException();
            }
        };

        Assert.Throws<SimulatedCrashException>(() => store.SetBytes("a", [1]));

        Assert.False(File.Exists(_context.VaultPath));
        Assert.Empty(TemporaryFiles());
        _context.CreateStore().SetBytes("a", [1]);
        Assert.Equal([1], _context.CreateStore().GetBytes("a"));
    }

    [Fact]
    public void ACrashAfterTheFirstVaultIsWrittenButBeforeItsKeyIsPromotedRecovers()
    {
        var store = _context.CreateStore();
        store.FaultInjector = s =>
        {
            if (s == VaultWriteStage.BeforeKeyPromoted)
            {
                throw new SimulatedCrashException();
            }
        };

        Assert.Throws<SimulatedCrashException>(() => store.SetBytes("a", [1]));
        Assert.False(_context.Protector.HasKey(VaultKeySlot.Current));

        Assert.Equal([1], _context.CreateStore().GetBytes("a"));
        Assert.True(_context.Protector.HasKey(VaultKeySlot.Current));
        Assert.False(_context.Protector.HasKey(VaultKeySlot.Pending));
    }

    [Fact]
    public void ACrashDuringRotationBeforeTheVaultIsReplacedKeepsTheOldKey()
    {
        _context.CreateStore().SetBytes("a", [1]);
        var oldKeyId = _context.CreateStore().GetStatus().VaultKeyId;
        var store = _context.CreateStore();
        store.FaultInjector = s =>
        {
            if (s == VaultWriteStage.TempWritten)
            {
                throw new SimulatedCrashException();
            }
        };

        Assert.Throws<SimulatedCrashException>(() => store.RotateKey());
        Assert.True(_context.Protector.HasKey(VaultKeySlot.Pending));

        var reopened = _context.CreateStore();
        Assert.Equal([1], reopened.GetBytes("a"));
        Assert.False(_context.Protector.HasKey(VaultKeySlot.Pending));
        Assert.Equal(oldKeyId, reopened.GetStatus().VaultKeyId);
    }

    [Fact]
    public void ACrashDuringRotationAfterTheVaultIsReplacedRollsTheNewKeyForward()
    {
        _context.CreateStore().SetBytes("a", [1]);
        var oldKeyId = _context.CreateStore().GetStatus().VaultKeyId;
        var store = _context.CreateStore();
        store.FaultInjector = s =>
        {
            if (s == VaultWriteStage.BeforeKeyPromoted)
            {
                throw new SimulatedCrashException();
            }
        };

        Assert.Throws<SimulatedCrashException>(() => store.RotateKey());

        var reopened = _context.CreateStore();
        Assert.Equal([1], reopened.GetBytes("a"));
        Assert.Equal(2, _context.Protector.Promotions);
        Assert.NotEqual(oldKeyId, reopened.GetStatus().VaultKeyId);
        Assert.False(_context.Protector.HasKey(VaultKeySlot.Pending));
    }

    private string[] TemporaryFiles()
        => Directory.Exists(_context.DataDirectory)
            ? Directory.GetFiles(_context.DataDirectory, "*" + VaultSecretStore.TempMarker + "*")
            : [];

    private sealed class SimulatedCrashException : Exception
    {
        public SimulatedCrashException()
            : base("simulated crash")
        {
        }
    }
}
