namespace Laganor.Core.Crypto;

public enum MasterKeyState
{
    Active,
    Retired,
}

public sealed record MasterKeyInfo(KeyId Id, DateTimeOffset CreatedUtc, MasterKeyState State);

public interface IKeyring
{
    IReadOnlyList<MasterKeyInfo> List();

    MasterKeyInfo CreateFirstKey();

    MasterKeyInfo Rotate();

    string ExportForEscrow(KeyId id, string passphrase, int iterations = KeyEscrow.DefaultIterations);

    MasterKeyInfo ImportFromEscrow(string escrowDocument, string passphrase, bool activate = false);

    void RemoveRetiredKey(KeyId id, string confirmation);
}
