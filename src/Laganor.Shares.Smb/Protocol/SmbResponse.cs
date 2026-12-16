using System.Buffers.Binary;

namespace Laganor.Shares.Smb.Protocol;

internal sealed class SmbResponse
{
    public const int HeaderSize = 64;

    public SmbResponse(byte[] message) => Message = message;

    public byte[] Message { get; }

    public uint Status => BinaryPrimitives.ReadUInt32LittleEndian(Message.AsSpan(8));

    public SmbCommand Command => (SmbCommand)BinaryPrimitives.ReadUInt16LittleEndian(Message.AsSpan(12));

    public ushort CreditResponse => BinaryPrimitives.ReadUInt16LittleEndian(Message.AsSpan(14));

    public uint Flags => BinaryPrimitives.ReadUInt32LittleEndian(Message.AsSpan(16));

    public ulong MessageId => BinaryPrimitives.ReadUInt64LittleEndian(Message.AsSpan(24));

    public uint TreeId => BinaryPrimitives.ReadUInt32LittleEndian(Message.AsSpan(36));

    public ulong SessionId => BinaryPrimitives.ReadUInt64LittleEndian(Message.AsSpan(40));

    public ReadOnlySpan<byte> Body => Message.AsSpan(HeaderSize);

    public ushort UInt16(int bodyOffset) => BinaryPrimitives.ReadUInt16LittleEndian(Body[bodyOffset..]);

    public uint UInt32(int bodyOffset) => BinaryPrimitives.ReadUInt32LittleEndian(Body[bodyOffset..]);

    public long Int64(int bodyOffset) => BinaryPrimitives.ReadInt64LittleEndian(Body[bodyOffset..]);

    public byte[] Slice(int offsetFromHeader, int length)
    {
        if (length == 0)
        {
            return [];
        }

        if (offsetFromHeader < HeaderSize || length < 0 || offsetFromHeader + length > Message.Length)
        {
            throw new SmbProtocolException("The server sent a response with a buffer outside the message.");
        }

        return Message.AsSpan(offsetFromHeader, length).ToArray();
    }
}
