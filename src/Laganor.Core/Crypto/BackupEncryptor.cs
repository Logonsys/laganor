using Laganor.Core.Configuration;
using Laganor.Core.Internal;
using Microsoft.Extensions.Options;

namespace Laganor.Core.Crypto;

internal sealed class BackupEncryptor : IBackupEncryptor
{
    private readonly IMasterKeySource _keys;
    private readonly IOptionsMonitor<LaganorOptions> _options;

    public BackupEncryptor(IMasterKeySource keys, IOptionsMonitor<LaganorOptions> options)
    {
        _keys = keys;
        _options = options;
    }

    public async Task EncryptAsync(Stream source, Stream destination, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(destination);

        var chunkSize = _options.CurrentValue.Encryption.ChunkSize;
        using var key = _keys.FindActiveKey()
            ?? throw new BackupEncryptionException(
                BackupEncryptionErrors.NoActiveKey,
                "The keyring has no active key to encrypt with.");
        await BackupCipher.EncryptAsync(source, destination, key, chunkSize, cancellationToken).ConfigureAwait(false);
    }

    public async Task DecryptAsync(Stream source, Stream destination, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(destination);

        var header = await BackupFileHeader.ReadAsync(source, cancellationToken).ConfigureAwait(false);
        using var key = _keys.FindKey(header.KeyId)
            ?? throw new BackupEncryptionException(
                BackupEncryptionErrors.UnknownKey,
                $"The encrypted backup needs key {header.KeyId}, which is not in the keyring.",
                header.KeyId);
        await BackupCipher.DecryptAsync(header, source, destination, key, cancellationToken).ConfigureAwait(false);
    }

    public KeyId? ActiveKeyId
    {
        get
        {
            using var key = _keys.FindActiveKey();
            return key?.Id;
        }
    }

    public int ChunkSize => _options.CurrentValue.Encryption.ChunkSize;

    public Stream OpenEncryptingStream(Stream plaintext, KeyId keyId, int chunkSize, bool leaveOpen = false)
    {
        ArgumentNullException.ThrowIfNull(plaintext);
        using var key = RequireKey(keyId);
        return new EncryptingStream(plaintext, key, chunkSize, leaveOpen);
    }

    public async Task<byte[]> EncryptBytesAsync(
        ReadOnlyMemory<byte> plaintext,
        KeyId keyId,
        int chunkSize,
        CancellationToken cancellationToken = default)
    {
        using var key = RequireKey(keyId);
        using var destination = new MemoryStream();
        var source = new MemoryStream(plaintext.ToArray(), writable: false);
        await using (source.ConfigureAwait(false))
        {
            await BackupCipher.EncryptAsync(source, destination, key, chunkSize, cancellationToken).ConfigureAwait(false);
        }

        return destination.ToArray();
    }

    public async Task<byte[]> DecryptBytesAsync(ReadOnlyMemory<byte> ciphertext, CancellationToken cancellationToken = default)
    {
        using var destination = new MemoryStream();
        var source = new MemoryStream(ciphertext.ToArray(), writable: false);
        await using (source.ConfigureAwait(false))
        {
            await DecryptAsync(source, destination, cancellationToken).ConfigureAwait(false);
        }

        return destination.ToArray();
    }

    public Task EncryptAsync(string sourcePath, string destinationPath, CancellationToken cancellationToken = default)
        => TransformFileAsync(sourcePath, destinationPath, EncryptAsync, cancellationToken);

    public Task DecryptAsync(string sourcePath, string destinationPath, CancellationToken cancellationToken = default)
        => TransformFileAsync(sourcePath, destinationPath, DecryptAsync, cancellationToken);

    private MasterKey RequireKey(KeyId keyId)
        => _keys.FindKey(keyId)
           ?? throw new BackupEncryptionException(
               BackupEncryptionErrors.UnknownKey,
               $"Key {keyId} is not in the keyring.",
               keyId);

    private static async Task TransformFileAsync(
        string sourcePath,
        string destinationPath,
        Func<Stream, Stream, CancellationToken, Task> transform,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourcePath);
        ArgumentException.ThrowIfNullOrWhiteSpace(destinationPath);

        var source = new FileStream(sourcePath, new FileStreamOptions
        {
            Mode = FileMode.Open,
            Access = FileAccess.Read,
            Share = FileShare.Read,
            Options = FileOptions.Asynchronous | FileOptions.SequentialScan,
            BufferSize = 0,
        });
        await using (source.ConfigureAwait(false))
        {
            var destination = new FileStream(destinationPath, new FileStreamOptions
            {
                Mode = FileMode.Create,
                Access = FileAccess.Write,
                Share = FileShare.None,
                Options = FileOptions.Asynchronous,
                BufferSize = 0,
            });
            try
            {
                await using (destination.ConfigureAwait(false))
                {
                    await transform(source, destination, cancellationToken).ConfigureAwait(false);
                }
            }
            catch
            {
                FileCleanup.TryDelete(destinationPath);
                throw;
            }
        }
    }
}
