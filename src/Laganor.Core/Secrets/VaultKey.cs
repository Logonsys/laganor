using System.Security.Cryptography;
using Laganor.Core.Crypto;

namespace Laganor.Core.Secrets;

public sealed class VaultKey : IDisposable
{
    public const int Size = 32;

    private readonly byte[] _bytes;
    private bool _disposed;

    private VaultKey(byte[] pinnedBytes)
    {
        _bytes = pinnedBytes;
        Span<byte> id = stackalloc byte[KeyId.Size];
        HKDF.DeriveKey(HashAlgorithmName.SHA256, _bytes, id, ReadOnlySpan<byte>.Empty, IdLabel);
        Id = KeyId.FromBytes(id);
    }

    public KeyId Id { get; }

    internal ReadOnlySpan<byte> Bytes
    {
        get
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return _bytes;
        }
    }

    private static ReadOnlySpan<byte> IdLabel => "Laganor vault key id v1"u8;

    public static VaultKey Generate()
    {
        var bytes = GC.AllocateUninitializedArray<byte>(Size, pinned: true);
        RandomNumberGenerator.Fill(bytes);
        return new VaultKey(bytes);
    }

    public static VaultKey FromBytes(ReadOnlySpan<byte> key)
    {
        if (key.Length != Size)
        {
            throw new ArgumentException($"A vault key is exactly {Size} bytes.", nameof(key));
        }

        var bytes = GC.AllocateUninitializedArray<byte>(Size, pinned: true);
        key.CopyTo(bytes);
        return new VaultKey(bytes);
    }

    public void CopyTo(Span<byte> destination)
    {
        if (destination.Length < Size)
        {
            throw new ArgumentException($"The destination must hold at least {Size} bytes.", nameof(destination));
        }

        Bytes.CopyTo(destination);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        CryptographicOperations.ZeroMemory(_bytes);
        _disposed = true;
    }

    public override string ToString() => $"VaultKey {Id}";
}
