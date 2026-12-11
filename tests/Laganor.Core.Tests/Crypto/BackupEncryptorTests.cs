using Laganor.Core.Configuration;
using Laganor.Core.Crypto;
using Laganor.Core.Tests.Fakes;
using Xunit;
using static Laganor.Core.Tests.Crypto.CipherTestSupport;

namespace Laganor.Core.Tests.Crypto;

public sealed class BackupEncryptorTests : IDisposable
{
    private readonly TempDirectory _temp = new();
    private readonly InMemorySecretStore _store = new();
    private readonly LaganorOptions _options = new();
    private readonly Keyring _keyring;

    public BackupEncryptorTests()
    {
        _keyring = new Keyring(_store, new ManualTimeProvider(DateTimeOffset.UnixEpoch));
        _options.Encryption.ChunkSize = BackupCipher.MinChunkSize;
    }

    public void Dispose() => _temp.Dispose();

    private BackupEncryptor CreateEncryptor() => new(_keyring, new StaticOptionsMonitor<LaganorOptions>(_options));

    [Fact]
    public void DefaultChunkSizeIsFourMebibytes()
        => Assert.Equal(4 * 1024 * 1024, new EncryptionOptions().ChunkSize);

    [Fact]
    public async Task EncryptsWithTheActiveKeyAndConfiguredChunkSize()
    {
        var active = _keyring.CreateFirstKey();
        var plaintext = Pattern((2 * BackupCipher.MinChunkSize) + 9);

        var ciphertext = await EncryptAsync(plaintext);

        var header = await BackupFileHeader.ReadAsync(new MemoryStream(ciphertext), TestContext.Current.CancellationToken);
        Assert.Equal(active.Id, header.KeyId);
        Assert.Equal(BackupCipher.MinChunkSize, header.ChunkSize);
        Assert.Equal(plaintext, await DecryptAsync(ciphertext));
    }

    [Fact]
    public async Task FilesEncryptedBeforeRotationStillDecryptAfterIt()
    {
        var first = _keyring.CreateFirstKey();
        var before = Pattern(1000, seed: 1);
        var oldFile = await EncryptAsync(before);

        var second = _keyring.Rotate();
        var after = Pattern(1000, seed: 2);
        var newFile = await EncryptAsync(after);

        Assert.Equal(first.Id, (await BackupFileHeader.ReadAsync(new MemoryStream(oldFile), TestContext.Current.CancellationToken)).KeyId);
        Assert.Equal(second.Id, (await BackupFileHeader.ReadAsync(new MemoryStream(newFile), TestContext.Current.CancellationToken)).KeyId);
        Assert.Equal(before, await DecryptAsync(oldFile));
        Assert.Equal(after, await DecryptAsync(newFile));
    }

    [Fact]
    public async Task ReimportedEscrowedKeyDecryptsOldFilesInAFreshKeyring()
    {
        var info = _keyring.CreateFirstKey();
        var plaintext = Pattern(500);
        var ciphertext = await EncryptAsync(plaintext);
        var escrow = _keyring.ExportForEscrow(info.Id, "recovery passphrase", KeyEscrow.MinIterations);

        var freshKeyring = new Keyring(new InMemorySecretStore(), TimeProvider.System);
        freshKeyring.ImportFromEscrow(escrow, "recovery passphrase");
        var encryptor = new BackupEncryptor(freshKeyring, new StaticOptionsMonitor<LaganorOptions>(_options));

        using var destination = new MemoryStream();
        await encryptor.DecryptAsync(new MemoryStream(ciphertext), destination, TestContext.Current.CancellationToken);
        Assert.Equal(plaintext, destination.ToArray());
    }

    [Fact]
    public async Task UnknownKeyIsReportedWithItsId()
    {
        _keyring.CreateFirstKey();
        using var foreignKey = MasterKey.Generate();
        using var foreign = new MemoryStream();
        await BackupCipher.EncryptAsync(new MemoryStream([1, 2, 3]), foreign, foreignKey, BackupCipher.MinChunkSize, TestContext.Current.CancellationToken);

        var ex = await Assert.ThrowsAsync<BackupEncryptionException>(() => DecryptAsync(foreign.ToArray()));

        Assert.Equal(BackupEncryptionErrors.UnknownKey, ex.Code);
        Assert.Equal(foreignKey.Id, ex.KeyId);
        Assert.Contains(foreignKey.Id.ToString(), ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TamperedKeyIdIsReportedAsUnknownKey()
    {
        _keyring.CreateFirstKey();
        var ciphertext = await EncryptAsync(Pattern(10));
        ciphertext[BackupFileHeader.KeyIdOffset] ^= 0x01;

        var ex = await Assert.ThrowsAsync<BackupEncryptionException>(() => DecryptAsync(ciphertext));

        Assert.Equal(BackupEncryptionErrors.UnknownKey, ex.Code);
    }

    [Fact]
    public async Task TamperedHeaderUnderAKnownKeyIsReportedAsCorrupted()
    {
        _keyring.CreateFirstKey();
        var ciphertext = await EncryptAsync(Pattern(10));
        ciphertext[BackupFileHeader.SaltOffset] ^= 0x01;

        var ex = await Assert.ThrowsAsync<BackupEncryptionException>(() => DecryptAsync(ciphertext));

        Assert.Equal(BackupEncryptionErrors.Corrupted, ex.Code);
    }

    [Fact]
    public async Task EncryptWithoutAnActiveKeyFails()
    {
        var ex = await Assert.ThrowsAsync<BackupEncryptionException>(() => EncryptAsync([1]));

        Assert.Equal(BackupEncryptionErrors.NoActiveKey, ex.Code);
    }

    [Fact]
    public async Task InvalidConfiguredChunkSizeIsRejected()
    {
        _keyring.CreateFirstKey();
        _options.Encryption.ChunkSize = 1024;

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => EncryptAsync([1]));
    }

    [Fact]
    public async Task FileHelpersRoundTrip()
    {
        _keyring.CreateFirstKey();
        var plain = Path.Combine(_temp.Path, "db.bak");
        var encrypted = plain + ".enc";
        var restored = Path.Combine(_temp.Path, "restored.bak");
        var plaintext = Pattern((3 * BackupCipher.MinChunkSize) + 1);
        await File.WriteAllBytesAsync(plain, plaintext, TestContext.Current.CancellationToken);

        await CreateEncryptor().EncryptAsync(plain, encrypted, TestContext.Current.CancellationToken);
        await CreateEncryptor().DecryptAsync(encrypted, restored, TestContext.Current.CancellationToken);

        Assert.Equal(plaintext, await File.ReadAllBytesAsync(restored, TestContext.Current.CancellationToken));
        Assert.NotEqual(plaintext.Length, new FileInfo(encrypted).Length);
    }

    [Fact]
    public async Task FailedFileDecryptionLeavesNoPartialPlaintext()
    {
        _keyring.CreateFirstKey();
        var encrypted = Path.Combine(_temp.Path, "db.bak.enc");
        var restored = Path.Combine(_temp.Path, "restored.bak");
        var ciphertext = await EncryptAsync(Pattern(3 * BackupCipher.MinChunkSize));
        ciphertext[^1] ^= 0x01;
        await File.WriteAllBytesAsync(encrypted, ciphertext, TestContext.Current.CancellationToken);

        var ex = await Assert.ThrowsAsync<BackupEncryptionException>(
            () => CreateEncryptor().DecryptAsync(encrypted, restored, TestContext.Current.CancellationToken));

        Assert.Equal(BackupEncryptionErrors.Corrupted, ex.Code);
        Assert.False(File.Exists(restored));
    }

    [Fact]
    public async Task CancelledFileDecryptionLeavesNoPartialPlaintext()
    {
        _keyring.CreateFirstKey();
        var encrypted = Path.Combine(_temp.Path, "db.bak.enc");
        var restored = Path.Combine(_temp.Path, "restored.bak");
        await File.WriteAllBytesAsync(encrypted, await EncryptAsync(Pattern(1000)), TestContext.Current.CancellationToken);
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => CreateEncryptor().DecryptAsync(encrypted, restored, cts.Token));

        Assert.False(File.Exists(restored));
    }

    private async Task<byte[]> EncryptAsync(byte[] plaintext)
    {
        using var destination = new MemoryStream();
        await CreateEncryptor().EncryptAsync(new MemoryStream(plaintext), destination, TestContext.Current.CancellationToken);
        return destination.ToArray();
    }

    private async Task<byte[]> DecryptAsync(byte[] ciphertext)
    {
        using var destination = new MemoryStream();
        await CreateEncryptor().DecryptAsync(new MemoryStream(ciphertext), destination, TestContext.Current.CancellationToken);
        return destination.ToArray();
    }
}
