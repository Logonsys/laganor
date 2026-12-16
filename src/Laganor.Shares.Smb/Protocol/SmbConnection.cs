using System.Buffers.Binary;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using Laganor.Shares.Smb.Authentication;
using Laganor.Shares.Smb.Crypto;

namespace Laganor.Shares.Smb.Protocol;

internal sealed class SmbConnection : IAsyncDisposable
{
    public const ushort Smb202 = 0x0202;
    public const ushort Smb210 = 0x0210;
    public const ushort Smb300 = 0x0300;
    public const ushort Smb302 = 0x0302;
    public const ushort Smb311 = 0x0311;

    private const int HeaderSize = SmbResponse.HeaderSize;
    private const int MaxFrame = 0x00FFFFFF;
    private const uint FlagResponse = 0x1;
    private const uint FlagAsync = 0x2;
    private const uint FlagSigned = 0x8;
    private const uint CapLargeMtu = 0x4;
    private const uint CapEncryption = 0x40;
    private const ushort SecuritySigningEnabled = 0x1;
    private const ushort SecuritySigningRequired = 0x2;
    private const ushort SessionGuest = 0x1;
    private const ushort SessionNull = 0x2;
    private const ushort SessionEncrypt = 0x4;
    private const uint ShareEncrypt = 0x8000;
    private const uint ShareDfs = 0x1 | 0x2;
    private const ulong UnsolicitedMessageId = ulong.MaxValue;
    private static readonly ushort[] _dialects = [Smb202, Smb210, Smb300, Smb302, Smb311];

    private readonly TcpClient _tcp;
    private readonly NetworkStream _stream;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly TimeSpan _timeout;
    private ulong _messageId;
    private int _credits = 1;
    private bool _largeMtu;
    private byte[] _preauth = new byte[64];
    private bool _hashPreauth;
    private byte[]? _signingKey;
    private SmbCipher? _encryptor;
    private SmbCipher? _decryptor;
    private ushort _cipher;
    private bool _encryptRequests;
    private ulong _sessionId;
    private bool _broken;

    private SmbConnection(TcpClient tcp, TimeSpan timeout)
    {
        _tcp = tcp;
        _stream = tcp.GetStream();
        _timeout = timeout;
    }

    public ushort Dialect { get; private set; }

    public uint MaxReadSize { get; private set; } = 65536;

    public uint MaxWriteSize { get; private set; } = 65536;

    public uint MaxTransactSize { get; private set; } = 65536;

    public bool Signed => _signingKey is not null && !_encryptRequests;

    public bool Encrypted => _encryptRequests;

    public string CipherName => _encryptRequests ? SmbCipher.Name(_cipher) : "none";

    public string ServerComputerName { get; private set; } = "";

    public static async Task<SmbConnection> OpenAsync(string host, int port, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var tcp = new TcpClient { NoDelay = true };
        try
        {
            using var connectTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            connectTimeout.CancelAfter(timeout);
            await tcp.ConnectAsync(host, port, connectTimeout.Token).ConfigureAwait(false);
        }
        catch
        {
            tcp.Dispose();
            throw;
        }

        var connection = new SmbConnection(tcp, timeout);
        try
        {
            await connection.NegotiateAsync(cancellationToken).ConfigureAwait(false);
            return connection;
        }
        catch
        {
            await connection.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    public int ChunkSize(uint maxSize)
    {
        var limit = (int)Math.Min(maxSize, 8u * 1024 * 1024);
        return _largeMtu ? Math.Min(limit, Math.Max(1, _credits) * 65536) : Math.Min(limit, 65536);
    }

    public async Task AuthenticateAsync(string host, string domain, string user, string password, bool encrypt, TimeProvider time, CancellationToken cancellationToken)
    {
        var ntlm = new NtlmClient(domain, user, password, "cifs/" + host);
        _hashPreauth = Dialect == Smb311;
        var first = await SessionSetupAsync(Spnego.InitialToken(ntlm.Negotiate()), cancellationToken).ConfigureAwait(false);
        if (first.Status != NtStatus.MoreProcessingRequired)
        {
            throw new SmbStatusException(first.Status, "Sign-in");
        }

        _sessionId = first.SessionId;
        Preauth(first.Message);
        var challenge = Spnego.InnerToken(SecurityBuffer(first));
        var authenticate = ntlm.Authenticate(challenge, time.GetUtcNow());
        ServerComputerName = ntlm.ServerComputerName;
        var mic = ntlm.UsedMessageIntegrity ? ntlm.MechListMic(Spnego.MechTypes) : null;
        var final = await SessionSetupAsync(Spnego.ResponseToken(authenticate, mic), cancellationToken).ConfigureAwait(false);
        _hashPreauth = false;
        if (final.Status != NtStatus.Success)
        {
            throw new SmbStatusException(final.Status, "Sign-in");
        }

        var token = SecurityBuffer(final);
        if (token.Length > 0 && Spnego.Rejected(token))
        {
            throw new SmbStatusException(NtStatus.LogonFailure, "Sign-in");
        }

        var sessionFlags = final.UInt16(2);
        if ((sessionFlags & (SessionGuest | SessionNull)) != 0)
        {
            throw new SmbStatusException(NtStatus.LogonFailure, "Sign-in");
        }

        DeriveKeys(ntlm.SessionKey);
        if ((final.Flags & FlagSigned) == 0 || !SignatureValid(final.Message))
        {
            throw new SmbProtocolException("The server's sign-in response failed its signature check.");
        }

        if ((sessionFlags & SessionEncrypt) != 0 || encrypt)
        {
            StartEncryption((sessionFlags & SessionEncrypt) != 0);
        }
    }

    public async Task<(uint TreeId, uint ShareFlags)> TreeConnectAsync(string host, string share, CancellationToken cancellationToken)
    {
        var path = Encoding.Unicode.GetBytes($"\\\\{host}\\{share}");
        var body = new byte[8 + path.Length];
        BinaryPrimitives.WriteUInt16LittleEndian(body, 9);
        BinaryPrimitives.WriteUInt16LittleEndian(body.AsSpan(4), HeaderSize + 8);
        BinaryPrimitives.WriteUInt16LittleEndian(body.AsSpan(6), (ushort)path.Length);
        path.CopyTo(body, 8);
        var response = await SendAsync(SmbCommand.TreeConnect, body, 0, 0, cancellationToken).ConfigureAwait(false);
        if (response.Status != NtStatus.Success)
        {
            throw new SmbStatusException(response.Status, "Connecting to the share");
        }

        var shareFlags = response.UInt32(4);
        if ((shareFlags & ShareDfs) != 0)
        {
            throw new SmbStatusException(NtStatus.NotSupported, "Connecting to a DFS share");
        }

        if ((shareFlags & ShareEncrypt) != 0)
        {
            StartEncryption(true);
        }

        return (response.TreeId, shareFlags);
    }

    public async Task<SmbResponse> SendAsync(SmbCommand command, byte[] body, uint treeId, int payload, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(_timeout);
            if (_broken)
            {
                throw new IOException("The SMB connection is closed.");
            }

            try
            {
                return await ExchangeAsync(command, body, treeId, payload, timeout.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                _broken = true;
                throw new TimeoutException("The SMB server did not answer in time.");
            }
            catch
            {
                _broken = true;
                throw;
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_sessionId != 0 && !_broken && _tcp.Connected)
        {
            try
            {
                using var logoff = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                await SendAsync(SmbCommand.Logoff, LogoffBody(), 0, 0, logoff.Token).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is IOException or SocketException or OperationCanceledException or TimeoutException or SmbProtocolException or ObjectDisposedException)
            {
            }
        }

        _encryptor?.Dispose();
        _decryptor?.Dispose();
        await _stream.DisposeAsync().ConfigureAwait(false);
        _tcp.Dispose();
        _gate.Dispose();
    }

    private static byte[] LogoffBody()
    {
        var body = new byte[4];
        BinaryPrimitives.WriteUInt16LittleEndian(body, 4);
        return body;
    }

    private async Task NegotiateAsync(CancellationToken cancellationToken)
    {
        var ciphers = SmbCipher.Supported();
        var dialectsEnd = 36 + _dialects.Length * 2;
        var contextsAt = Align8(HeaderSize + dialectsEnd) - HeaderSize;
        var preauth = Context(1, PreauthContext());
        var encryption = ciphers.Length > 0 ? Context(2, EncryptionContext(ciphers)) : [];
        var body = new byte[contextsAt + Align8(preauth.Length) + encryption.Length];
        BinaryPrimitives.WriteUInt16LittleEndian(body, 36);
        BinaryPrimitives.WriteUInt16LittleEndian(body.AsSpan(2), (ushort)_dialects.Length);
        BinaryPrimitives.WriteUInt16LittleEndian(body.AsSpan(4), SecuritySigningEnabled);
        BinaryPrimitives.WriteUInt32LittleEndian(body.AsSpan(8), CapLargeMtu | (ciphers.Length > 0 ? CapEncryption : 0));
        Guid.NewGuid().TryWriteBytes(body.AsSpan(12, 16));
        BinaryPrimitives.WriteUInt32LittleEndian(body.AsSpan(28), (uint)(HeaderSize + contextsAt));
        BinaryPrimitives.WriteUInt16LittleEndian(body.AsSpan(32), (ushort)(ciphers.Length > 0 ? 2 : 1));
        for (var i = 0; i < _dialects.Length; i++)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(body.AsSpan(36 + i * 2), _dialects[i]);
        }

        preauth.CopyTo(body, contextsAt);
        encryption.CopyTo(body, contextsAt + Align8(preauth.Length));

        _hashPreauth = true;
        var response = await SendAsync(SmbCommand.Negotiate, body, 0, 0, cancellationToken).ConfigureAwait(false);
        if (response.Status != NtStatus.Success)
        {
            throw new SmbStatusException(response.Status, "Negotiating the SMB dialect");
        }

        Dialect = response.UInt16(4);
        if (Array.IndexOf(_dialects, Dialect) < 0)
        {
            throw new SmbStatusException(NtStatus.NotSupported, "Negotiating the SMB dialect");
        }

        if (Dialect == Smb311)
        {
            Preauth(response.Message);
        }

        _hashPreauth = false;
        var capabilities = response.UInt32(24);
        MaxTransactSize = response.UInt32(28);
        MaxReadSize = response.UInt32(32);
        MaxWriteSize = response.UInt32(36);
        _largeMtu = Dialect >= Smb210 && (capabilities & CapLargeMtu) != 0;
        if (Dialect == Smb311)
        {
            _cipher = NegotiatedCipher(response);
        }
        else if (Dialect >= Smb300 && (capabilities & CapEncryption) != 0 && Array.IndexOf(ciphers, SmbCipher.Aes128Ccm) >= 0)
        {
            _cipher = SmbCipher.Aes128Ccm;
        }
    }

    private static byte[] PreauthContext()
    {
        var data = new byte[38];
        BinaryPrimitives.WriteUInt16LittleEndian(data, 1);
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(2), 32);
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(4), 1);
        RandomNumberGenerator.Fill(data.AsSpan(6));
        return data;
    }

    private static byte[] EncryptionContext(ushort[] ciphers)
    {
        var data = new byte[2 + ciphers.Length * 2];
        BinaryPrimitives.WriteUInt16LittleEndian(data, (ushort)ciphers.Length);
        for (var i = 0; i < ciphers.Length; i++)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(2 + i * 2), ciphers[i]);
        }

        return data;
    }

    private static byte[] Context(ushort type, byte[] data)
    {
        var context = new byte[8 + data.Length];
        BinaryPrimitives.WriteUInt16LittleEndian(context, type);
        BinaryPrimitives.WriteUInt16LittleEndian(context.AsSpan(2), (ushort)data.Length);
        data.CopyTo(context, 8);
        return context;
    }

    private static ushort NegotiatedCipher(SmbResponse response)
    {
        var count = response.UInt16(6);
        var offset = (int)response.UInt32(60);
        for (var i = 0; i < count && offset + 8 <= response.Message.Length; i++)
        {
            var type = BinaryPrimitives.ReadUInt16LittleEndian(response.Message.AsSpan(offset));
            var length = BinaryPrimitives.ReadUInt16LittleEndian(response.Message.AsSpan(offset + 2));
            var data = response.Slice(offset + 8, length);
            if (type == 2 && data.Length >= 4 && BinaryPrimitives.ReadUInt16LittleEndian(data) == 1)
            {
                return BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(2));
            }

            offset = Align8(offset + 8 + length);
        }

        return 0;
    }

    private async Task<SmbResponse> SessionSetupAsync(byte[] token, CancellationToken cancellationToken)
    {
        var body = new byte[24 + token.Length];
        BinaryPrimitives.WriteUInt16LittleEndian(body, 25);
        body[3] = (byte)(SecuritySigningEnabled | SecuritySigningRequired);
        BinaryPrimitives.WriteUInt16LittleEndian(body.AsSpan(12), HeaderSize + 24);
        BinaryPrimitives.WriteUInt16LittleEndian(body.AsSpan(14), (ushort)token.Length);
        token.CopyTo(body, 24);
        return await SendAsync(SmbCommand.SessionSetup, body, 0, 0, cancellationToken).ConfigureAwait(false);
    }

    private static byte[] SecurityBuffer(SmbResponse response) => response.Slice(response.UInt16(4), response.UInt16(6));

    private void DeriveKeys(byte[] sessionKey)
    {
        if (Dialect < Smb300)
        {
            _signingKey = sessionKey;
            return;
        }

        if (Dialect == Smb311)
        {
            _signingKey = Kdf(sessionKey, "SMBSigningKey", _preauth, 128);
            if (_cipher != 0)
            {
                var bits = SmbCipher.KeyBits(_cipher);
                _encryptor = new SmbCipher(_cipher, Kdf(sessionKey, "SMBC2SCipherKey", _preauth, bits));
                _decryptor = new SmbCipher(_cipher, Kdf(sessionKey, "SMBS2CCipherKey", _preauth, bits));
            }

            return;
        }

        _signingKey = Kdf(sessionKey, "SMB2AESCMAC", "SmbSign\0"u8.ToArray(), 128);
        if (_cipher != 0)
        {
            _encryptor = new SmbCipher(_cipher, Kdf(sessionKey, "SMB2AESCCM", "ServerIn \0"u8.ToArray(), 128));
            _decryptor = new SmbCipher(_cipher, Kdf(sessionKey, "SMB2AESCCM", "ServerOut\0"u8.ToArray(), 128));
        }
    }

    private static byte[] Kdf(byte[] key, string label, byte[] context, int bits)
        => SP800108HmacCounterKdf.DeriveBytes(key, HashAlgorithmName.SHA256, Encoding.ASCII.GetBytes(label + "\0"), context, bits / 8);

    private void StartEncryption(bool required)
    {
        if (_encryptor is null)
        {
            if (required)
            {
                throw new SmbStatusException(NtStatus.AccessDenied, "Encrypting the connection");
            }

            return;
        }

        _encryptRequests = true;
    }

    private void Preauth(byte[] message)
    {
        if (Dialect == Smb311 || Dialect == 0)
        {
            _preauth = SHA512.HashData([.. _preauth, .. message]);
        }
    }

    private async Task<SmbResponse> ExchangeAsync(SmbCommand command, byte[] body, uint treeId, int payload, CancellationToken cancellationToken)
    {
        var charge = _largeMtu ? Math.Max(1, (payload + 65535) / 65536) : 0;
        var messageId = _messageId;
        _messageId += (ulong)Math.Max(1, charge);
        _credits -= Math.Max(1, charge);

        var message = new byte[HeaderSize + body.Length];
        message[0] = 0xFE;
        message[1] = (byte)'S';
        message[2] = (byte)'M';
        message[3] = (byte)'B';
        BinaryPrimitives.WriteUInt16LittleEndian(message.AsSpan(4), HeaderSize);
        BinaryPrimitives.WriteUInt16LittleEndian(message.AsSpan(6), (ushort)charge);
        BinaryPrimitives.WriteUInt16LittleEndian(message.AsSpan(12), (ushort)command);
        BinaryPrimitives.WriteUInt16LittleEndian(message.AsSpan(14), (ushort)Math.Max(charge, 256));
        BinaryPrimitives.WriteUInt64LittleEndian(message.AsSpan(24), messageId);
        BinaryPrimitives.WriteUInt32LittleEndian(message.AsSpan(36), treeId);
        BinaryPrimitives.WriteUInt64LittleEndian(message.AsSpan(40), command == SmbCommand.Negotiate ? 0 : _sessionId);
        body.CopyTo(message, HeaderSize);

        byte[] frame;
        if (_encryptRequests && command != SmbCommand.Negotiate && command != SmbCommand.SessionSetup)
        {
            frame = _encryptor!.Encrypt(message, _sessionId);
        }
        else
        {
            if (_signingKey is not null && command != SmbCommand.Negotiate && command != SmbCommand.SessionSetup)
            {
                BinaryPrimitives.WriteUInt32LittleEndian(message.AsSpan(16), FlagSigned);
                Signature(message).CopyTo(message, 48);
            }

            frame = message;
        }

        if (_hashPreauth)
        {
            Preauth(message);
        }

        await WriteFrameAsync(frame, cancellationToken).ConfigureAwait(false);
        while (true)
        {
            var (response, wasEncrypted) = await ReadMessageAsync(cancellationToken).ConfigureAwait(false);
            if (response.MessageId == UnsolicitedMessageId)
            {
                continue;
            }

            if ((response.Flags & FlagResponse) == 0 || response.MessageId != messageId)
            {
                throw new SmbProtocolException("The server answered a request that was not sent.");
            }

            _credits += response.CreditResponse;
            if (response.Status == NtStatus.Pending && (response.Flags & FlagAsync) != 0)
            {
                continue;
            }

            if (!wasEncrypted && _signingKey is not null && command != SmbCommand.SessionSetup && command != SmbCommand.Negotiate)
            {
                if (_encryptRequests)
                {
                    throw new SmbProtocolException("The server answered an encrypted request without encryption.");
                }

                if ((response.Flags & FlagSigned) == 0 || !SignatureValid(response.Message))
                {
                    throw new SmbProtocolException("A response from the server failed its signature check.");
                }
            }

            return response;
        }
    }

    private async Task WriteFrameAsync(byte[] frame, CancellationToken cancellationToken)
    {
        if (frame.Length > MaxFrame)
        {
            throw new SmbProtocolException("The SMB message is too large.");
        }

        var header = new byte[4];
        BinaryPrimitives.WriteInt32BigEndian(header, frame.Length);
        await _stream.WriteAsync(header, cancellationToken).ConfigureAwait(false);
        await _stream.WriteAsync(frame, cancellationToken).ConfigureAwait(false);
    }

    private async Task<(SmbResponse Response, bool Encrypted)> ReadMessageAsync(CancellationToken cancellationToken)
    {
        var header = new byte[4];
        await _stream.ReadExactlyAsync(header, cancellationToken).ConfigureAwait(false);
        var length = BinaryPrimitives.ReadInt32BigEndian(header);
        if (header[0] != 0 || length < HeaderSize || length > MaxFrame)
        {
            throw new SmbProtocolException("The server sent a malformed frame.");
        }

        var frame = new byte[length];
        await _stream.ReadExactlyAsync(frame, cancellationToken).ConfigureAwait(false);
        if (frame[0] == 0xFD && frame[1] == (byte)'S' && frame[2] == (byte)'M' && frame[3] == (byte)'B')
        {
            if (_decryptor is null)
            {
                throw new SmbProtocolException("The server sent an encrypted message before encryption was set up.");
            }

            var message = _decryptor.Decrypt(frame, _sessionId);
            return (Validated(message), true);
        }

        return (Validated(frame), false);
    }

    private static SmbResponse Validated(byte[] message)
    {
        if (message.Length < HeaderSize || message[0] != 0xFE || message[1] != (byte)'S' || message[2] != (byte)'M' || message[3] != (byte)'B')
        {
            throw new SmbProtocolException("The server sent a message that is not SMB2.");
        }

        if (BinaryPrimitives.ReadUInt32LittleEndian(message.AsSpan(20)) != 0)
        {
            throw new SmbProtocolException("The server sent a compound response that was not requested.");
        }

        return new SmbResponse(message);
    }

    private byte[] Signature(byte[] message)
    {
        var copy = (byte[])message.Clone();
        Array.Clear(copy, 48, 16);
        return Dialect >= Smb300 ? AesCmac.Compute(_signingKey!, copy) : HMACSHA256.HashData(_signingKey!, copy)[..16];
    }

    private bool SignatureValid(byte[] message)
        => CryptographicOperations.FixedTimeEquals(Signature(message), message.AsSpan(48, 16));

    private static int Align8(int value) => (value + 7) & ~7;
}
