using System.Security.Cryptography;

namespace Laganor.Shares.Smb.Crypto;

internal sealed class AesCmac : IDisposable
{
    private const int BlockSize = 16;
    private readonly Aes _aes;
    private readonly byte[] _k1;
    private readonly byte[] _k2;
    private static readonly byte[] _zeroIv = new byte[BlockSize];

    public AesCmac(ReadOnlySpan<byte> key)
    {
        _aes = Aes.Create();
        _aes.Key = key.ToArray();
        var l = _aes.EncryptEcb(new byte[BlockSize], PaddingMode.None);
        _k1 = Shift(l);
        _k2 = Shift(_k1);
    }

    public byte[] Compute(ReadOnlySpan<byte> message)
    {
        var blocks = Math.Max(1, (message.Length + BlockSize - 1) / BlockSize);
        var complete = message.Length > 0 && message.Length % BlockSize == 0;
        var prefixLength = (blocks - 1) * BlockSize;
        Span<byte> chain = stackalloc byte[BlockSize];
        if (prefixLength > 0)
        {
            var encrypted = _aes.EncryptCbc(message[..prefixLength], _zeroIv, PaddingMode.None);
            encrypted.AsSpan(prefixLength - BlockSize).CopyTo(chain);
        }

        Span<byte> last = stackalloc byte[BlockSize];
        var tail = message[prefixLength..];
        tail.CopyTo(last);
        if (!complete)
        {
            last[tail.Length] = 0x80;
        }

        var subkey = complete ? _k1 : _k2;
        for (var i = 0; i < BlockSize; i++)
        {
            last[i] ^= (byte)(subkey[i] ^ chain[i]);
        }

        return _aes.EncryptEcb(last.ToArray(), PaddingMode.None);
    }

    public static byte[] Compute(ReadOnlySpan<byte> key, ReadOnlySpan<byte> message)
    {
        using var cmac = new AesCmac(key);
        return cmac.Compute(message);
    }

    public void Dispose() => _aes.Dispose();

    private static byte[] Shift(byte[] input)
    {
        var output = new byte[BlockSize];
        for (var i = 0; i < BlockSize; i++)
        {
            var next = i + 1 < BlockSize ? input[i + 1] >> 7 : 0;
            output[i] = (byte)((input[i] << 1) | next);
        }

        if ((input[0] & 0x80) != 0)
        {
            output[BlockSize - 1] ^= 0x87;
        }

        return output;
    }
}
