using System.Text.Json.Nodes;
using Laganor.Core.Crypto;
using Xunit;
using static Laganor.Core.Tests.Crypto.CipherTestSupport;

namespace Laganor.Core.Tests.Crypto;

public sealed class KeyEscrowTests : IDisposable
{
    private const string Passphrase = "correct horse battery staple";
    private const int FastIterations = KeyEscrow.MinIterations;

    private readonly MasterKey _key = MasterKey.FromBytes(VectorKey);
    private readonly string _document;

    public KeyEscrowTests()
    {
        _document = KeyEscrow.Export(_key, Passphrase, FastIterations);
    }

    public void Dispose() => _key.Dispose();

    [Fact]
    public void RoundTripRestoresTheSameKey()
    {
        using var imported = KeyEscrow.Import(_document, Passphrase);

        Assert.Equal(_key.Id, imported.Id);
        Assert.Equal(_key.Bytes.ToArray(), imported.Bytes.ToArray());
        Assert.Equal(_key.Id, KeyEscrow.ReadKeyId(_document));
    }

    [Fact]
    public void DocumentIsSelfDescribingAndHoldsNoPlainKey()
    {
        var root = JsonNode.Parse(_document)!.AsObject();

        Assert.Equal(
            ["format", "version", "keyId", "kdf", "iterations", "salt", "nonce", "ciphertext"],
            root.Select(p => p.Key));
        Assert.Equal("laganor-key-escrow", root["format"]!.GetValue<string>());
        Assert.Equal(1, root["version"]!.GetValue<int>());
        Assert.Equal(_key.Id.ToHex(), root["keyId"]!.GetValue<string>());
        Assert.Equal("pbkdf2-hmac-sha256", root["kdf"]!.GetValue<string>());
        Assert.Equal(FastIterations, root["iterations"]!.GetValue<int>());
        Assert.Equal(32, root["salt"]!.GetValue<string>().Length);
        Assert.Equal(24, root["nonce"]!.GetValue<string>().Length);
        Assert.Equal(96, root["ciphertext"]!.GetValue<string>().Length);
        Assert.DoesNotContain(Convert.ToHexString(VectorKey), _document, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(Convert.ToBase64String(VectorKey), _document, StringComparison.Ordinal);
    }

    [Fact]
    public void DefaultExportUsesTheDefaultIterationCountAndFreshRandomness()
    {
        var first = JsonNode.Parse(KeyEscrow.Export(_key, Passphrase))!;
        var second = JsonNode.Parse(KeyEscrow.Export(_key, Passphrase))!;

        Assert.Equal(KeyEscrow.DefaultIterations, first["iterations"]!.GetValue<int>());
        Assert.NotEqual(first["salt"]!.GetValue<string>(), second["salt"]!.GetValue<string>());
        Assert.NotEqual(first["nonce"]!.GetValue<string>(), second["nonce"]!.GetValue<string>());
        Assert.NotEqual(first["ciphertext"]!.GetValue<string>(), second["ciphertext"]!.GetValue<string>());
    }

    [Fact]
    public void WrongPassphraseIsReported()
    {
        var ex = Assert.Throws<KeyringException>(() => KeyEscrow.Import(_document, "correct horse battery stapler"));

        Assert.Equal(KeyringErrors.EscrowWrongPassphrase, ex.Code);
        Assert.Equal(_key.Id, ex.KeyId);
    }

    [Fact]
    public void PassphraseIsNormalizedBeforeUse()
    {
        var composed = "caf\u00e9 au lait for two";
        var decomposed = "cafe\u0301 au lait for two";
        var document = KeyEscrow.Export(_key, composed, FastIterations);

        using var imported = KeyEscrow.Import(document, decomposed);

        Assert.Equal(_key.Id, imported.Id);
    }

    [Theory]
    [InlineData("")]
    [InlineData("elevenchars")]
    [InlineData("           ")]
    [InlineData("\u00e9\u00e9\u00e9\u00e9\u00e9\u00e9e\u0301e\u0301e\u0301e\u0301e\u0301")]
    public void ExportRejectsShortPassphrases(string passphrase)
    {
        var ex = Assert.Throws<KeyringException>(() => KeyEscrow.Export(_key, passphrase, FastIterations));

        Assert.Equal(KeyringErrors.EscrowPassphraseTooShort, ex.Code);
    }

    [Fact]
    public void TwelveCharactersAreEnough()
    {
        var document = KeyEscrow.Export(_key, "twelve chars", FastIterations);

        using var imported = KeyEscrow.Import(document, "twelve chars");
        Assert.Equal(_key.Id, imported.Id);
    }

    [Theory]
    [InlineData(KeyEscrow.MinIterations - 1)]
    [InlineData(KeyEscrow.MaxIterations + 1)]
    public void ExportRejectsIterationCountsOutsideTheRange(int iterations)
        => Assert.Throws<ArgumentOutOfRangeException>(() => KeyEscrow.Export(_key, Passphrase, iterations));

    [Theory]
    [InlineData("keyId")]
    [InlineData("iterations")]
    [InlineData("salt")]
    [InlineData("nonce")]
    [InlineData("ciphertext")]
    public void AlteringAnAuthenticatedFieldFailsAsWrongPassphrase(string field)
    {
        using var other = MasterKey.Generate();
        var root = JsonNode.Parse(_document)!.AsObject();
        root[field] = field switch
        {
            "keyId" => JsonValue.Create(other.Id.ToHex()),
            "iterations" => JsonValue.Create(FastIterations + 1),
            _ => JsonValue.Create(FlipFirstHexDigit(root[field]!.GetValue<string>())),
        };

        var ex = Assert.Throws<KeyringException>(() => KeyEscrow.Import(root.ToJsonString(), Passphrase));

        Assert.Equal(KeyringErrors.EscrowWrongPassphrase, ex.Code);
    }

    [Fact]
    public void AStatedKeyIdThatDoesNotMatchTheDecryptedKeyIsRejected()
    {
        using var other = MasterKey.Generate();
        var salt = Sequence(1, KeyEscrow.SaltSize);
        var nonce = Sequence(2, KeyEscrow.NonceSize);
        var forged = KeyEscrow.Export(other, Passphrase, FastIterations, salt, nonce);
        var root = JsonNode.Parse(forged)!.AsObject();
        var aad = KeyEscrow.AssociatedData(_key.Id, FastIterations, salt, nonce);
        using (var aes = EscrowCipher(salt))
        {
            var sealedKey = new byte[48];
            aes.Encrypt(nonce, other.Bytes, sealedKey.AsSpan(0, 32), sealedKey.AsSpan(32), aad);
            root["ciphertext"] = Convert.ToHexStringLower(sealedKey);
        }

        root["keyId"] = _key.Id.ToHex();

        var ex = Assert.Throws<KeyringException>(() => KeyEscrow.Import(root.ToJsonString(), Passphrase));

        Assert.Equal(KeyringErrors.EscrowKeyIdMismatch, ex.Code);
    }

    [Theory]
    [InlineData(2)]
    [InlineData(0)]
    public void UnsupportedVersionIsReported(int version)
    {
        var root = JsonNode.Parse(_document)!.AsObject();
        root["version"] = version;
        root["argon2"] = "future field";

        var ex = Assert.Throws<KeyringException>(() => KeyEscrow.Import(root.ToJsonString(), Passphrase));

        Assert.Equal(KeyringErrors.EscrowUnsupportedVersion, ex.Code);
    }

    public static TheoryData<string, string?> MalformedEdits => new()
    {
        { "format", "laganor-keyring" },
        { "kdf", "scrypt" },
        { "salt", "00" },
        { "nonce", "zz0102030405060708090a0b" },
        { "ciphertext", "" },
        { "keyId", "not-a-key-id" },
        { "iterations", null },
        { "extra", "x" },
    };

    [Theory]
    [MemberData(nameof(MalformedEdits))]
    public void MalformedDocumentsAreRejected(string field, string? value)
    {
        var root = JsonNode.Parse(_document)!.AsObject();
        if (value is null)
        {
            root.Remove(field);
        }
        else
        {
            root[field] = value;
        }

        var ex = Assert.Throws<KeyringException>(() => KeyEscrow.Import(root.ToJsonString(), Passphrase));

        Assert.Equal(KeyringErrors.EscrowMalformed, ex.Code);
    }

    [Theory]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("[]")]
    [InlineData("{}")]
    public void NonDocumentsAreMalformed(string document)
        => Assert.Equal(
            KeyringErrors.EscrowMalformed,
            Assert.Throws<KeyringException>(() => KeyEscrow.Import(document, Passphrase)).Code);

    [Theory]
    [InlineData(KeyEscrow.MinIterations - 1)]
    [InlineData(KeyEscrow.MaxIterations + 1)]
    public void ImportRejectsIterationCountsOutsideTheRange(int iterations)
    {
        var root = JsonNode.Parse(_document)!.AsObject();
        root["iterations"] = iterations;

        var ex = Assert.Throws<KeyringException>(() => KeyEscrow.Import(root.ToJsonString(), Passphrase));

        Assert.Equal(KeyringErrors.EscrowMalformed, ex.Code);
    }

    [Fact]
    public void OversizedDocumentsAreRejectedBeforeParsing()
    {
        var huge = new string(' ', KeyEscrow.MaxDocumentLength + 1);

        Assert.Equal(
            KeyringErrors.EscrowMalformed,
            Assert.Throws<KeyringException>(() => KeyEscrow.Import(huge, Passphrase)).Code);
    }

    private static string FlipFirstHexDigit(string hex) => (hex[0] == '0' ? '1' : '0') + hex[1..];

    private static System.Security.Cryptography.AesGcm EscrowCipher(byte[] salt)
    {
        var kek = System.Security.Cryptography.Rfc2898DeriveBytes.Pbkdf2(
            System.Text.Encoding.UTF8.GetBytes(Passphrase), salt, FastIterations, System.Security.Cryptography.HashAlgorithmName.SHA256, 32);
        return new System.Security.Cryptography.AesGcm(kek, 16);
    }
}
