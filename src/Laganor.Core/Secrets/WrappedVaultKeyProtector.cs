using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using Laganor.Core.Platform;

namespace Laganor.Core.Secrets;

public abstract class WrappedVaultKeyProtector : IVaultKeyProtector, IDisposable
{
    public const byte FormatVersion = 1;
    public const int MaxKeyReferenceLength = 2048;

    private const int MaxFileSize = 64 * 1024;
    private const int VersionOffset = 4;
    private const int IdLengthOffset = 5;
    private const int IdOffset = 6;

    private readonly IDataDirectoryHardening _hardening;
    private readonly TimeProvider _time;
    private readonly TimeSpan _cacheDuration;
    private readonly Lock _cacheGate = new();
    private CachedKey? _cached;
    private bool _disposed;

    protected WrappedVaultKeyProtector(AppPaths paths, IDataDirectoryHardening hardening, TimeProvider time, TimeSpan cacheDuration)
    {
        ArgumentNullException.ThrowIfNull(paths);
        ArgumentNullException.ThrowIfNull(hardening);
        ArgumentNullException.ThrowIfNull(time);
        ArgumentOutOfRangeException.ThrowIfLessThan(cacheDuration, TimeSpan.Zero);

        VaultPath = Path.GetFullPath(paths.VaultPath);
        _hardening = hardening;
        _time = time;
        _cacheDuration = cacheDuration;
    }

    public abstract string Id { get; }

    public bool StoresKey => true;

    public abstract bool IsAvailable { get; }

    public abstract string KeyReference { get; }

    public string VaultPath { get; }

    public string BlobPath => VaultPath + "." + Id;

    public string PendingBlobPath => BlobPath + KeyMaterialFiles.PendingSuffix;

    internal static ReadOnlySpan<byte> Magic => "LGVW"u8;

    public bool HasKey(VaultKeySlot slot) => File.Exists(PathFor(slot));

    public string? RecordedKeyReference(VaultKeySlot slot)
    {
        var path = PathFor(slot);
        if (!File.Exists(path))
        {
            return null;
        }

        return Parse(path, KeyMaterialFiles.Read(path, MaxFileSize)).KeyReference;
    }

    public VaultKey LoadKey(VaultKeySlot slot)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        RequireConfigured();
        var path = PathFor(slot);
        var content = KeyMaterialFiles.Read(path, MaxFileSize);
        var fingerprint = SHA256.HashData(content);
        var now = _time.GetUtcNow();
        lock (_cacheGate)
        {
            if (_cached is { } cached && cached.Fingerprint.AsSpan().SequenceEqual(fingerprint) && now < cached.Expires)
            {
                return cached.Copy();
            }
        }

        var parsed = Parse(path, content);
        byte[] plain;
        try
        {
            plain = Unwrap(parsed.Blob, parsed.KeyReference);
        }
        catch (SecretVaultException)
        {
            throw;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            throw new SecretVaultException(
                SecretVaultErrors.KeyUnavailable,
                $"The key management service of the '{Id}' protector could not unwrap the vault key ({ex.GetType().Name}).",
                ex);
        }

        try
        {
            if (plain.Length != VaultKey.Size)
            {
                throw Malformed(path);
            }

            var key = VaultKey.FromBytes(plain);
            if (_cacheDuration > TimeSpan.Zero)
            {
                lock (_cacheGate)
                {
                    _cached?.Dispose();
                    _cached = new CachedKey(fingerprint, VaultKey.FromBytes(plain), now + _cacheDuration);
                }
            }

            return key;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plain);
        }
    }

    public void SavePendingKey(VaultKey key)
    {
        ArgumentNullException.ThrowIfNull(key);
        ObjectDisposedException.ThrowIf(_disposed, this);
        RequireConfigured();

        var reference = KeyReference;
        var raw = GC.AllocateUninitializedArray<byte>(VaultKey.Size, pinned: true);
        byte[] blob;
        try
        {
            key.CopyTo(raw);
            blob = Wrap(raw);
        }
        catch (SecretVaultException)
        {
            throw;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            throw new SecretVaultException(
                SecretVaultErrors.KeyUnavailable,
                $"The key management service of the '{Id}' protector could not wrap the vault key ({ex.GetType().Name}).",
                ex);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(raw);
        }

        KeyMaterialFiles.WriteAtomically(_hardening, PendingBlobPath, Serialize(Id, reference, blob));
    }

    public void PromotePendingKey()
    {
        KeyMaterialFiles.Promote(PendingBlobPath, BlobPath);
        ClearCache();
    }

    public void DeletePendingKey() => KeyMaterialFiles.TryDelete(PendingBlobPath);

    public void ClearCache()
    {
        lock (_cacheGate)
        {
            _cached?.Dispose();
            _cached = null;
        }
    }

    public void Dispose()
    {
        Dispose(true);
        GC.SuppressFinalize(this);
    }

    protected virtual void Dispose(bool disposing)
    {
        if (_disposed)
        {
            return;
        }

        if (disposing)
        {
            ClearCache();
        }

        _disposed = true;
    }

    protected abstract byte[] Wrap(ReadOnlySpan<byte> key);

    protected abstract byte[] Unwrap(byte[] blob, string keyReference);

    internal static byte[] Serialize(string id, string keyReference, ReadOnlySpan<byte> blob)
    {
        var idBytes = Encoding.ASCII.GetBytes(id);
        var referenceBytes = Encoding.UTF8.GetBytes(keyReference);
        if (referenceBytes.Length is 0 or > MaxKeyReferenceLength)
        {
            throw new ArgumentException("The key reference is empty or too long.", nameof(keyReference));
        }

        var referenceOffset = IdOffset + idBytes.Length + sizeof(ushort);
        var blobLengthOffset = referenceOffset + referenceBytes.Length;
        var content = new byte[blobLengthOffset + sizeof(uint) + blob.Length];
        Magic.CopyTo(content);
        content[VersionOffset] = FormatVersion;
        content[IdLengthOffset] = (byte)idBytes.Length;
        idBytes.CopyTo(content.AsSpan(IdOffset));
        BinaryPrimitives.WriteUInt16BigEndian(content.AsSpan(IdOffset + idBytes.Length), (ushort)referenceBytes.Length);
        referenceBytes.CopyTo(content.AsSpan(referenceOffset));
        BinaryPrimitives.WriteUInt32BigEndian(content.AsSpan(blobLengthOffset), (uint)blob.Length);
        blob.CopyTo(content.AsSpan(blobLengthOffset + sizeof(uint)));
        return content;
    }

    internal static WrappedKeyFile ParseContent(string expectedId, ReadOnlySpan<byte> content)
    {
        if (content.Length < IdOffset || !content.StartsWith(Magic))
        {
            throw new FormatException("not a wrapped vault key");
        }

        if (content[VersionOffset] != FormatVersion)
        {
            throw new NotSupportedException($"format version {content[VersionOffset]}");
        }

        var idLength = content[IdLengthOffset];
        if (idLength is 0 or > VaultProtectorIds.MaxLength || content.Length < IdOffset + idLength + sizeof(ushort))
        {
            throw new FormatException("bad protector id");
        }

        var id = Encoding.ASCII.GetString(content.Slice(IdOffset, idLength));
        if (!string.Equals(id, expectedId, StringComparison.Ordinal))
        {
            throw new InvalidOperationException($"written by the '{id}' protector");
        }

        var referenceLengthOffset = IdOffset + idLength;
        var referenceLength = BinaryPrimitives.ReadUInt16BigEndian(content[referenceLengthOffset..]);
        var referenceOffset = referenceLengthOffset + sizeof(ushort);
        var blobLengthOffset = referenceOffset + referenceLength;
        if (referenceLength is 0 or > MaxKeyReferenceLength || content.Length < blobLengthOffset + sizeof(uint))
        {
            throw new FormatException("bad key reference");
        }

        var reference = Encoding.UTF8.GetString(content.Slice(referenceOffset, referenceLength));
        var blobLength = BinaryPrimitives.ReadUInt32BigEndian(content[blobLengthOffset..]);
        var blobOffset = blobLengthOffset + sizeof(uint);
        if (blobLength == 0 || blobLength != (uint)(content.Length - blobOffset))
        {
            throw new FormatException("bad blob length");
        }

        return new WrappedKeyFile(reference, content[blobOffset..].ToArray());
    }

    private WrappedKeyFile Parse(string path, byte[] content)
    {
        try
        {
            return ParseContent(Id, content);
        }
        catch (NotSupportedException ex)
        {
            throw new SecretVaultException(
                SecretVaultErrors.KeyMalformed,
                $"The wrapped vault key {path} uses an unsupported {ex.Message}.");
        }
        catch (InvalidOperationException ex)
        {
            throw new SecretVaultException(
                SecretVaultErrors.KeyMalformed,
                $"The wrapped vault key {path} was {ex.Message}, not by '{Id}'.");
        }
        catch (FormatException)
        {
            throw Malformed(path);
        }
    }

    private void RequireConfigured()
    {
        if (!IsAvailable)
        {
            throw new SecretVaultException(
                SecretVaultErrors.KeyUnavailable,
                $"The '{Id}' vault key protector is not configured; set its key in the Secrets section.");
        }
    }

    private string PathFor(VaultKeySlot slot) => slot == VaultKeySlot.Current ? BlobPath : PendingBlobPath;

    private static SecretVaultException Malformed(string path)
        => new(SecretVaultErrors.KeyMalformed, $"The wrapped vault key {path} is malformed.");

    internal sealed record WrappedKeyFile(string KeyReference, byte[] Blob);

    private sealed class CachedKey(byte[] fingerprint, VaultKey key, DateTimeOffset expires) : IDisposable
    {
        public byte[] Fingerprint { get; } = fingerprint;

        public DateTimeOffset Expires { get; } = expires;

        public VaultKey Copy()
        {
            Span<byte> raw = stackalloc byte[VaultKey.Size];
            try
            {
                key.CopyTo(raw);
                return VaultKey.FromBytes(raw);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(raw);
            }
        }

        public void Dispose() => key.Dispose();
    }
}
