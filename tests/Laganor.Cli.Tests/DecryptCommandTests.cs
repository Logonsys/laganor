using System.Globalization;
using Laganor.Core.Crypto;
using Xunit;

namespace Laganor.Cli.Tests;

public sealed class DecryptCommandTests : IDisposable
{
    private readonly CliWorkspace _workspace = new();

    public void Dispose() => _workspace.Dispose();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task DecryptsWithAnEscrowAndAPassphraseFile()
    {
        var result = await Decrypt("--escrow", _workspace.EscrowPath, "--passphrase-file", _workspace.PassphrasePath);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(_workspace.Plaintext, File.ReadAllBytes(_workspace.OutputPath));
        Assert.Contains("Format version:  1", result.Output, StringComparison.Ordinal);
        Assert.Contains($"Key id:          {_workspace.Key.Id}", result.Output, StringComparison.Ordinal);
        Assert.Contains("Chunk size:      65,536 bytes", result.Output, StringComparison.Ordinal);
        Assert.Contains(
            string.Format(CultureInfo.GetCultureInfo("en"), "Decrypted {0:N0} bytes into {1}.", _workspace.Plaintext.Length, _workspace.OutputPath),
            result.Output,
            StringComparison.Ordinal);
        Assert.Empty(result.Error);
        Assert.Empty(_workspace.LeftoverTemporaryFiles());
        AssertNoSecrets(result);
    }

    [Fact]
    public async Task AZstdBackupIsDecompressedUnlessTheOutputKeepsTheZstName()
    {
        var text = System.Text.Encoding.UTF8.GetBytes(string.Concat(Enumerable.Repeat("INSERT INTO t VALUES (1); ", 5000)));
        using var compressor = new ZstdSharp.Compressor(3);
        var compressed = compressor.Wrap(text).ToArray();
        var encrypted = Path.Combine(_workspace.Directory, "shop_20261210_000000Z.sql.zst.enc");
        using (var output = File.Create(encrypted))
        {
            await BackupCipher.EncryptAsync(new MemoryStream(compressed), output, _workspace.Key, BackupCipher.MinChunkSize, Ct);
        }

        var plain = Path.Combine(_workspace.Directory, "shop.sql");
        var decoded = await Cli.RunAsync(["decrypt", "--in", encrypted, "--out", plain, "--key-hex-file", _workspace.KeyHexPath], cancellationToken: Ct);
        var raw = Path.Combine(_workspace.Directory, "shop.sql.zst");
        var kept = await Cli.RunAsync(["decrypt", "--in", encrypted, "--out", raw, "--key-hex-file", _workspace.KeyHexPath], cancellationToken: Ct);

        Assert.Equal(0, decoded.ExitCode);
        Assert.Equal(text, File.ReadAllBytes(plain));
        Assert.Contains("Decrypted and decompressed", decoded.Output, StringComparison.Ordinal);
        Assert.Equal(0, kept.ExitCode);
        Assert.Equal(compressed, File.ReadAllBytes(raw));
        Assert.Empty(_workspace.LeftoverTemporaryFiles());
    }

    [Fact]
    public async Task DecryptsWithAKeyHexFile()
    {
        var result = await Decrypt("--key-hex-file", _workspace.KeyHexPath);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(_workspace.Plaintext, File.ReadAllBytes(_workspace.OutputPath));
        AssertNoSecrets(result);
    }

    [Fact]
    public async Task ReadsThePassphraseFromStandardInputWhenNoFileIsGiven()
    {
        var result = await Cli.RunAsync(
            ["decrypt", "--in", _workspace.EncryptedPath, "--out", _workspace.OutputPath, "--escrow", _workspace.EscrowPath],
            standardInput: CliWorkspace.Passphrase + "\n",
            cancellationToken: Ct);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(_workspace.Plaintext, File.ReadAllBytes(_workspace.OutputPath));
        AssertNoSecrets(result);
    }

    [Fact]
    public async Task AKeyFromAnotherFileIsTheWrongKey()
    {
        var otherHex = _workspace.Write("other.hex", Convert.ToHexString(OtherKeyBytes(out var otherKey)));

        var result = await Decrypt("--key-hex-file", otherHex);

        Assert.Equal(3, result.ExitCode);
        Assert.Contains(otherKey.Id.ToString(), result.Error, StringComparison.Ordinal);
        Assert.Contains(_workspace.Key.Id.ToString(), result.Error, StringComparison.Ordinal);
        AssertNoOutput();
        otherKey.Dispose();
    }

    [Fact]
    public async Task AnEscrowForAnotherKeyIsTheWrongKeyBeforeAnyPassphraseIsRead()
    {
        using var other = MasterKey.Generate();
        var escrow = _workspace.Write("other-escrow.json", KeyEscrow.Export(other, CliWorkspace.Passphrase, KeyEscrow.MinIterations));

        var result = await Decrypt("--escrow", escrow);

        Assert.Equal(3, result.ExitCode);
        Assert.DoesNotContain("passphrase:", result.All, StringComparison.OrdinalIgnoreCase);
        AssertNoOutput();
    }

    [Fact]
    public async Task AWrongPassphraseIsReported()
    {
        var wrong = _workspace.Write("wrong.txt", "not the right passphrase");

        var result = await Decrypt("--escrow", _workspace.EscrowPath, "--passphrase-file", wrong);

        Assert.Equal(8, result.ExitCode);
        Assert.DoesNotContain("not the right passphrase", result.All, StringComparison.Ordinal);
        AssertNoOutput();
    }

    [Fact]
    public async Task ACorruptedChunkIsReportedAndLeavesNoOutput()
    {
        var bytes = File.ReadAllBytes(_workspace.EncryptedPath);
        bytes[BackupFileHeader.Size + (2 * BackupCipher.MinChunkSize)] ^= 0x01;
        File.WriteAllBytes(_workspace.EncryptedPath, bytes);

        var result = await Decrypt("--key-hex-file", _workspace.KeyHexPath);

        Assert.Equal(5, result.ExitCode);
        AssertNoOutput();
    }

    [Fact]
    public async Task ATruncatedFileIsReported()
    {
        var bytes = File.ReadAllBytes(_workspace.EncryptedPath);
        File.WriteAllBytes(_workspace.EncryptedPath, bytes[..(BackupFileHeader.Size + BackupCipher.MinChunkSize + BackupCipher.TagSize + 10)]);

        var result = await Decrypt("--key-hex-file", _workspace.KeyHexPath);

        Assert.Equal(6, result.ExitCode);
        AssertNoOutput();
    }

    [Fact]
    public async Task ATruncatedHeaderIsReported()
    {
        var bytes = File.ReadAllBytes(_workspace.EncryptedPath);
        File.WriteAllBytes(_workspace.EncryptedPath, bytes[..40]);

        var result = await Decrypt("--key-hex-file", _workspace.KeyHexPath);

        Assert.Equal(6, result.ExitCode);
        AssertNoOutput();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnUnknownOrUnsupportedFormatIsReported(bool laterVersion)
    {
        var bytes = File.ReadAllBytes(_workspace.EncryptedPath);
        if (laterVersion)
        {
            bytes[4] = 2;
        }
        else
        {
            bytes = "PK\u0003\u0004 not a backup"u8.ToArray();
        }

        File.WriteAllBytes(_workspace.EncryptedPath, bytes);

        var result = await Decrypt("--key-hex-file", _workspace.KeyHexPath);

        Assert.Equal(7, result.ExitCode);
        AssertNoOutput();
    }

    [Theory]
    [InlineData("0011")]
    [InlineData("zz00000000000000000000000000000000000000000000000000000000000000")]
    [InlineData("00000000000000000000000000000000000000000000000000000000000000000000")]
    public async Task AMalformedKeyFileIsInvalidKeyMaterial(string content)
    {
        var path = _workspace.Write("bad.hex", content);

        var result = await Decrypt("--key-hex-file", path);

        Assert.Equal(9, result.ExitCode);
        Assert.DoesNotContain(content, result.All, StringComparison.Ordinal);
        AssertNoOutput();
    }

    [Fact]
    public async Task AMalformedEscrowIsInvalidKeyMaterial()
    {
        var path = _workspace.Write("bad-escrow.json", "{\"format\":\"laganor-key-escrow\",\"version\":1}");

        var result = await Decrypt("--escrow", path, "--passphrase-file", _workspace.PassphrasePath);

        Assert.Equal(9, result.ExitCode);
        AssertNoOutput();
    }

    [Fact]
    public async Task AMissingInputIsAnIoError()
    {
        var result = await Cli.RunAsync(
            ["decrypt", "--in", Path.Combine(_workspace.Directory, "absent.enc"), "--out", _workspace.OutputPath, "--key-hex-file", _workspace.KeyHexPath],
            cancellationToken: Ct);

        Assert.Equal(10, result.ExitCode);
        Assert.Contains("absent.enc", result.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AMissingOutputDirectoryIsAnIoError()
    {
        var result = await Cli.RunAsync(
            ["decrypt", "--in", _workspace.EncryptedPath, "--out", Path.Combine(_workspace.Directory, "nowhere", "x.bak"), "--key-hex-file", _workspace.KeyHexPath],
            cancellationToken: Ct);

        Assert.Equal(10, result.ExitCode);
    }

    [Fact]
    public async Task AnExistingOutputIsNotOverwrittenWithoutForce()
    {
        File.WriteAllText(_workspace.OutputPath, "keep me");

        var refused = await Decrypt("--key-hex-file", _workspace.KeyHexPath);

        Assert.Equal(11, refused.ExitCode);
        Assert.Equal("keep me", File.ReadAllText(_workspace.OutputPath));

        var forced = await Decrypt("--key-hex-file", _workspace.KeyHexPath, "--force");

        Assert.Equal(0, forced.ExitCode);
        Assert.Equal(_workspace.Plaintext, File.ReadAllBytes(_workspace.OutputPath));
        Assert.Empty(_workspace.LeftoverTemporaryFiles());
    }

    [Fact]
    public async Task AFailedDecryptionLeavesAnExistingOutputUntouchedEvenWithForce()
    {
        File.WriteAllText(_workspace.OutputPath, "keep me");
        var bytes = File.ReadAllBytes(_workspace.EncryptedPath);
        bytes[^1] ^= 0x01;
        File.WriteAllBytes(_workspace.EncryptedPath, bytes);

        var result = await Decrypt("--key-hex-file", _workspace.KeyHexPath, "--force");

        Assert.Equal(5, result.ExitCode);
        Assert.Equal("keep me", File.ReadAllText(_workspace.OutputPath));
        Assert.Empty(_workspace.LeftoverTemporaryFiles());
    }

    [Theory]
    [InlineData("--key")]
    [InlineData("--key-hex")]
    [InlineData("--passphrase")]
    [InlineData("--password")]
    public async Task SecretsAreNeverAcceptedAsArgumentsAndNeverEchoed(string option)
    {
        const string Secret = "00112233445566778899aabbccddeeff00112233445566778899aabbccddeeff";

        var spaced = await Decrypt(option, Secret);
        var joined = await Decrypt(option + "=" + Secret);

        foreach (var result in new[] { spaced, joined })
        {
            Assert.Equal(2, result.ExitCode);
            Assert.Contains(option + " is not accepted", result.Error, StringComparison.Ordinal);
            Assert.DoesNotContain(Secret, result.All, StringComparison.Ordinal);
        }

        AssertNoOutput();
    }

    [Fact]
    public async Task AStrayPositionalValueIsRejectedWithoutBeingEchoed()
    {
        const string Stray = "my-secret-passphrase-typed-by-mistake";

        var result = await Decrypt("--key-hex-file", _workspace.KeyHexPath, Stray);

        Assert.Equal(2, result.ExitCode);
        Assert.DoesNotContain(Stray, result.All, StringComparison.Ordinal);
        Assert.Contains("position", result.Error, StringComparison.Ordinal);
    }

    [Theory]
    [MemberData(nameof(UsageErrors))]
    public async Task UsageErrorsExitWithTwo(string[] arguments, string expected)
    {
        var result = await Cli.RunAsync(arguments, cancellationToken: Ct);

        Assert.Equal(2, result.ExitCode);
        Assert.Contains(expected, result.Error, StringComparison.Ordinal);
        Assert.Empty(result.Output);
    }

    public static TheoryData<string[], string> UsageErrors() => new()
    {
        { ["decrypt", "--in", "a.enc", "--out", "a"], "Give exactly one of --escrow and --key-hex-file." },
        { ["decrypt", "--in", "a.enc", "--out", "a", "--escrow", "e", "--key-hex-file", "k"], "Give exactly one of" },
        { ["decrypt", "--in", "a.enc", "--out", "a", "--key-hex-file", "k", "--passphrase-file", "p"], "--passphrase-file can only be used with --escrow." },
        { ["decrypt", "--out", "a", "--key-hex-file", "k"], "--in is required." },
        { ["decrypt", "--in", "a.enc", "--key-hex-file", "k"], "--out is required." },
        { ["decrypt", "--in", "a.enc", "--in", "b.enc"], "--in was given more than once." },
        { ["decrypt", "--in"], "--in needs a value." },
        { ["decrypt", "--in", "a.enc", "--out", "a.enc", "--key-hex-file", "k"], "--in and --out must name different files." },
        { ["decrypt", "--bogus", "x"], "Unknown option --bogus." },
        { ["restore"], "Unknown command." },
        { ["--lang", "de", "--help"], "Unsupported language." },
        { ["--lang"], "--lang needs a value." },
    };

    private Task<CliResult> Decrypt(params string[] extra)
        => Cli.RunAsync(["decrypt", "--in", _workspace.EncryptedPath, "--out", _workspace.OutputPath, .. extra], cancellationToken: Ct);

    private void AssertNoOutput()
    {
        Assert.False(File.Exists(_workspace.OutputPath));
        Assert.Empty(_workspace.LeftoverTemporaryFiles());
    }

    private void AssertNoSecrets(CliResult result)
    {
        Assert.DoesNotContain(_workspace.KeyHex, result.All, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(Convert.ToBase64String(_workspace.KeyBytes), result.All, StringComparison.Ordinal);
        Assert.DoesNotContain(CliWorkspace.Passphrase, result.All, StringComparison.Ordinal);
        Assert.DoesNotContain("horse", result.All, StringComparison.Ordinal);
    }

    private static byte[] OtherKeyBytes(out MasterKey key)
    {
        var bytes = System.Security.Cryptography.RandomNumberGenerator.GetBytes(MasterKey.Size);
        key = MasterKey.FromBytes(bytes);
        return bytes;
    }
}
