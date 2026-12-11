using Laganor.Core.Secrets;
using Xunit;

namespace Laganor.Core.Tests.Secrets;

public sealed class VaultIntegrityTests : IDisposable
{
    private readonly VaultTestContext _context = new();

    public void Dispose() => _context.Dispose();

    [Fact]
    public void EverySingleBitFlipIsDetectedAndNothingIsReturned()
    {
        var original = CreateVault();
        var allowed = new[]
        {
            SecretVaultErrors.Corrupted,
            SecretVaultErrors.UnsupportedVersion,
            SecretVaultErrors.ProtectorMismatch,
            SecretVaultErrors.WrongKey,
        };

        for (var index = 0; index < original.Length; index++)
        {
            foreach (var bit in new byte[] { 0x01, 0x80 })
            {
                var tampered = (byte[])original.Clone();
                tampered[index] ^= bit;
                File.WriteAllBytes(_context.VaultPath, tampered);

                var ex = Assert.Throws<SecretVaultException>(() => _context.CreateStore().GetBytes("db-password-main"));

                Assert.Contains(ex.Code, allowed);
            }
        }
    }

    [Fact]
    public void TamperingWithTheCiphertextOrTagIsCorruption()
    {
        var original = CreateVault();
        var headerLength = VaultFormat.HeaderLength(4);

        foreach (var index in new[] { headerLength, original.Length / 2, original.Length - 1 })
        {
            var tampered = (byte[])original.Clone();
            tampered[index] ^= 0x10;
            File.WriteAllBytes(_context.VaultPath, tampered);

            Assert.Equal(SecretVaultErrors.Corrupted, Code(() => _context.CreateStore().Names()));
        }
    }

    [Fact]
    public void TamperingWithTheNonceIsCorruption()
    {
        var tampered = CreateVault();
        tampered[VaultFormat.HeaderLength(4) - 1] ^= 0x01;
        File.WriteAllBytes(_context.VaultPath, tampered);

        Assert.Equal(SecretVaultErrors.Corrupted, Code(() => _context.CreateStore().Names()));
    }

    [Fact]
    public void TamperingWithTheKeyIdIsReportedAsWrongKey()
    {
        var tampered = CreateVault();
        tampered[12] ^= 0x01;
        File.WriteAllBytes(_context.VaultPath, tampered);

        Assert.Equal(SecretVaultErrors.WrongKey, Code(() => _context.CreateStore().Names()));
    }

    [Fact]
    public void AnUnknownVersionIsReportedAsUnsupported()
    {
        var file = CreateVault();
        file[4] = 2;
        File.WriteAllBytes(_context.VaultPath, file);

        var ex = Assert.Throws<SecretVaultException>(() => _context.CreateStore().GetBytes("db-password-main"));

        Assert.Equal(SecretVaultErrors.UnsupportedVersion, ex.Code);
        Assert.Contains("2", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AForeignFileIsReportedAsCorrupted()
    {
        Directory.CreateDirectory(_context.DataDirectory);
        File.WriteAllText(_context.VaultPath, "{\"secrets\":{}}");

        Assert.Equal(SecretVaultErrors.Corrupted, Code(() => _context.CreateStore().Names()));
    }

    [Fact]
    public void EveryTruncationIsDetected()
    {
        var original = CreateVault();

        for (var length = 0; length < original.Length; length++)
        {
            File.WriteAllBytes(_context.VaultPath, original[..length]);

            Assert.Equal(SecretVaultErrors.Corrupted, Code(() => _context.CreateStore().GetBytes("db-password-main")));
        }
    }

    [Fact]
    public void AppendedDataIsDetected()
    {
        var original = CreateVault();
        File.WriteAllBytes(_context.VaultPath, [.. original, 0]);

        Assert.Equal(SecretVaultErrors.Corrupted, Code(() => _context.CreateStore().Names()));
    }

    [Fact]
    public void AnOversizedFileIsRejectedBeforeItIsRead()
    {
        Directory.CreateDirectory(_context.DataDirectory);
        using (var stream = File.Create(_context.VaultPath))
        {
            stream.SetLength(VaultFormat.MaxFileSize + 1L);
        }

        Assert.Equal(SecretVaultErrors.Corrupted, Code(() => _context.CreateStore().Names()));
    }

    [Fact]
    public void ACorruptVaultIsNeverOverwrittenByAWrite()
    {
        var tampered = CreateVault();
        tampered[^1] ^= 0x01;
        File.WriteAllBytes(_context.VaultPath, tampered);

        Assert.Equal(SecretVaultErrors.Corrupted, Code(() => _context.CreateStore().SetBytes("other", [1])));

        Assert.Equal(tampered, File.ReadAllBytes(_context.VaultPath));
    }

    [Fact]
    public void AuthenticatedButMalformedPayloadsAreCorruption()
    {
        Directory.CreateDirectory(_context.DataDirectory);
        using var key = VaultKey.Generate();
        _context.Protector.SetCurrent(key);
        byte[][] payloads =
        [
            [],
            new byte[15],
            [.. new byte[16], 0, 0, 0, 1],
            [.. new byte[16], 0, 0, 0, 1, 1, (byte)'A', 0, 0, 0, 0],
            [.. new byte[16], 0, 0, 0, 2, 1, (byte)'b', 0, 0, 0, 0, 1, (byte)'a', 0, 0, 0, 0],
            [.. new byte[16], 0, 0, 0, 1, 1, (byte)'a', 0, 0, 0, 5, 1],
            [.. new byte[16], 0, 0, 0, 0, 9],
        ];

        foreach (var payload in payloads)
        {
            File.WriteAllBytes(_context.VaultPath, VaultFormat.Seal(key, "test", payload));

            Assert.Equal(SecretVaultErrors.Corrupted, Code(() => _context.CreateStore().Names()));
        }
    }

    private byte[] CreateVault()
    {
        var store = _context.CreateStore();
        store.SetString("db-password-main", "correct horse battery staple");
        store.SetBytes("api-token", [9, 8, 7]);
        return File.ReadAllBytes(_context.VaultPath);
    }

    private static string Code(Action action) => Assert.Throws<SecretVaultException>(action).Code;

    private static string Code<T>(Func<T> action) => Assert.Throws<SecretVaultException>(() => action()).Code;
}
