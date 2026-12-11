using System.Security.Cryptography;
using System.Text;
using Laganor.Core.Backup;
using Xunit;

namespace Laganor.Core.Tests.Backup;

public sealed class ContentCompressionTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "lg-zst-" + Guid.NewGuid().ToString("N")[..8]);

    public ContentCompressionTests() => Directory.CreateDirectory(_directory);

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public void Dispose()
    {
        Directory.Delete(_directory, recursive: true);
    }

    [Fact]
    public async Task AFileIsCompressedNextToItselfAndDecodedBackToTheSameBytes()
    {
        var original = Encoding.UTF8.GetBytes(string.Concat(Enumerable.Repeat("INSERT INTO t VALUES (1, 'row');\n", 20_000))).Concat(RandomNumberGenerator.GetBytes(4096)).ToArray();
        var path = Path.Combine(_directory, "shop_20261210_000000Z.sql");
        await File.WriteAllBytesAsync(path, original, Token);

        var compressed = await ContentCompression.CompressAsync(path, Token);

        Assert.Equal(path + ".zst", compressed);
        Assert.False(File.Exists(path));
        Assert.True(new FileInfo(compressed).Length < original.Length / 5);
        await ContentCompression.DecodeInPlaceAsync(compressed, Path.GetFileName(compressed), Token);
        Assert.Equal(original, await File.ReadAllBytesAsync(compressed, Token));
        Assert.Equal([Path.GetFileName(compressed)], Directory.GetFiles(_directory).Select(Path.GetFileName));
    }

    [Fact]
    public async Task OnlyAPartNamedZstIsDecoded()
    {
        var path = Path.Combine(_directory, "db.bak");
        await File.WriteAllTextAsync(path, "native backup", Token);

        await ContentCompression.DecodeInPlaceAsync(path, "db_20261210_000000Z.bak", Token);

        Assert.Equal("native backup", await File.ReadAllTextAsync(path, Token));
        Assert.Equal("db.sql", ContentCompression.DecodedName("db.sql.zst"));
        Assert.Equal("db.bak", ContentCompression.DecodedName("db.bak"));
    }

    [Fact]
    public async Task DamagedCompressedDataIsRefusedAndLeavesNoPartialFile()
    {
        var path = Path.Combine(_directory, "shop.sql");
        await File.WriteAllTextAsync(path, string.Concat(Enumerable.Repeat("data ", 50_000)), Token);
        var compressed = await ContentCompression.CompressAsync(path, Token);
        var bytes = await File.ReadAllBytesAsync(compressed, Token);
        await File.WriteAllBytesAsync(compressed, bytes[..(bytes.Length / 2)], Token);
        var target = Path.Combine(_directory, "out.sql");

        await Assert.ThrowsAsync<InvalidDataException>(() => ContentCompression.DecompressAsync(compressed, target, Token));

        Assert.False(File.Exists(target));
        Assert.False(File.Exists(target + ContentCompression.PartialSuffix));
    }
}
