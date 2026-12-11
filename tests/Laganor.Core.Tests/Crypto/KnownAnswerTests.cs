using System.Security.Cryptography;
using Laganor.Core.Crypto;
using Xunit;
using static Laganor.Core.Tests.Crypto.CipherTestSupport;

namespace Laganor.Core.Tests.Crypto;

public sealed class KnownAnswerTests
{
    private const string VectorKeyId = "032f97650206c1e3518d98f184f4e33d";

    private const string EmptyPlaintextHex =
        "4c474e52010100010000032f97650206c1e3518d98f184f4e33d202122232425262728292a2b2c2d2e2f303132333435363738393a3b3c3d3e3f"
        + "40414243444546f94312a67cec05e097597497b23b9433ea7dc8e138ae8187d0002ff251b3dbd69e9bd14be996779df80707ea8f4ac85a";

    private const string ThreeChunkHex =
        "4c474e52010100000010032f97650206c1e3518d98f184f4e33d202122232425262728292a2b2c2d2e2f303132333435363738393a3b3c3d3e3f"
        + "404142434445467f65e348d57ee358da6f0d4942b3a2ffedb1e33b34fd14ac4948b3b855c14da2a59cbdc933939f55d160667a485d5edd8291"
        + "36b5b4b29ce6b11702d3759fbc227b59a76d6957b9110aba992337a7138b0119a9ab4c832b19d439cf1313b1840efd28252b1c4043a72302c6"
        + "4d579815c449d4f66b7670a024";

    private const string ExactMultipleHex =
        "4c474e52010100000010032f97650206c1e3518d98f184f4e33d202122232425262728292a2b2c2d2e2f303132333435363738393a3b3c3d3e3f"
        + "404142434445467f65e348d57ee358da6f0d4942b3a2ffedb1e33b34fd14ac4948b3b855c14da2a59cbdc933939f55d160667a485d5edd8291"
        + "36b5b4b29ce6b11702d3759fbc227b59a76d6957b9110aba992337a7138b0119a9ab4c832b19d439cf1313b1840ec021c906a5724070bb36e9"
        + "da85072a45";

    private const string ProductionHeader =
        "4c474e52010100010000032f97650206c1e3518d98f184f4e33d202122232425262728292a2b2c2d2e2f303132333435363738393a3b3c3d3e3f"
        + "40414243444546f94312a67cec05e097597497b23b9433ea7dc8e138ae8187d0002ff251b3dbd6";

    private const int ProductionPlaintextLength = 200_000;
    private const int ProductionCiphertextLength = 200_161;
    private const string ProductionPlaintextSha256 = "e24bc62381f1224fbbb74688663f8f9743b9680b193edd666835e97b06e730eb";
    private const string ProductionCiphertextSha256 = "357622e1dd292315d51b115c225da59cca4e67cf80ddc9dbf21e1e5c8963c8a7";

    private const string EscrowPassphrase = "correct horse battery staple";
    private const int EscrowIterations = 100_000;
    private const string EscrowCiphertext =
        "2859e74717d1d9fa2b1d00b6fe40ecb689db26403cf073d3cb84da46d2ca44b9ca265be6eba8e948a33ef461e999661e";

    [Fact]
    public void KeyIdOfTheVectorKey()
    {
        using var key = MasterKey.FromBytes(VectorKey);

        Assert.Equal(VectorKeyId, key.Id.ToHex());
        Assert.Equal("032f-9765-0206-c1e3-518d-98f1-84f4-e33d", key.Id.ToString());
    }

    [Fact]
    public async Task EmptyPlaintextVector()
        => await AssertVectorAsync(EmptyPlaintextHex, [], BackupCipher.MinChunkSize);

    [Fact]
    public async Task ThreeChunkVectorWithTestOnlyChunkSize()
        => await AssertVectorAsync(ThreeChunkHex, Sequence(0, 40), TinyChunkSize);

    [Fact]
    public async Task ExactMultipleVectorEndsWithAnEmptyFinalChunk()
    {
        await AssertVectorAsync(ExactMultipleHex, Sequence(0, 32), TinyChunkSize);

        var bytes = Convert.FromHexString(ExactMultipleHex);
        Assert.Equal(BackupFileHeader.Size + (2 * (TinyChunkSize + BackupCipher.TagSize)) + BackupCipher.TagSize, bytes.Length);
        Assert.Equal(
            Convert.FromHexString(ThreeChunkHex)[..RecordOffset(TinyChunkSize, 2)],
            bytes[..RecordOffset(TinyChunkSize, 2)]);
    }

    [Fact]
    public async Task ProductionChunkSizeVector()
    {
        using var key = MasterKey.FromBytes(VectorKey);
        var plaintext = Pattern(ProductionPlaintextLength);
        Assert.Equal(ProductionPlaintextSha256, Convert.ToHexStringLower(SHA256.HashData(plaintext)));

        var ciphertext = await EncryptAsync(key, plaintext, BackupCipher.MinChunkSize, VectorSalt, VectorNoncePrefix);

        Assert.Equal(ProductionCiphertextLength, ciphertext.Length);
        Assert.Equal(ProductionHeader, Convert.ToHexStringLower(ciphertext.AsSpan(0, BackupFileHeader.Size)));
        Assert.Equal(ProductionCiphertextSha256, Convert.ToHexStringLower(SHA256.HashData(ciphertext)));

        using var source = new MemoryStream(ciphertext);
        using var destination = new MemoryStream();
        await BackupCipher.DecryptAsync(source, destination, key, TestContext.Current.CancellationToken);
        Assert.Equal(plaintext, destination.ToArray());
    }

    [Fact]
    public void EscrowVector()
    {
        using var key = MasterKey.FromBytes(VectorKey);

        var document = KeyEscrow.Export(key, EscrowPassphrase, EscrowIterations, Sequence(0x50, 16), Sequence(0x60, 12));

        var expected = "{\n"
            + "  \"format\": \"laganor-key-escrow\",\n"
            + "  \"version\": 1,\n"
            + $"  \"keyId\": \"{VectorKeyId}\",\n"
            + "  \"kdf\": \"pbkdf2-hmac-sha256\",\n"
            + "  \"iterations\": 100000,\n"
            + "  \"salt\": \"505152535455565758595a5b5c5d5e5f\",\n"
            + "  \"nonce\": \"606162636465666768696a6b\",\n"
            + $"  \"ciphertext\": \"{EscrowCiphertext}\"\n"
            + "}\n";
        Assert.Equal(expected, document);

        using var imported = KeyEscrow.Import(expected, EscrowPassphrase);
        Assert.Equal(key.Id, imported.Id);
    }

    private static async Task AssertVectorAsync(string expectedHex, byte[] plaintext, int chunkSize)
    {
        using var key = MasterKey.FromBytes(VectorKey);

        var ciphertext = await EncryptAsync(key, plaintext, chunkSize, VectorSalt, VectorNoncePrefix);

        Assert.Equal(expectedHex, Convert.ToHexStringLower(ciphertext));
        Assert.Equal(plaintext, await DecryptAsync(key, Convert.FromHexString(expectedHex)));
    }
}
