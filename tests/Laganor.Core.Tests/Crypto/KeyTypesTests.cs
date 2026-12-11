using Laganor.Core.Crypto;
using Xunit;
using static Laganor.Core.Tests.Crypto.CipherTestSupport;

namespace Laganor.Core.Tests.Crypto;

public sealed class KeyTypesTests
{
    [Fact]
    public void KeyIdIsDerivedFromTheKeyAndStableAcrossInstances()
    {
        using var first = MasterKey.FromBytes(VectorKey);
        using var second = MasterKey.FromBytes(VectorKey);
        using var other = MasterKey.Generate();

        Assert.Equal(first.Id, second.Id);
        Assert.NotEqual(first.Id, other.Id);
    }

    [Theory]
    [InlineData("032f97650206c1e3518d98f184f4e33d")]
    [InlineData("032F97650206C1E3518D98F184F4E33D")]
    [InlineData("032f-9765-0206-c1e3-518d-98f1-84f4-e33d")]
    public void KeyIdParsesPlainAndGroupedHex(string text)
    {
        Assert.True(KeyId.TryParse(text, out var id));
        Assert.Equal("032f97650206c1e3518d98f184f4e33d", id.ToHex());
        Assert.Equal(id, KeyId.Parse(id.ToString()));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("032f97650206c1e3518d98f184f4e33")]
    [InlineData("032f97650206c1e3518d98f184f4e33dd")]
    [InlineData("032f97650206c1e3518d98f184f4e33g")]
    [InlineData("032f-9765-0206-c1e3-518d-98f1-84f4e-33d")]
    [InlineData("032f_9765_0206_c1e3_518d_98f1_84f4_e33d")]
    [InlineData(" 32f97650206c1e3518d98f184f4e33d")]
    public void KeyIdRejectsMalformedText(string? text)
    {
        Assert.False(KeyId.TryParse(text, out _));
        if (text is not null)
        {
            Assert.Throws<FormatException>(() => KeyId.Parse(text));
        }
    }

    [Fact]
    public void KeyIdRoundTripsThroughBytes()
    {
        var bytes = Sequence(0xA0, KeyId.Size);
        var id = KeyId.FromBytes(bytes);

        Assert.Equal(bytes, id.ToByteArray());
        Assert.Throws<ArgumentException>(() => KeyId.FromBytes(new byte[15]));
        Assert.Throws<ArgumentException>(() => id.WriteTo(new byte[15]));
    }

    [Fact]
    public void MasterKeyNeverPrintsItsBytes()
    {
        using var key = MasterKey.FromBytes(VectorKey);

        var text = key.ToString();

        Assert.Contains(key.Id.ToString(), text, StringComparison.Ordinal);
        Assert.DoesNotContain(Convert.ToHexString(VectorKey), text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(Convert.ToBase64String(VectorKey), text, StringComparison.Ordinal);
    }

    [Fact]
    public void KeyInfoNeverPrintsKeyBytes()
    {
        using var key = MasterKey.FromBytes(VectorKey);
        var info = new MasterKeyInfo(key.Id, DateTimeOffset.UnixEpoch, MasterKeyState.Active);

        Assert.DoesNotContain(Convert.ToHexString(VectorKey), info.ToString(), StringComparison.OrdinalIgnoreCase);
        Assert.Contains(key.Id.ToString(), info.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void MasterKeyRequiresExactly32Bytes()
    {
        Assert.Throws<ArgumentException>(() => MasterKey.FromBytes(new byte[31]));
        Assert.Throws<ArgumentException>(() => MasterKey.FromBytes(new byte[33]));
    }

    [Fact]
    public void DisposedMasterKeyIsZeroedAndUnusable()
    {
        var key = MasterKey.FromBytes(VectorKey);
        var clone = key.Clone();
        var storage = (byte[])typeof(MasterKey)
            .GetField("_bytes", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
            .GetValue(key)!;

        key.Dispose();
        key.Dispose();

        Assert.All(storage, b => Assert.Equal(0, b));
        Assert.Throws<ObjectDisposedException>(() => key.Bytes.Length);
        Assert.Equal(VectorKey, clone.Bytes.ToArray());
        clone.Dispose();
    }

    [Fact]
    public void GeneratedKeysAreDistinct()
    {
        using var a = MasterKey.Generate();
        using var b = MasterKey.Generate();

        Assert.NotEqual(a.Bytes.ToArray(), b.Bytes.ToArray());
    }
}
