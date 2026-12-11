using Laganor.Core.Secrets;
using Xunit;

namespace Laganor.Core.Tests.Secrets;

public sealed class VaultKeyTests
{
    [Fact]
    public void TheIdIsDerivedFromTheKeyAndDiffersFromAMasterKeyId()
    {
        var raw = Enumerable.Range(0, VaultKey.Size).Select(i => (byte)i).ToArray();
        using var key = VaultKey.FromBytes(raw);
        using var again = VaultKey.FromBytes(raw);
        using var master = Laganor.Core.Crypto.MasterKey.FromBytes(raw);

        Assert.Equal(key.Id, again.Id);
        Assert.NotEqual(master.Id, key.Id);
    }

    [Fact]
    public void TextNeverContainsKeyBytes()
    {
        using var key = VaultKey.Generate();
        var raw = new byte[VaultKey.Size];
        key.CopyTo(raw);

        var text = key.ToString();

        Assert.DoesNotContain(Convert.ToHexString(raw), text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(Convert.ToBase64String(raw), text, StringComparison.Ordinal);
        Assert.Contains(key.Id.ToString(), text, StringComparison.Ordinal);
    }

    [Fact]
    public void DisposedKeysCannotBeUsed()
    {
        var key = VaultKey.Generate();
        key.Dispose();
        key.Dispose();

        Assert.Throws<ObjectDisposedException>(() => key.CopyTo(new byte[VaultKey.Size]));
    }

    [Fact]
    public void WrongLengthsAreRejected()
    {
        Assert.Throws<ArgumentException>(() => VaultKey.FromBytes(new byte[VaultKey.Size - 1]));
        using var key = VaultKey.Generate();
        Assert.Throws<ArgumentException>(() => key.CopyTo(new byte[VaultKey.Size - 1]));
    }
}
