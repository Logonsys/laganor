using System.Buffers.Binary;
using System.Text;
using Laganor.Shares.Smb.Authentication;
using Laganor.Shares.Smb.Crypto;
using Xunit;

namespace Laganor.Shares.Smb.Tests;

public sealed class NtlmTests
{
    private static readonly byte[] _serverChallenge = Convert.FromHexString("0123456789abcdef");
    private static readonly byte[] _clientChallenge = Convert.FromHexString("aaaaaaaaaaaaaaaa");
    private static readonly byte[] _serverPairs = Convert.FromHexString("02000c0044006f006d00610069006e0001000c0053006500720076006500720000000000");

    [Fact]
    public void TheResponsesMatchTheNtlmV2ReferenceVectors()
    {
        var key = NtlmClient.NtOwfV2("Password", "User", "Domain");
        Assert.Equal("a4f49c406510bdcab6824ee7c30fd852", Convert.ToHexStringLower(Md4.Hash(Encoding.Unicode.GetBytes("Password"))));
        Assert.Equal("0c868a403bfd7a93a3001ef22ef02e3f", Convert.ToHexStringLower(key));
        Assert.Equal("86c35097ac9cec102554764a57cccc19aaaaaaaaaaaaaaaa", Convert.ToHexStringLower(NtlmClient.LmV2Response(key, _serverChallenge, _clientChallenge)));

        var blob = NtlmClient.ClientBlob(0, _clientChallenge, _serverPairs);
        var proof = NtlmClient.NtProof(key, _serverChallenge, blob);
        Assert.Equal("68cd0ab851e51c96aabc927bebef6a1c", Convert.ToHexStringLower(proof));

        var sessionBaseKey = NtlmClient.SessionBaseKey(key, proof);
        Assert.Equal("8de40ccadbc14a82f15cb0ad0de95ca3", Convert.ToHexStringLower(sessionBaseKey));
        Assert.Equal("c5dad2544fc9799094ce1ce90bc9d03e", Convert.ToHexStringLower(Rc4.Transform(sessionBaseKey, Convert.FromHexString("55555555555555555555555555555555"))));
    }

    [Fact]
    public void TheAuthenticateMessageCarriesTheKeyAndAMessageIntegrityCodeWhenTheServerSendsATime()
    {
        var client = new NtlmClient("Domain", "User", "Password", "cifs/server");
        client.Negotiate();
        var message = client.Authenticate(Challenge(withTime: true), _clientChallenge, Convert.FromHexString("55555555555555555555555555555555"), null);

        Assert.True(client.UsedMessageIntegrity);
        Assert.Equal("Server", client.ServerComputerName);
        Assert.Equal("55555555555555555555555555555555", Convert.ToHexStringLower(client.SessionKey));
        Assert.Equal(new byte[24], Field(message, 12));
        Assert.Equal("User", Encoding.Unicode.GetString(Field(message, 36)));
        Assert.Equal("Domain", Encoding.Unicode.GetString(Field(message, 28)));
        Assert.Equal(16, Field(message, 52).Length);
        Assert.NotEqual(new byte[16], message.AsSpan(72, 16).ToArray());
        var ntResponse = Encoding.Unicode.GetString(Field(message, 20));
        Assert.Contains("cifs/server", ntResponse, StringComparison.Ordinal);
    }

    [Fact]
    public void WithoutAServerTimeTheLmResponseIsSentAndNoIntegrityCode()
    {
        var client = new NtlmClient("Domain", "User", "Password", "cifs/server");
        client.Negotiate();
        var message = client.Authenticate(Challenge(withTime: false), _clientChallenge, new byte[16], 0);

        Assert.False(client.UsedMessageIntegrity);
        Assert.Equal(24, Field(message, 12).Length);
        Assert.NotEqual(new byte[24], Field(message, 12));
        Assert.Equal(new byte[16], message.AsSpan(72, 16).ToArray());
    }

    [Fact]
    public void TheSpnegoTokensWrapAndUnwrapTheNtlmMessages()
    {
        var negotiate = new NtlmClient("d", "u", "p", "cifs/x").Negotiate();
        var initial = Spnego.InitialToken(negotiate);
        Assert.Equal(0x60, initial[0]);
        Assert.Equal(negotiate, Spnego.InnerToken(initial));

        var challenge = Challenge(withTime: true);
        var response = Spnego.ResponseToken(challenge, [1, 2, 3]);
        Assert.Equal(challenge, Spnego.InnerToken(response));
        Assert.Equal(challenge, Spnego.InnerToken(challenge));
        Assert.False(Spnego.Rejected(response));
        Assert.True(Spnego.Rejected([0xa1, 0x07, 0x30, 0x05, 0xa0, 0x03, 0x0a, 0x01, 0x02]));
    }

    private static byte[] Challenge(bool withTime)
    {
        var pairs = new List<byte>(_serverPairs[..^4]);
        if (withTime)
        {
            pairs.AddRange(new byte[] { 7, 0, 8, 0 });
            pairs.AddRange(BitConverter.GetBytes(133000000000000000L));
        }

        pairs.AddRange(new byte[4]);
        var message = new byte[56 + pairs.Count];
        "NTLMSSP\0"u8.CopyTo(message);
        BinaryPrimitives.WriteUInt32LittleEndian(message.AsSpan(8), 2);
        BinaryPrimitives.WriteUInt32LittleEndian(message.AsSpan(20), 0xe2898215);
        _serverChallenge.CopyTo(message, 24);
        BinaryPrimitives.WriteUInt16LittleEndian(message.AsSpan(40), (ushort)pairs.Count);
        BinaryPrimitives.WriteUInt16LittleEndian(message.AsSpan(42), (ushort)pairs.Count);
        BinaryPrimitives.WriteInt32LittleEndian(message.AsSpan(44), 56);
        pairs.CopyTo(message, 56);
        return message;
    }

    private static byte[] Field(byte[] message, int at)
    {
        var length = BinaryPrimitives.ReadUInt16LittleEndian(message.AsSpan(at));
        var offset = BinaryPrimitives.ReadInt32LittleEndian(message.AsSpan(at + 4));
        return message.AsSpan(offset, length).ToArray();
    }
}
