using Laganor.Core.Crypto;
using Laganor.Core.Secrets;
using Xunit;

namespace Laganor.Core.Tests.Secrets;

public sealed class KeyringOverVaultTests : IDisposable
{
    private const string Passphrase = "a long enough passphrase";

    private readonly VaultTestContext _context = new();

    public void Dispose() => _context.Dispose();

    [Fact]
    public void TheKeyringPersistsInTheVault()
    {
        var keyring = new Keyring(_context.CreateStore(), _context.Time);
        var first = keyring.CreateFirstKey();
        var second = keyring.Rotate();

        var reopened = new Keyring(_context.CreateStore(), _context.Time);

        Assert.Equal([first.Id, second.Id], reopened.List().Select(k => k.Id));
        using var active = reopened.FindActiveKey();
        Assert.Equal(second.Id, active!.Id);
        Assert.Equal([Keyring.SecretName], _context.CreateStore().Names());
    }

    [Fact]
    public void AFailedKeyringChangeDoesNotTouchTheVault()
    {
        var keyring = new Keyring(_context.CreateStore(), _context.Time);
        keyring.CreateFirstKey();
        var before = File.ReadAllBytes(_context.VaultPath);

        Assert.Throws<KeyringException>(keyring.CreateFirstKey);

        Assert.Equal(before, File.ReadAllBytes(_context.VaultPath));
    }

    [Fact]
    public async Task ConcurrentRotationsAndImportsFromTwoStoresAreAllKept()
    {
        const int Rotations = 6;
        const int Imports = 3;
        var seed = new Keyring(_context.CreateStore(), _context.Time).CreateFirstKey();
        var escrowed = Enumerable.Range(0, Imports).Select(_ => MasterKey.Generate()).ToList();
        var documents = escrowed.Select(k => KeyEscrow.Export(k, Passphrase, KeyEscrow.MinIterations)).ToList();
        var rotating = new Keyring(_context.CreateStore(), TimeProvider.System);
        var importing = new Keyring(_context.CreateStore(), TimeProvider.System);
        var ct = TestContext.Current.CancellationToken;

        var rotated = Task.Run(() => Enumerable.Range(0, Rotations).Select(_ => rotating.Rotate().Id).ToList(), ct);
        var imported = Task.Run(() => documents.Select(d => importing.ImportFromEscrow(d, Passphrase).Id).ToList(), ct);
        await Task.WhenAll(rotated, imported);

        var keys = new Keyring(_context.CreateStore(), _context.Time).List();
        Assert.Equal(1 + Rotations + Imports, keys.Count);
        Assert.Equal(
            new[] { seed.Id }.Concat(await rotated).Concat(await imported).Select(k => k.ToHex()).Order(StringComparer.Ordinal),
            keys.Select(k => k.Id.ToHex()).Order(StringComparer.Ordinal));
        Assert.Single(keys, k => k.State == MasterKeyState.Active);
        foreach (var key in escrowed)
        {
            key.Dispose();
        }
    }
}
