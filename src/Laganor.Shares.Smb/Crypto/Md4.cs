using System.Buffers.Binary;
using System.Numerics;

namespace Laganor.Shares.Smb.Crypto;

internal static class Md4
{
    public static byte[] Hash(ReadOnlySpan<byte> input)
    {
        var a = 0x67452301u;
        var b = 0xefcdab89u;
        var c = 0x98badcfeu;
        var d = 0x10325476u;
        var padded = new byte[((input.Length + 8) / 64 + 1) * 64];
        input.CopyTo(padded);
        padded[input.Length] = 0x80;
        BinaryPrimitives.WriteUInt64LittleEndian(padded.AsSpan(padded.Length - 8), (ulong)input.Length * 8);
        Span<uint> x = stackalloc uint[16];
        for (var block = 0; block < padded.Length; block += 64)
        {
            for (var i = 0; i < 16; i++)
            {
                x[i] = BinaryPrimitives.ReadUInt32LittleEndian(padded.AsSpan(block + i * 4));
            }

            var aa = a;
            var bb = b;
            var cc = c;
            var dd = d;
            for (var i = 0; i < 16; i += 4)
            {
                a = Round1(a, b, c, d, x[i], 3);
                d = Round1(d, a, b, c, x[i + 1], 7);
                c = Round1(c, d, a, b, x[i + 2], 11);
                b = Round1(b, c, d, a, x[i + 3], 19);
            }

            for (var i = 0; i < 4; i++)
            {
                a = Round2(a, b, c, d, x[i], 3);
                d = Round2(d, a, b, c, x[i + 4], 5);
                c = Round2(c, d, a, b, x[i + 8], 9);
                b = Round2(b, c, d, a, x[i + 12], 13);
            }

            foreach (var i in _round3Order)
            {
                a = Round3(a, b, c, d, x[i], 3);
                d = Round3(d, a, b, c, x[i + 8], 9);
                c = Round3(c, d, a, b, x[i + 4], 11);
                b = Round3(b, c, d, a, x[i + 12], 15);
            }

            a += aa;
            b += bb;
            c += cc;
            d += dd;
        }

        var output = new byte[16];
        BinaryPrimitives.WriteUInt32LittleEndian(output, a);
        BinaryPrimitives.WriteUInt32LittleEndian(output.AsSpan(4), b);
        BinaryPrimitives.WriteUInt32LittleEndian(output.AsSpan(8), c);
        BinaryPrimitives.WriteUInt32LittleEndian(output.AsSpan(12), d);
        return output;
    }

    private static readonly int[] _round3Order = [0, 2, 1, 3];

    private static uint Round1(uint a, uint b, uint c, uint d, uint x, int s)
        => BitOperations.RotateLeft(a + ((b & c) | (~b & d)) + x, s);

    private static uint Round2(uint a, uint b, uint c, uint d, uint x, int s)
        => BitOperations.RotateLeft(a + ((b & c) | (b & d) | (c & d)) + x + 0x5a827999u, s);

    private static uint Round3(uint a, uint b, uint c, uint d, uint x, int s)
        => BitOperations.RotateLeft(a + (b ^ c ^ d) + x + 0x6ed9eba1u, s);
}
