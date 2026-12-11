namespace Laganor.Core.Crypto;

internal interface IMasterKeySource
{
    MasterKey? FindActiveKey();

    MasterKey? FindKey(KeyId id);
}
