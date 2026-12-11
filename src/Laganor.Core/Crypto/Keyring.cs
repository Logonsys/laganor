using System.Security.Cryptography;
using Laganor.Core.Secrets;

namespace Laganor.Core.Crypto;

public sealed class Keyring : IKeyring, IMasterKeySource
{
    public const string SecretName = "backup-keyring";

    private readonly ISecretStore _store;
    private readonly TimeProvider _time;

    public Keyring(ISecretStore store, TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(time);

        _store = store;
        _time = time;
    }

    public IReadOnlyList<MasterKeyInfo> List()
    {
        using var state = Load();
        return [.. state.Entries.Select(e => e.Info)];
    }

    public MasterKeyInfo CreateFirstKey()
        => Mutate(state =>
        {
            if (state.Entries.Count > 0)
            {
                throw new KeyringException(KeyringErrors.AlreadyInitialized, "The keyring already has keys.");
            }

            return Add(state, MasterKey.Generate(), MasterKeyState.Active);
        });

    public MasterKeyInfo Rotate()
        => Mutate(state =>
        {
            if (state.Active is null)
            {
                throw new KeyringException(KeyringErrors.NotInitialized, "The keyring has no active key to rotate.");
            }

            return Add(state, MasterKey.Generate(), MasterKeyState.Active);
        });

    public string ExportForEscrow(KeyId id, string passphrase, int iterations = KeyEscrow.DefaultIterations)
    {
        ArgumentNullException.ThrowIfNull(passphrase);
        if (!KeyEscrow.IsAcceptablePassphrase(passphrase))
        {
            throw new KeyringException(
                KeyringErrors.EscrowPassphraseTooShort,
                $"The escrow passphrase must have at least {KeyEscrow.MinPassphraseLength} characters.");
        }

        using var key = FindKey(id)
            ?? throw new KeyringException(KeyringErrors.KeyNotFound, $"Key {id} is not in the keyring.", id);
        return KeyEscrow.Export(key, passphrase, iterations);
    }

    public MasterKeyInfo ImportFromEscrow(string escrowDocument, string passphrase, bool activate = false)
    {
        using var imported = KeyEscrow.Import(escrowDocument, passphrase);
        return Mutate(state =>
        {
            if (state.Find(imported.Id) is not null)
            {
                throw new KeyringException(KeyringErrors.KeyExists, $"Key {imported.Id} is already in the keyring.", imported.Id);
            }

            var keyState = activate || state.Entries.Count == 0 ? MasterKeyState.Active : MasterKeyState.Retired;
            return Add(state, imported.Clone(), keyState);
        });
    }

    public void RemoveRetiredKey(KeyId id, string confirmation)
    {
        if (!KeyId.TryParse(confirmation, out var confirmed) || confirmed != id)
        {
            throw new KeyringException(
                KeyringErrors.RemovalNotConfirmed,
                "Removing a key requires repeating its key id as confirmation.",
                id);
        }

        Mutate(state =>
        {
            var entry = state.Find(id)
                ?? throw new KeyringException(KeyringErrors.KeyNotFound, $"Key {id} is not in the keyring.", id);
            if (entry.State == MasterKeyState.Active)
            {
                throw new KeyringException(
                    KeyringErrors.ActiveKeyNotRemovable,
                    $"Key {id} is the active key and cannot be removed.",
                    id);
            }

            state.Entries.Remove(entry);
            entry.Key.Dispose();
            return true;
        });
    }

    MasterKey? IMasterKeySource.FindActiveKey() => FindActiveKey();

    MasterKey? IMasterKeySource.FindKey(KeyId id) => FindKey(id);

    internal MasterKey? FindActiveKey()
    {
        using var state = Load();
        return state.Active?.Key.Clone();
    }

    internal MasterKey? FindKey(KeyId id)
    {
        using var state = Load();
        return state.Find(id)?.Key.Clone();
    }

    private MasterKeyInfo Add(KeyringState state, MasterKey key, MasterKeyState keyState)
    {
        try
        {
            state.Add(key, _time.GetUtcNow(), keyState);
        }
        catch
        {
            key.Dispose();
            throw;
        }

        return state.Entries[^1].Info;
    }

    private T Mutate<T>(Func<KeyringState, T> change)
    {
        var result = default(T)!;
        _store.Update(SecretName, current =>
        {
            using var state = current is null ? new KeyringState() : KeyringSerializer.Deserialize(current);
            result = change(state);
            return KeyringSerializer.Serialize(state);
        });
        return result;
    }

    private KeyringState Load()
    {
        var data = _store.GetBytes(SecretName);
        if (data is null)
        {
            return new KeyringState();
        }

        try
        {
            return KeyringSerializer.Deserialize(data);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(data);
        }
    }
}
