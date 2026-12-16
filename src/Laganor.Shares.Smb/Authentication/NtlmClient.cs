using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;
using System.Text;
using Laganor.Shares.Smb.Crypto;

namespace Laganor.Shares.Smb.Authentication;

[SuppressMessage("Security", "CA5351:Do Not Use Broken Cryptographic Algorithms", Justification = "NTLMv2 (MS-NLMP) is defined on MD4, MD5 and HMAC-MD5; SMB servers accept no other construction for password sign-in.")]
internal sealed class NtlmClient
{
    private const uint NegotiateUnicode = 0x00000001;
    private const uint RequestTarget = 0x00000004;
    private const uint NegotiateSign = 0x00000010;
    private const uint NegotiateNtlm = 0x00000200;
    private const uint NegotiateAlwaysSign = 0x00008000;
    private const uint NegotiateExtendedSessionSecurity = 0x00080000;
    private const uint NegotiateTargetInfo = 0x00800000;
    private const uint NegotiateVersion = 0x02000000;
    private const uint Negotiate128 = 0x20000000;
    private const uint NegotiateKeyExchange = 0x40000000;
    private const uint Negotiate56 = 0x80000000;

    private const ushort AvEndOfList = 0;
    private const ushort AvNbComputerName = 1;
    private const ushort AvFlags = 6;
    private const ushort AvTimestamp = 7;
    private const ushort AvTargetName = 9;
    private const ushort AvChannelBindings = 10;

    private const uint RequestedFlags = NegotiateUnicode | RequestTarget | NegotiateSign | NegotiateNtlm | NegotiateAlwaysSign
        | NegotiateExtendedSessionSecurity | NegotiateTargetInfo | NegotiateVersion | Negotiate128 | NegotiateKeyExchange | Negotiate56;

    private static readonly byte[] _signature = "NTLMSSP\0"u8.ToArray();
    private static readonly byte[] _version = [10, 0, 0x61, 0x4a, 0, 0, 0, 15];

    private readonly string _domain;
    private readonly string _user;
    private readonly string _password;
    private readonly string _targetName;
    private byte[]? _negotiate;

    public NtlmClient(string domain, string user, string password, string targetName)
    {
        _domain = domain;
        _user = user;
        _password = password;
        _targetName = targetName;
    }

    public byte[] SessionKey { get; private set; } = [];

    public bool UsedMessageIntegrity { get; private set; }

    public string ServerComputerName { get; private set; } = "";

    public byte[] Negotiate()
    {
        var message = new byte[40];
        _signature.CopyTo(message, 0);
        BinaryPrimitives.WriteUInt32LittleEndian(message.AsSpan(8), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(message.AsSpan(12), RequestedFlags);
        _version.CopyTo(message, 32);
        _negotiate = message;
        return message;
    }

    public byte[] Authenticate(byte[] challenge, DateTimeOffset now)
        => Authenticate(challenge, RandomNumberGenerator.GetBytes(8), RandomNumberGenerator.GetBytes(16), now.UtcDateTime.ToFileTimeUtc());

    internal byte[] Authenticate(byte[] challenge, byte[] clientChallenge, byte[] randomSessionKey, long? fileTime)
    {
        if (_negotiate is null)
        {
            throw new InvalidOperationException("Negotiate must be called first.");
        }

        if (challenge.Length < 48 || !challenge.AsSpan(0, 8).SequenceEqual(_signature) || BinaryPrimitives.ReadUInt32LittleEndian(challenge.AsSpan(8)) != 2)
        {
            throw new SmbProtocolException("The server sent an invalid NTLM challenge.");
        }

        var flags = BinaryPrimitives.ReadUInt32LittleEndian(challenge.AsSpan(20)) & RequestedFlags;
        var serverChallenge = challenge.AsSpan(24, 8).ToArray();
        var targetInfo = Field(challenge, 40);
        var pairs = ReadPairs(targetInfo);
        ServerComputerName = pairs.TryGetValue(AvNbComputerName, out var computer) ? Encoding.Unicode.GetString(computer) : "";
        var serverTime = pairs.TryGetValue(AvTimestamp, out var stamp) && stamp.Length == 8 ? BinaryPrimitives.ReadInt64LittleEndian(stamp) : (long?)null;
        UsedMessageIntegrity = serverTime is not null;
        var time = serverTime ?? fileTime ?? 0;

        var responseKey = NtOwfV2(_password, _user, _domain);
        var temp = ClientBlob(time, clientChallenge, ExtendPairs(targetInfo, UsedMessageIntegrity));
        var proof = NtProof(responseKey, serverChallenge, temp);
        var ntResponse = Concat(proof, temp);
        var lmResponse = UsedMessageIntegrity ? new byte[24] : LmV2Response(responseKey, serverChallenge, clientChallenge);
        var sessionBaseKey = SessionBaseKey(responseKey, proof);
        byte[] encryptedKey;
        if ((flags & NegotiateKeyExchange) != 0)
        {
            SessionKey = randomSessionKey;
            encryptedKey = Rc4.Transform(sessionBaseKey, randomSessionKey);
        }
        else
        {
            SessionKey = sessionBaseKey;
            encryptedKey = [];
        }

        var domain = Encoding.Unicode.GetBytes(_domain);
        var user = Encoding.Unicode.GetBytes(_user);
        var workstation = Encoding.Unicode.GetBytes(Workstation());
        var payload = new[] { lmResponse, ntResponse, domain, user, workstation, encryptedKey };
        var message = new byte[88 + payload.Sum(p => p.Length)];
        _signature.CopyTo(message, 0);
        BinaryPrimitives.WriteUInt32LittleEndian(message.AsSpan(8), 3);
        var offset = 88;
        for (var i = 0; i < payload.Length; i++)
        {
            WriteField(message, 12 + i * 8, payload[i].Length, offset);
            payload[i].CopyTo(message, offset);
            offset += payload[i].Length;
        }

        BinaryPrimitives.WriteUInt32LittleEndian(message.AsSpan(60), flags);
        _version.CopyTo(message, 64);
        if (UsedMessageIntegrity)
        {
            var mic = HMACMD5.HashData(SessionKey, Concat(_negotiate, challenge, message));
            mic.CopyTo(message, 72);
        }

        return message;
    }

    public byte[] MechListMic(ReadOnlySpan<byte> mechTypes)
    {
        var signKey = MD5.HashData(Concat(SessionKey, "session key to client-to-server signing key magic constant\0"u8.ToArray()));
        var sealKey = MD5.HashData(Concat(SessionKey, "session key to client-to-server sealing key magic constant\0"u8.ToArray()));
        var checksum = HMACMD5.HashData(signKey, Concat(new byte[4], mechTypes.ToArray()))[..8];
        var sealedChecksum = Rc4.Transform(sealKey, checksum);
        var mic = new byte[16];
        BinaryPrimitives.WriteUInt32LittleEndian(mic, 1);
        sealedChecksum.CopyTo(mic, 4);
        return mic;
    }

    internal static byte[] NtOwfV2(string password, string user, string domain)
        => HMACMD5.HashData(Md4.Hash(Encoding.Unicode.GetBytes(password)), Encoding.Unicode.GetBytes(user.ToUpperInvariant() + domain));

    internal static byte[] ClientBlob(long fileTime, byte[] clientChallenge, byte[] pairs)
    {
        var blob = new byte[28 + pairs.Length + 4];
        blob[0] = 1;
        blob[1] = 1;
        BinaryPrimitives.WriteInt64LittleEndian(blob.AsSpan(8), fileTime);
        clientChallenge.CopyTo(blob, 16);
        pairs.CopyTo(blob, 28);
        return blob;
    }

    internal static byte[] NtProof(byte[] responseKey, byte[] serverChallenge, byte[] blob)
        => HMACMD5.HashData(responseKey, Concat(serverChallenge, blob));

    internal static byte[] SessionBaseKey(byte[] responseKey, byte[] proof) => HMACMD5.HashData(responseKey, proof);

    internal static byte[] LmV2Response(byte[] responseKey, byte[] serverChallenge, byte[] clientChallenge)
        => Concat(HMACMD5.HashData(responseKey, Concat(serverChallenge, clientChallenge)), clientChallenge);

    private byte[] ExtendPairs(byte[] targetInfo, bool withIntegrity)
    {
        var output = new List<byte>();
        foreach (var (id, value) in ReadPairList(targetInfo))
        {
            if (id is AvEndOfList or AvFlags or AvTargetName or AvChannelBindings)
            {
                continue;
            }

            AddPair(output, id, value);
        }

        if (withIntegrity)
        {
            var flags = new byte[4];
            BinaryPrimitives.WriteUInt32LittleEndian(flags, 2);
            AddPair(output, AvFlags, flags);
        }

        AddPair(output, AvChannelBindings, new byte[16]);
        AddPair(output, AvTargetName, Encoding.Unicode.GetBytes(_targetName));
        AddPair(output, AvEndOfList, []);
        return [.. output];
    }

    private static void AddPair(List<byte> output, ushort id, byte[] value)
    {
        Span<byte> head = stackalloc byte[4];
        BinaryPrimitives.WriteUInt16LittleEndian(head, id);
        BinaryPrimitives.WriteUInt16LittleEndian(head[2..], (ushort)value.Length);
        output.AddRange(head.ToArray());
        output.AddRange(value);
    }

    private static Dictionary<ushort, byte[]> ReadPairs(byte[] targetInfo)
    {
        var pairs = new Dictionary<ushort, byte[]>();
        foreach (var (id, value) in ReadPairList(targetInfo))
        {
            pairs.TryAdd(id, value);
        }

        return pairs;
    }

    private static List<(ushort Id, byte[] Value)> ReadPairList(byte[] targetInfo)
    {
        var pairs = new List<(ushort, byte[])>();
        var offset = 0;
        while (offset + 4 <= targetInfo.Length)
        {
            var id = BinaryPrimitives.ReadUInt16LittleEndian(targetInfo.AsSpan(offset));
            var length = BinaryPrimitives.ReadUInt16LittleEndian(targetInfo.AsSpan(offset + 2));
            if (id == AvEndOfList || offset + 4 + length > targetInfo.Length)
            {
                break;
            }

            pairs.Add((id, targetInfo.AsSpan(offset + 4, length).ToArray()));
            offset += 4 + length;
        }

        return pairs;
    }

    private static byte[] Field(byte[] message, int at)
    {
        var length = BinaryPrimitives.ReadUInt16LittleEndian(message.AsSpan(at));
        var offset = BinaryPrimitives.ReadInt32LittleEndian(message.AsSpan(at + 4));
        if (length == 0)
        {
            return [];
        }

        if (offset < 0 || offset + length > message.Length)
        {
            throw new SmbProtocolException("The server sent an invalid NTLM challenge.");
        }

        return message.AsSpan(offset, length).ToArray();
    }

    private static void WriteField(byte[] message, int at, int length, int offset)
    {
        BinaryPrimitives.WriteUInt16LittleEndian(message.AsSpan(at), (ushort)length);
        BinaryPrimitives.WriteUInt16LittleEndian(message.AsSpan(at + 2), (ushort)length);
        BinaryPrimitives.WriteInt32LittleEndian(message.AsSpan(at + 4), offset);
    }

    private static string Workstation()
    {
        var name = Environment.MachineName;
        return name.Length > 15 ? name[..15].ToUpperInvariant() : name.ToUpperInvariant();
    }

    private static byte[] Concat(params byte[][] parts)
    {
        var output = new byte[parts.Sum(p => p.Length)];
        var offset = 0;
        foreach (var part in parts)
        {
            part.CopyTo(output, offset);
            offset += part.Length;
        }

        return output;
    }
}
