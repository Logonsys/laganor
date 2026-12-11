using System.Text;
using Laganor.Core.Secrets;
using Xunit;

namespace Laganor.Core.Tests.Secrets;

public sealed class VaultSecretStoreTests : IDisposable
{
    private readonly VaultTestContext _context = new();

    public void Dispose() => _context.Dispose();

    [Fact]
    public void AnAbsentVaultReadsAsEmptyWithoutTouchingTheDisk()
    {
        var store = _context.CreateStore();

        Assert.Null(store.GetBytes("missing"));
        Assert.Null(store.GetString("missing"));
        Assert.False(store.Exists("missing"));
        Assert.Empty(store.Names());
        store.Delete("missing");

        Assert.False(Directory.Exists(_context.DataDirectory));
    }

    [Fact]
    public void SecretsRoundTripAcrossInstances()
    {
        var store = _context.CreateStore();
        store.SetBytes("db-password-main", [1, 2, 3]);
        store.SetString("smtp-password", "p\u00e4ss w\u00f6rd");

        var reopened = _context.CreateStore();

        Assert.Equal([1, 2, 3], reopened.GetBytes("db-password-main"));
        Assert.Equal("p\u00e4ss w\u00f6rd", reopened.GetString("smtp-password"));
        Assert.True(reopened.Exists("smtp-password"));
        Assert.Equal(["db-password-main", "smtp-password"], reopened.Names());
    }

    [Fact]
    public void DeleteRemovesOnlyTheNamedSecret()
    {
        var store = _context.CreateStore();
        store.SetBytes("a", [1]);
        store.SetBytes("b", [2]);

        store.Delete("a");

        Assert.False(store.Exists("a"));
        Assert.Equal(["b"], _context.CreateStore().Names());
    }

    [Fact]
    public void ReadsReturnIndependentCopiesOwnedByTheCaller()
    {
        var store = _context.CreateStore();
        store.SetBytes("token", [7, 7, 7]);

        var first = store.GetBytes("token")!;
        Array.Clear(first);
        var second = store.GetBytes("token")!;

        Assert.Equal([7, 7, 7], second);
        Assert.NotSame(first, second);
    }

    [Fact]
    public void WritesCopyTheCallersBufferAndLeaveItUntouched()
    {
        var store = _context.CreateStore();
        var value = new byte[] { 5, 6 };

        store.SetBytes("token", value);
        value[0] = 0;

        Assert.Equal([0, 6], value);
        Assert.Equal([5, 6], store.GetBytes("token"));
    }

    [Fact]
    public void UpdateHandsTheTransformACopyAndZeroesBothBuffersAfterwards()
    {
        var store = _context.CreateStore();
        store.SetBytes("counter", VaultTestContext.Counter(41));
        byte[]? seen = null;
        byte[]? returned = null;

        store.Update("counter", current =>
        {
            seen = current;
            returned = VaultTestContext.Increment(current);
            return returned;
        });

        Assert.All(seen!, b => Assert.Equal(0, b));
        Assert.All(returned!, b => Assert.Equal(0, b));
        Assert.Equal(42, VaultTestContext.ReadCounter(store.GetBytes("counter")));
    }

    [Fact]
    public void UpdateReturningTheCurrentBufferWritesNothing()
    {
        var store = _context.CreateStore();
        store.SetBytes("token", [1]);
        var before = File.ReadAllBytes(_context.VaultPath);

        store.Update("token", current => current);

        Assert.Equal(before, File.ReadAllBytes(_context.VaultPath));
    }

    [Fact]
    public void UpdateReturningNullDeletesTheSecret()
    {
        var store = _context.CreateStore();
        store.SetBytes("token", [1]);

        store.Update("token", _ => null);

        Assert.False(store.Exists("token"));
    }

    [Fact]
    public void UpdateOnAnAbsentVaultThatChangesNothingCreatesNoVault()
    {
        var store = _context.CreateStore();

        store.Update("token", current => current);
        store.Update("token", _ => null);

        Assert.False(File.Exists(_context.VaultPath));
    }

    [Fact]
    public void AFailingTransformLeavesTheVaultUnchanged()
    {
        var store = _context.CreateStore();
        store.SetBytes("token", [1]);
        var before = File.ReadAllBytes(_context.VaultPath);

        Assert.Throws<InvalidOperationException>(() => store.Update("token", _ => throw new InvalidOperationException("no")));

        Assert.Equal(before, File.ReadAllBytes(_context.VaultPath));
        Assert.Equal([1], store.GetBytes("token"));
    }

    [Theory]
    [InlineData("")]
    [InlineData("Upper")]
    [InlineData("-leading")]
    [InlineData("trailing-")]
    [InlineData("with space")]
    [InlineData("dot.name")]
    [InlineData("under_score")]
    [InlineData("caf\u00e9")]
    public void InvalidSecretNamesAreRejectedEverywhere(string name)
    {
        var store = _context.CreateStore();

        Assert.Throws<ArgumentException>(() => store.GetBytes(name));
        Assert.Throws<ArgumentException>(() => store.SetBytes(name, [1]));
        Assert.Throws<ArgumentException>(() => store.Exists(name));
        Assert.Throws<ArgumentException>(() => store.Delete(name));
        Assert.Throws<ArgumentException>(() => store.Update(name, c => c));
        Assert.False(SecretNames.IsValid(name));
    }

    [Fact]
    public void NamesUpToTheMaximumLengthAreAccepted()
    {
        var store = _context.CreateStore();
        var longest = new string('a', SecretNames.MaxLength);

        store.SetBytes(longest, [1]);

        Assert.Equal([longest], store.Names());
        Assert.Throws<ArgumentException>(() => store.SetBytes(longest + "a", [1]));
    }

    [Fact]
    public void OversizedSecretsAreRejectedWithATypedError()
    {
        var store = _context.CreateStore();

        var ex = Assert.Throws<SecretVaultException>(() => store.SetBytes("big", new byte[VaultFormat.MaxSecretSize + 1]));

        Assert.Equal(SecretVaultErrors.TooLarge, ex.Code);
    }

    [Fact]
    public void TheVaultFileCarriesTheDocumentedHeaderAndNoPlaintext()
    {
        var store = _context.CreateStore();
        store.SetString("db-password-main", "correct horse battery staple");

        var file = File.ReadAllBytes(_context.VaultPath);
        using var key = _context.Protector.LoadKey(VaultKeySlot.Current);

        Assert.Equal("LGNV"u8.ToArray(), file[..4]);
        Assert.Equal(1, file[4]);
        Assert.Equal(4, file[5]);
        Assert.Equal("test"u8.ToArray(), file[6..10]);
        Assert.Equal(key.Id.ToByteArray(), file[10..26]);
        Assert.Equal(6 + 4 + 16 + 12, VaultFormat.HeaderLength(4));
        Assert.DoesNotContain("correct horse", Encoding.UTF8.GetString(file), StringComparison.Ordinal);
        Assert.DoesNotContain("db-password-main", Encoding.ASCII.GetString(file), StringComparison.Ordinal);
    }

    [Fact]
    public void EveryWriteUsesAFreshNonce()
    {
        var store = _context.CreateStore();
        store.SetBytes("a", [1]);
        var first = File.ReadAllBytes(_context.VaultPath);

        store.SetBytes("a", [1]);
        var second = File.ReadAllBytes(_context.VaultPath);

        var nonceRange = new Range(26, 38);
        Assert.NotEqual(first[nonceRange], second[nonceRange]);
    }

    [Fact]
    public void ThePreviousCopyIsThePriorCiphertext()
    {
        var store = _context.CreateStore();
        store.SetBytes("a", [1]);
        Assert.False(File.Exists(_context.PreviousPath));
        var first = File.ReadAllBytes(_context.VaultPath);

        store.SetBytes("a", [2]);

        Assert.Equal(first, File.ReadAllBytes(_context.PreviousPath));
        File.Copy(_context.PreviousPath, _context.VaultPath, overwrite: true);
        Assert.Equal([1], _context.CreateStore().GetBytes("a"));
    }

    [Fact]
    public void CreatedAndUpdatedTimesAreTracked()
    {
        var store = _context.CreateStore();
        store.SetBytes("a", [1]);
        _context.Time.Advance(TimeSpan.FromHours(3));

        store.SetBytes("b", [2]);
        var status = store.GetStatus();

        Assert.Equal(VaultTestContext.Start, status.CreatedUtc);
        Assert.Equal(VaultTestContext.Start.AddHours(3), status.UpdatedUtc);
        Assert.Equal(2, status.SecretCount);
    }

    [Fact]
    public void AMissingVaultWithAPreviousCopyIsReportedNotRecreated()
    {
        var store = _context.CreateStore();
        store.SetBytes("a", [1]);
        store.SetBytes("a", [2]);
        File.Delete(_context.VaultPath);

        Assert.Equal(SecretVaultErrors.VaultMissing, Assert.Throws<SecretVaultException>(() => store.GetBytes("a")).Code);
        Assert.Equal(SecretVaultErrors.VaultMissing, Assert.Throws<SecretVaultException>(() => store.SetBytes("a", [3])).Code);
        Assert.Equal(SecretVaultErrors.VaultMissing, store.GetStatus().ErrorCode);
        Assert.False(File.Exists(_context.VaultPath));
    }

    [Fact]
    public void AnotherProtectorCannotOpenTheVault()
    {
        _context.CreateStore().SetBytes("a", [1]);
        var other = _context.Protector.SharingKeysAs("other");

        var ex = Assert.Throws<SecretVaultException>(() => _context.CreateStore(other).GetBytes("a"));

        Assert.Equal(SecretVaultErrors.ProtectorMismatch, ex.Code);
        Assert.Contains("test", ex.Message, StringComparison.Ordinal);
        Assert.Contains("other", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AProtectorSupplyingADifferentKeyGetsWrongKey()
    {
        _context.CreateStore().SetBytes("a", [1]);
        using var otherKey = VaultKey.Generate();
        _context.Protector.SetCurrent(otherKey);

        var ex = Assert.Throws<SecretVaultException>(() => _context.CreateStore().GetBytes("a"));

        Assert.Equal(SecretVaultErrors.WrongKey, ex.Code);
    }

    [Fact]
    public void AMissingKeyIsReportedByTheProtector()
    {
        _context.CreateStore().SetBytes("a", [1]);
        _context.Protector.ClearCurrent();

        var ex = Assert.Throws<SecretVaultException>(() => _context.CreateStore().GetBytes("a"));

        Assert.Equal(SecretVaultErrors.KeyUnavailable, ex.Code);
    }

    [Fact]
    public void ALockHeldElsewhereTimesOutWithATypedError()
    {
        var store = _context.CreateStore(lockTimeout: TimeSpan.FromMilliseconds(300));
        store.SetBytes("a", [1]);
        using var held = new FileStream(_context.LockPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        var started = System.Diagnostics.Stopwatch.GetTimestamp();

        var ex = Assert.Throws<SecretVaultException>(() => store.GetBytes("a"));

        Assert.Equal(SecretVaultErrors.LockTimeout, ex.Code);
        Assert.True(System.Diagnostics.Stopwatch.GetElapsedTime(started) >= TimeSpan.FromMilliseconds(300));
        Assert.Equal(SecretVaultErrors.LockTimeout, Assert.Throws<SecretVaultException>(() => store.SetBytes("a", [2])).Code);
    }

    [Fact]
    public async Task ALockReleasedWithinTheTimeoutIsAcquired()
    {
        var store = _context.CreateStore(lockTimeout: TimeSpan.FromSeconds(10));
        store.SetBytes("a", [1]);
        var held = new FileStream(_context.LockPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        var release = Task.Run(async () =>
        {
            await Task.Delay(200, TestContext.Current.CancellationToken);
            await held.DisposeAsync();
        }, TestContext.Current.CancellationToken);

        store.SetBytes("a", [2]);
        await release;

        Assert.Equal([2], store.GetBytes("a"));
    }

    [Fact]
    public async Task ConcurrentUpdatesFromTwoStoresLoseNothing()
    {
        const int Workers = 4;
        const int Increments = 40;
        _context.CreateStore().SetBytes("counter", VaultTestContext.Counter(0));
        var stores = new[] { _context.CreateStore(), _context.CreateStore() };

        await Task.WhenAll(Enumerable.Range(0, Workers).Select(worker => Task.Run(
            () =>
            {
                var store = stores[worker % stores.Length];
                for (var i = 0; i < Increments; i++)
                {
                    store.Update("counter", VaultTestContext.Increment);
                }
            },
            TestContext.Current.CancellationToken)));

        Assert.Equal(Workers * Increments, VaultTestContext.ReadCounter(_context.CreateStore().GetBytes("counter")));
    }
}
