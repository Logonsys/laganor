namespace Laganor.Core.Crypto;

public interface IBackupEncryptor
{
    KeyId? ActiveKeyId { get; }

    int ChunkSize { get; }

    Task EncryptAsync(Stream source, Stream destination, CancellationToken cancellationToken = default);

    Task DecryptAsync(Stream source, Stream destination, CancellationToken cancellationToken = default);

    Task EncryptAsync(string sourcePath, string destinationPath, CancellationToken cancellationToken = default);

    Task DecryptAsync(string sourcePath, string destinationPath, CancellationToken cancellationToken = default);

    Stream OpenEncryptingStream(Stream plaintext, KeyId keyId, int chunkSize, bool leaveOpen = false);

    Task<byte[]> EncryptBytesAsync(ReadOnlyMemory<byte> plaintext, KeyId keyId, int chunkSize, CancellationToken cancellationToken = default);

    Task<byte[]> DecryptBytesAsync(ReadOnlyMemory<byte> ciphertext, CancellationToken cancellationToken = default);
}
