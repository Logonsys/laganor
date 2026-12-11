using System.Text;
using Laganor.Core.Crypto;
using Laganor.Core.Tests.Fakes;
using Xunit;

namespace Laganor.Core.Tests.Crypto;

public sealed class KeyringTests
{
    private const string Passphrase = "a long enough passphrase";
    private const int FastIterations = KeyEscrow.MinIterations;

    private static readonly DateTimeOffset _start = new(2026, 12, 1, 8, 0, 0, TimeSpan.Zero);

    private readonly InMemorySecretStore _store = new();
    private readonly ManualTimeProvider _time = new(_start);

    private Keyring CreateKeyring() => new(_store, _time);

    [Fact]
    public void EmptyKeyringHasNoKeys()
    {
        var keyring = CreateKeyring();

        Assert.Empty(keyring.List());
        Assert.Null(keyring.FindActiveKey());
        Assert.False(_store.Exists(Keyring.SecretName));
    }

    [Fact]
    public void CreateFirstKeyMakesOneActiveKeyAndPersistsIt()
    {
        var info = CreateKeyring().CreateFirstKey();

        Assert.Equal(MasterKeyState.Active, info.State);
        Assert.Equal(_start, info.CreatedUtc);
        Assert.True(_store.Exists(Keyring.SecretName));
        var reloaded = Assert.Single(CreateKeyring().List());
        Assert.Equal(info, reloaded);
        using var active = CreateKeyring().FindActiveKey();
        Assert.Equal(info.Id, active!.Id);
    }

    [Fact]
    public void CreateFirstKeyTwiceIsRejected()
    {
        var keyring = CreateKeyring();
        keyring.CreateFirstKey();

        var ex = Assert.Throws<KeyringException>(keyring.CreateFirstKey);

        Assert.Equal(KeyringErrors.AlreadyInitialized, ex.Code);
        Assert.Single(keyring.List());
    }

    [Fact]
    public void RotateBeforeCreateIsRejected()
    {
        var ex = Assert.Throws<KeyringException>(CreateKeyring().Rotate);

        Assert.Equal(KeyringErrors.NotInitialized, ex.Code);
    }

    [Fact]
    public void RotateRetiresThePreviousActiveKey()
    {
        var keyring = CreateKeyring();
        var first = keyring.CreateFirstKey();
        _time.Advance(TimeSpan.FromDays(30));

        var second = keyring.Rotate();

        Assert.NotEqual(first.Id, second.Id);
        Assert.Equal(_start.AddDays(30), second.CreatedUtc);
        var keys = keyring.List();
        Assert.Equal(2, keys.Count);
        Assert.Equal(MasterKeyState.Retired, keys.Single(k => k.Id == first.Id).State);
        Assert.Equal(_start, keys.Single(k => k.Id == first.Id).CreatedUtc);
        Assert.Equal(MasterKeyState.Active, keys.Single(k => k.Id == second.Id).State);
        using var active = keyring.FindActiveKey();
        Assert.Equal(second.Id, active!.Id);
        using var retired = keyring.FindKey(first.Id);
        Assert.Equal(first.Id, retired!.Id);
    }

    [Fact]
    public void FoundKeysAreIndependentCopies()
    {
        var keyring = CreateKeyring();
        var info = keyring.CreateFirstKey();

        var first = keyring.FindKey(info.Id)!;
        first.Dispose();
        using var second = keyring.FindKey(info.Id);

        Assert.Equal(info.Id, KeyId.Derive(second!.Bytes));
    }

    [Fact]
    public void FindKeyReturnsNullForAnUnknownId()
    {
        var keyring = CreateKeyring();
        keyring.CreateFirstKey();
        using var other = MasterKey.Generate();

        Assert.Null(keyring.FindKey(other.Id));
    }

    [Fact]
    public void ListNeverContainsKeyBytes()
    {
        var keyring = CreateKeyring();
        keyring.CreateFirstKey();
        keyring.Rotate();
        var stored = Encoding.UTF8.GetString(_store.GetBytes(Keyring.SecretName)!);

        foreach (var info in keyring.List())
        {
            using var key = keyring.FindKey(info.Id)!;
            var text = info.ToString();
            Assert.DoesNotContain(Convert.ToBase64String(key.Bytes), text, StringComparison.Ordinal);
            Assert.DoesNotContain(Convert.ToHexString(key.Bytes), text, StringComparison.OrdinalIgnoreCase);
            Assert.Contains(Convert.ToBase64String(key.Bytes), stored, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void ExportAndImportMoveAKeyBetweenKeyrings()
    {
        var source = CreateKeyring();
        var original = source.CreateFirstKey();
        var document = source.ExportForEscrow(original.Id, Passphrase, FastIterations);

        var targetStore = new InMemorySecretStore();
        var target = new Keyring(targetStore, _time);
        var imported = target.ImportFromEscrow(document, Passphrase);

        Assert.Equal(original.Id, imported.Id);
        Assert.Equal(MasterKeyState.Active, imported.State);
        using var a = source.FindKey(original.Id)!;
        using var b = target.FindKey(original.Id)!;
        Assert.Equal(a.Bytes.ToArray(), b.Bytes.ToArray());
    }

    [Fact]
    public void ImportIntoANonEmptyKeyringAddsARetiredKeyByDefault()
    {
        using var escrowed = MasterKey.Generate();
        var document = KeyEscrow.Export(escrowed, Passphrase, FastIterations);
        var keyring = CreateKeyring();
        var active = keyring.CreateFirstKey();

        var imported = keyring.ImportFromEscrow(document, Passphrase);

        Assert.Equal(MasterKeyState.Retired, imported.State);
        using var current = keyring.FindActiveKey();
        Assert.Equal(active.Id, current!.Id);
    }

    [Fact]
    public void ImportCanExplicitlyActivateTheKey()
    {
        using var escrowed = MasterKey.Generate();
        var document = KeyEscrow.Export(escrowed, Passphrase, FastIterations);
        var keyring = CreateKeyring();
        var previous = keyring.CreateFirstKey();

        var imported = keyring.ImportFromEscrow(document, Passphrase, activate: true);

        Assert.Equal(MasterKeyState.Active, imported.State);
        Assert.Equal(MasterKeyState.Retired, keyring.List().Single(k => k.Id == previous.Id).State);
        Assert.Single(keyring.List(), k => k.State == MasterKeyState.Active);
    }

    [Fact]
    public void ImportingAKeyThatIsAlreadyPresentIsRejected()
    {
        var keyring = CreateKeyring();
        var info = keyring.CreateFirstKey();
        var document = keyring.ExportForEscrow(info.Id, Passphrase, FastIterations);

        var ex = Assert.Throws<KeyringException>(() => keyring.ImportFromEscrow(document, Passphrase));

        Assert.Equal(KeyringErrors.KeyExists, ex.Code);
        Assert.Equal(info.Id, ex.KeyId);
    }

    [Fact]
    public void ExportOfAnUnknownKeyIsRejected()
    {
        var keyring = CreateKeyring();
        keyring.CreateFirstKey();
        using var other = MasterKey.Generate();

        var ex = Assert.Throws<KeyringException>(() => keyring.ExportForEscrow(other.Id, Passphrase, FastIterations));

        Assert.Equal(KeyringErrors.KeyNotFound, ex.Code);
    }

    [Fact]
    public void ExportRequiresALongEnoughPassphrase()
    {
        var keyring = CreateKeyring();
        var info = keyring.CreateFirstKey();

        var ex = Assert.Throws<KeyringException>(() => keyring.ExportForEscrow(info.Id, "short", FastIterations));

        Assert.Equal(KeyringErrors.EscrowPassphraseTooShort, ex.Code);
    }

    [Fact]
    public void RemovingARetiredKeyNeedsTheMatchingConfirmation()
    {
        var keyring = CreateKeyring();
        var first = keyring.CreateFirstKey();
        keyring.Rotate();

        var missing = Assert.Throws<KeyringException>(() => keyring.RemoveRetiredKey(first.Id, ""));
        var wrong = Assert.Throws<KeyringException>(() => keyring.RemoveRetiredKey(first.Id, "yes"));
        Assert.Equal(KeyringErrors.RemovalNotConfirmed, missing.Code);
        Assert.Equal(KeyringErrors.RemovalNotConfirmed, wrong.Code);
        Assert.Equal(2, keyring.List().Count);

        keyring.RemoveRetiredKey(first.Id, first.Id.ToString());

        var remaining = Assert.Single(keyring.List());
        Assert.Equal(MasterKeyState.Active, remaining.State);
        Assert.Null(keyring.FindKey(first.Id));
    }

    [Fact]
    public void TheActiveKeyCanNeverBeRemoved()
    {
        var keyring = CreateKeyring();
        var active = keyring.CreateFirstKey();

        var ex = Assert.Throws<KeyringException>(() => keyring.RemoveRetiredKey(active.Id, active.Id.ToHex()));

        Assert.Equal(KeyringErrors.ActiveKeyNotRemovable, ex.Code);
        Assert.Single(keyring.List());
    }

    [Fact]
    public void RemovingAnUnknownKeyIsRejected()
    {
        var keyring = CreateKeyring();
        keyring.CreateFirstKey();
        using var other = MasterKey.Generate();

        var ex = Assert.Throws<KeyringException>(() => keyring.RemoveRetiredKey(other.Id, other.Id.ToString()));

        Assert.Equal(KeyringErrors.KeyNotFound, ex.Code);
    }

    [Fact]
    public async Task ConcurrentRotationsKeepExactlyOneActiveKey()
    {
        var keyring = CreateKeyring();
        keyring.CreateFirstKey();

        await Task.WhenAll(Enumerable.Range(0, 16).Select(_ => Task.Run(
            () =>
            {
                keyring.Rotate();
                using var key = keyring.FindActiveKey();
                Assert.NotNull(key);
            },
            TestContext.Current.CancellationToken)));

        var keys = keyring.List();
        Assert.Equal(17, keys.Count);
        Assert.Single(keys, k => k.State == MasterKeyState.Active);
        Assert.Equal(17, keys.Select(k => k.Id).Distinct().Count());
    }
}
