namespace Laganor.Shares.Smb.Authentication;

internal static class Spnego
{
    private static readonly byte[] _spnegoOid = [0x06, 0x06, 0x2b, 0x06, 0x01, 0x05, 0x05, 0x02];
    private static readonly byte[] _ntlmOid = [0x06, 0x0a, 0x2b, 0x06, 0x01, 0x04, 0x01, 0x82, 0x37, 0x02, 0x02, 0x0a];

    public static byte[] MechTypes => Tag(0x30, _ntlmOid);

    public static byte[] InitialToken(byte[] ntlmNegotiate)
    {
        var init = Tag(0x30, Tag(0xa0, MechTypes), Tag(0xa2, Tag(0x04, ntlmNegotiate)));
        return Tag(0x60, _spnegoOid, Tag(0xa0, init));
    }

    public static byte[] ResponseToken(byte[] ntlmAuthenticate, byte[]? mechListMic)
    {
        var parts = new List<byte[]> { Tag(0xa2, Tag(0x04, ntlmAuthenticate)) };
        if (mechListMic is not null)
        {
            parts.Add(Tag(0xa3, Tag(0x04, mechListMic)));
        }

        return Tag(0xa1, Tag(0x30, [.. parts]));
    }

    public static byte[] InnerToken(byte[] token)
    {
        if (token.Length >= 7 && token[0] == (byte)'N' && token[1] == (byte)'T' && token[2] == (byte)'L')
        {
            return token;
        }

        var reader = new Reader(token);
        var outer = reader.Next();
        if (outer.Tag == 0x60)
        {
            var inner = new Reader(outer.Value);
            inner.Next();
            outer = inner.Next();
        }

        if (outer.Tag is not (0xa0 or 0xa1))
        {
            throw new SmbProtocolException("The server sent an invalid security token.");
        }

        var sequence = new Reader(new Reader(outer.Value).Next().Value);
        while (!sequence.AtEnd)
        {
            var field = sequence.Next();
            if (field.Tag == 0xa2)
            {
                return new Reader(field.Value).Next().Value;
            }
        }

        throw new SmbProtocolException("The server sent no NTLM challenge.");
    }

    public static bool Rejected(byte[] token)
    {
        if (token.Length == 0 || token[0] != 0xa1)
        {
            return false;
        }

        var sequence = new Reader(new Reader(new Reader(token).Next().Value).Next().Value);
        while (!sequence.AtEnd)
        {
            var field = sequence.Next();
            if (field.Tag == 0xa0)
            {
                var state = new Reader(field.Value).Next().Value;
                return state.Length == 1 && state[0] == 2;
            }
        }

        return false;
    }

    private static byte[] Tag(byte tag, params byte[][] content)
    {
        var length = content.Sum(c => c.Length);
        var header = new List<byte> { tag };
        if (length < 0x80)
        {
            header.Add((byte)length);
        }
        else if (length <= 0xff)
        {
            header.Add(0x81);
            header.Add((byte)length);
        }
        else if (length <= 0xffff)
        {
            header.Add(0x82);
            header.Add((byte)(length >> 8));
            header.Add((byte)length);
        }
        else
        {
            header.Add(0x83);
            header.Add((byte)(length >> 16));
            header.Add((byte)(length >> 8));
            header.Add((byte)length);
        }

        var output = new byte[header.Count + length];
        header.CopyTo(output);
        var offset = header.Count;
        foreach (var part in content)
        {
            part.CopyTo(output, offset);
            offset += part.Length;
        }

        return output;
    }

    private sealed class Reader
    {
        private readonly byte[] _data;
        private int _offset;

        public Reader(byte[] data) => _data = data;

        public bool AtEnd => _offset >= _data.Length;

        public (byte Tag, byte[] Value) Next()
        {
            if (_offset + 2 > _data.Length)
            {
                throw new SmbProtocolException("The server sent an invalid security token.");
            }

            var tag = _data[_offset++];
            int length = _data[_offset++];
            if (length >= 0x80)
            {
                var count = length & 0x7f;
                if (count is 0 or > 3 || _offset + count > _data.Length)
                {
                    throw new SmbProtocolException("The server sent an invalid security token.");
                }

                length = 0;
                for (var i = 0; i < count; i++)
                {
                    length = (length << 8) | _data[_offset++];
                }
            }

            if (_offset + length > _data.Length)
            {
                throw new SmbProtocolException("The server sent an invalid security token.");
            }

            var value = _data.AsSpan(_offset, length).ToArray();
            _offset += length;
            return (tag, value);
        }
    }
}
