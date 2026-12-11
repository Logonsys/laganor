using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using Laganor.Persistence.Storage;

namespace Laganor.Persistence.Audit;

internal static class AuditChain
{
    public const byte FormatVersion = 1;
    public const int HashSize = 32;
    public const int KeySize = 32;

    public static byte[] Genesis { get; } = new byte[HashSize];

    public static byte[] Compute(ReadOnlySpan<byte> key, AuditRecordEntity record)
    {
        using var buffer = new MemoryStream();
        buffer.WriteByte(FormatVersion);
        WriteInt64(buffer, record.Sequence);
        WriteInt64(buffer, UtcMillisecondsConverter.ToStored(record.OccurredUtc));
        WriteField(buffer, record.ActorId);
        WriteField(buffer, record.ActorName);
        WriteField(buffer, record.Action);
        WriteField(buffer, record.TargetType);
        WriteField(buffer, record.TargetId);
        WriteField(buffer, record.Outcome);
        WriteField(buffer, record.Detail);
        WriteField(buffer, record.SourceAddress);
        buffer.Write(record.PreviousHash);
        return HMACSHA256.HashData(key, buffer.ToArray());
    }

    private static void WriteInt64(MemoryStream buffer, long value)
    {
        Span<byte> bytes = stackalloc byte[sizeof(long)];
        BinaryPrimitives.WriteInt64BigEndian(bytes, value);
        buffer.Write(bytes);
    }

    private static void WriteField(MemoryStream buffer, string? value)
    {
        if (value is null)
        {
            buffer.WriteByte(0);
            return;
        }

        var bytes = Encoding.UTF8.GetBytes(value);
        Span<byte> length = stackalloc byte[sizeof(uint)];
        BinaryPrimitives.WriteUInt32BigEndian(length, (uint)bytes.Length);
        buffer.WriteByte(1);
        buffer.Write(length);
        buffer.Write(bytes);
    }
}
