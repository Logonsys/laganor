using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace Laganor.Core.Identity;

public sealed class LeakedPasswords
{
    public const string ResourceName = "Laganor.Core.Identity.leaked-passwords.bin";
    public const int FormatVersion = 1;
    public const int PrefixBytes = 4;

    private static readonly byte[] _magic = "LGLP"u8.ToArray();
    private static readonly Lazy<LeakedPasswords> _bundled = new(LoadBundled, LazyThreadSafetyMode.ExecutionAndPublication);

    private readonly uint[] _prefixes;

    private LeakedPasswords(uint[] prefixes)
    {
        _prefixes = prefixes;
    }

    public static LeakedPasswords Bundled => _bundled.Value;

    public int Count => _prefixes.Length;

    public static string CanonicalForm(string normalizedPassword)
    {
        ArgumentNullException.ThrowIfNull(normalizedPassword);
        return normalizedPassword.ToLowerInvariant();
    }

    public static uint Prefix(string normalizedPassword)
    {
        var bytes = Encoding.UTF8.GetBytes(CanonicalForm(normalizedPassword));
        try
        {
            Span<byte> hash = stackalloc byte[SHA256.HashSizeInBytes];
            SHA256.HashData(bytes, hash);
            var prefix = BinaryPrimitives.ReadUInt32BigEndian(hash);
            CryptographicOperations.ZeroMemory(hash);
            return prefix;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
        }
    }

    public static LeakedPasswords Parse(ReadOnlySpan<byte> data)
    {
        if (data.Length < 9 || !data[..4].SequenceEqual(_magic) || data[4] != FormatVersion)
        {
            throw new InvalidDataException("The leaked password list has an unknown format.");
        }

        var count = BinaryPrimitives.ReadUInt32BigEndian(data[5..]);
        if (data.Length != 9 + ((long)count * PrefixBytes))
        {
            throw new InvalidDataException("The leaked password list has the wrong length.");
        }

        var prefixes = new uint[count];
        for (var i = 0; i < prefixes.Length; i++)
        {
            prefixes[i] = BinaryPrimitives.ReadUInt32BigEndian(data[(9 + (i * PrefixBytes))..]);
            if (i > 0 && prefixes[i] < prefixes[i - 1])
            {
                throw new InvalidDataException("The leaked password list is not sorted.");
            }
        }

        return new LeakedPasswords(prefixes);
    }

    public bool Contains(string normalizedPassword)
    {
        ArgumentNullException.ThrowIfNull(normalizedPassword);
        return Array.BinarySearch(_prefixes, Prefix(normalizedPassword)) >= 0;
    }

    private static LeakedPasswords LoadBundled()
    {
        using var stream = typeof(LeakedPasswords).Assembly.GetManifestResourceStream(ResourceName)
            ?? throw new InvalidOperationException("The bundled leaked password list is missing from the assembly.");
        using var memory = new MemoryStream();
        stream.CopyTo(memory);
        return Parse(memory.GetBuffer().AsSpan(0, (int)memory.Length));
    }
}
