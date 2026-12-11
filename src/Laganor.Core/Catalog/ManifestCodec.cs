using Laganor.Core.Crypto;
using Laganor.Core.Storage;

namespace Laganor.Core.Catalog;

internal static class ManifestCodec
{
    public const int MaxStoredBytes = BackupManifest.MaxDocumentBytes * 2;

    public static async Task<byte[]> EncodeAsync(
        BackupManifest manifest,
        IBackupEncryptor? encryptor,
        KeyId? keyId,
        int chunkSize,
        CancellationToken cancellationToken)
    {
        var plain = ManifestSerializer.Serialize(manifest);
        if (encryptor is null || keyId is not { } id)
        {
            return plain;
        }

        return await encryptor.EncryptBytesAsync(plain, id, chunkSize, cancellationToken).ConfigureAwait(false);
    }

    public static bool IsEncrypted(ReadOnlySpan<byte> stored) => stored.StartsWith(BackupFileHeader.Magic);

    public static async Task<BackupManifest> DecodeAsync(
        byte[] stored,
        IBackupEncryptor encryptor,
        bool allowUnencrypted,
        CancellationToken cancellationToken)
    {
        if (!IsEncrypted(stored))
        {
            if (!allowUnencrypted)
            {
                throw new ManifestException(
                    ManifestErrors.Unencrypted,
                    "The manifest is not encrypted, but backups are encrypted on this installation.");
            }

            return ManifestSerializer.Parse(stored);
        }

        var plain = await encryptor.DecryptBytesAsync(stored, cancellationToken).ConfigureAwait(false);
        return ManifestSerializer.Parse(plain);
    }

    public static async Task<byte[]> ReadAsync(IBackupStorage storage, string key, CancellationToken cancellationToken)
    {
        var stream = await storage.OpenReadAsync(key, 0, cancellationToken).ConfigureAwait(false);
        await using (stream.ConfigureAwait(false))
        {
            using var buffer = new MemoryStream();
            var chunk = new byte[81920];
            while (true)
            {
                var read = await stream.ReadAsync(chunk, cancellationToken).ConfigureAwait(false);
                if (read == 0)
                {
                    return buffer.ToArray();
                }

                if (buffer.Length + read > MaxStoredBytes)
                {
                    throw new ManifestException(ManifestErrors.TooLarge, $"The manifest at '{key}' is larger than the format allows.");
                }

                buffer.Write(chunk, 0, read);
            }
        }
    }
}
