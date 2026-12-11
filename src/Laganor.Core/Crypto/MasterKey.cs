using System.Security.Cryptography;

namespace Laganor.Core.Crypto;

public sealed class MasterKey : IDisposable
{
    public const int Size = 32;

    private readonly byte[] _bytes;
    private bool _disposed;

    private MasterKey(byte[] pinnedBytes)
    {
        _bytes = pinnedBytes;
        Id = KeyId.Derive(_bytes);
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

    public static MasterKey Generate()
    {
        var bytes = GC.AllocateUninitializedArray<byte>(Size, pinned: true);
        RandomNumberGenerator.Fill(bytes);
        return new MasterKey(bytes);
    }

    public static MasterKey FromBytes(ReadOnlySpan<byte> key)
    {
        if (key.Length != Size)
        {
            throw new ArgumentException($"A master key is exactly {Size} bytes.", nameof(key));
        }

        var bytes = GC.AllocateUninitializedArray<byte>(Size, pinned: true);
        key.CopyTo(bytes);
        return new MasterKey(bytes);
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

    public override string ToString() => $"MasterKey {Id}";

    internal MasterKey Clone() => FromBytes(Bytes);
}
