using System.Buffers.Binary;
using System.Security.Cryptography;

namespace Laganor.Shares.Smb.Protocol;

internal sealed class SmbCipher : IDisposable
{
    public const ushort Aes128Ccm = 1;
    public const ushort Aes128Gcm = 2;
    public const ushort Aes256Ccm = 3;
    public const ushort Aes256Gcm = 4;
    public const int TransformSize = 52;

    private const int TagSize = 16;
    private readonly AesGcm? _gcm;
    private readonly AesCcm? _ccm;
    private readonly int _nonceSize;
    private readonly byte[] _noncePrefix;
    private ulong _counter;

    public SmbCipher(ushort cipher, byte[] key)
    {
        if (cipher is Aes128Gcm or Aes256Gcm)
        {
            _gcm = new AesGcm(key, TagSize);
            _nonceSize = 12;
        }
        else
        {
            _ccm = new AesCcm(key);
            _nonceSize = 11;
        }

        _noncePrefix = RandomNumberGenerator.GetBytes(_nonceSize - 8);
    }

    public static ushort[] Supported()
    {
        var ciphers = new List<ushort>();
        if (AesGcm.IsSupported)
        {
            ciphers.Add(Aes128Gcm);
            ciphers.Add(Aes256Gcm);
        }

        if (AesCcm.IsSupported)
        {
            ciphers.Add(Aes128Ccm);
            ciphers.Add(Aes256Ccm);
        }

        return [.. ciphers];
    }

    public static int KeyBits(ushort cipher) => cipher is Aes256Ccm or Aes256Gcm ? 256 : 128;

    public static string Name(ushort cipher) => cipher switch
    {
        Aes128Ccm => "AES-128-CCM",
        Aes128Gcm => "AES-128-GCM",
        Aes256Ccm => "AES-256-CCM",
        Aes256Gcm => "AES-256-GCM",
        _ => "none",
    };

    public byte[] Encrypt(byte[] message, ulong sessionId)
    {
        var frame = new byte[TransformSize + message.Length];
        frame[0] = 0xFD;
        frame[1] = (byte)'S';
        frame[2] = (byte)'M';
        frame[3] = (byte)'B';
        var nonce = frame.AsSpan(20, _nonceSize);
        _noncePrefix.CopyTo(nonce);
        BinaryPrimitives.WriteUInt64LittleEndian(nonce[_noncePrefix.Length..], ++_counter);
        BinaryPrimitives.WriteInt32LittleEndian(frame.AsSpan(36), message.Length);
        BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan(42), 1);
        BinaryPrimitives.WriteUInt64LittleEndian(frame.AsSpan(44), sessionId);
        var aad = frame.AsSpan(20, 32);
        var tag = frame.AsSpan(4, TagSize);
        var output = frame.AsSpan(TransformSize);
        if (_gcm is not null)
        {
            _gcm.Encrypt(nonce, message, output, tag, aad);
        }
        else
        {
            _ccm!.Encrypt(nonce, message, output, tag, aad);
        }

        return frame;
    }

    public byte[] Decrypt(byte[] frame, ulong sessionId)
    {
        if (frame.Length < TransformSize || BinaryPrimitives.ReadUInt64LittleEndian(frame.AsSpan(44)) != sessionId)
        {
            throw new SmbProtocolException("The server sent an encrypted message for another session.");
        }

        var size = BinaryPrimitives.ReadInt32LittleEndian(frame.AsSpan(36));
        if (size != frame.Length - TransformSize)
        {
            throw new SmbProtocolException("The server sent an encrypted message with a wrong length.");
        }

        var message = new byte[size];
        var nonce = frame.AsSpan(20, _nonceSize);
        var aad = frame.AsSpan(20, 32);
        var tag = frame.AsSpan(4, TagSize);
        try
        {
            if (_gcm is not null)
            {
                _gcm.Decrypt(nonce, frame.AsSpan(TransformSize), tag, message, aad);
            }
            else
            {
                _ccm!.Decrypt(nonce, frame.AsSpan(TransformSize), tag, message, aad);
            }
        }
        catch (AuthenticationTagMismatchException exception)
        {
            throw new SmbProtocolException("An encrypted message from the server failed its integrity check.", exception);
        }

        return message;
    }

    public void Dispose()
    {
        _gcm?.Dispose();
        _ccm?.Dispose();
    }
}
