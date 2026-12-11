namespace Laganor.Core.Crypto;

internal sealed class KeyringEntry
{
    public KeyringEntry(MasterKey key, DateTimeOffset createdUtc, MasterKeyState state)
    {
        Key = key;
        CreatedUtc = createdUtc;
        State = state;
    }

    public MasterKey Key { get; }

    public DateTimeOffset CreatedUtc { get; }

    public MasterKeyState State { get; set; }

    public MasterKeyInfo Info => new(Key.Id, CreatedUtc, State);
}

internal sealed class KeyringState : IDisposable
{
    public List<KeyringEntry> Entries { get; } = [];

    public KeyringEntry? Active => Entries.Find(e => e.State == MasterKeyState.Active);

    public KeyringEntry? Find(KeyId id) => Entries.Find(e => e.Key.Id == id);

    public void Add(MasterKey key, DateTimeOffset createdUtc, MasterKeyState state)
    {
        if (state == MasterKeyState.Active && Active is { } previous)
        {
            previous.State = MasterKeyState.Retired;
        }

        Entries.Add(new KeyringEntry(key, createdUtc, state));
    }

    public void Dispose()
    {
        foreach (var entry in Entries)
        {
            entry.Key.Dispose();
        }
    }
}
