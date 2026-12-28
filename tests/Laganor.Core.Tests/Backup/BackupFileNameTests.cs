using Laganor.Core.Backup;
using Xunit;

namespace Laganor.Core.Tests.Backup;

public sealed class BackupFileNameTests
{
    private static readonly string[] _known = [".bak", ".sql.gz", ".dump"];

    [Fact]
    public void CreateUsesUtcTimestampWithTrailingZ()
    {
        var local = new DateTimeOffset(2026, 1, 2, 5, 4, 3, TimeSpan.FromHours(3));

        Assert.Equal("Sales_20260102_020403Z.bak", BackupFileName.Create("Sales", local, ".bak"));
        Assert.Equal("Sales_20260102_020403Z.sql.gz", BackupFileName.Create("Sales", local, ".sql.gz"));
    }

    [Fact]
    public void CreateReplacesCharactersThatAreUnsafeInFileNames()
    {
        var name = BackupFileName.Create("a/b\\c:d*e?f\"g<h>i|j\tk", DateTimeOffset.UnixEpoch, ".dump");

        Assert.Equal("a_b_c_d_e_f_g_h_i_j_k_19700101_000000Z.dump", name);
    }

    [Fact]
    public void TheNameCarriesTheIdOfTheBackupAndParsesWithAndWithoutIt()
    {
        var timestamp = new DateTimeOffset(2026, 12, 1, 23, 59, 58, TimeSpan.Zero);

        var name = BackupFileName.Create("My-Db_2024", timestamp, ".bak", "20261201T235958000Z-0a1b2c3d");

        Assert.Equal("My-Db_2024_20261201_235958Z-0a1b2c3d.bak", name);
        Assert.True(BackupFileName.TryParse(name, _known, out var info));
        Assert.Equal(("My-Db_2024", timestamp, ".bak"), (info.Database, info.TimestampUtc, info.Extension));
        Assert.True(BackupFileName.IsBackupFile("My-Db_2024_20261201_235958Z.bak", _known));
        Assert.False(BackupFileName.IsBackupFile("My-Db_2024_20261201_235958Z-0a1b.bak", _known));
    }

    [Theory]
    [InlineData(".bak", false)]
    [InlineData(".bak", true)]
    [InlineData(".sql.gz", false)]
    [InlineData(".sql.gz", true)]
    [InlineData(".dump", true)]
    public void ParseRoundTripsWhatCreateProduces(string extension, bool encrypted)
    {
        var timestamp = new DateTimeOffset(2026, 12, 1, 23, 59, 58, TimeSpan.Zero);
        var name = BackupFileName.Create("My_Db_2024", timestamp, extension);
        if (encrypted)
        {
            name = BackupFileName.ToEncrypted(name);
        }

        Assert.True(BackupFileName.TryParse(name, _known, out var info));
        Assert.Equal("My_Db_2024", info.Database);
        Assert.Equal(timestamp, info.TimestampUtc);
        Assert.Equal(TimeSpan.Zero, info.TimestampUtc.Offset);
        Assert.Equal(extension, info.Extension);
        Assert.Equal(encrypted, info.IsEncrypted);
    }

    [Theory]
    [InlineData("Sales_20260102_020403.bak")]
    [InlineData("Sales_20260102_020403Z.zip")]
    [InlineData("Sales_20260102_020403Z.gz")]
    [InlineData("Sales_20260102_020403Z.sql")]
    [InlineData("Sales_20260102_020403Z.BAK")]
    [InlineData("Sales_20260102_020403Z.enc")]
    [InlineData("Sales_20260102_020403Z.bak.enc.enc")]
    [InlineData("Sales_2026010_020403Z.bak")]
    [InlineData("Sales_20261341_020403Z.bak")]
    [InlineData("_20260102_020403Z.bak")]
    [InlineData("Sales_20260102_020403Z.bak.enc.tmp")]
    [InlineData("notes.txt")]
    [InlineData("")]
    [InlineData(null)]
    public void ParseRejectsNamesTheNamerDoesNotProduceForKnownExtensions(string? name)
        => Assert.False(BackupFileName.TryParse(name, _known, out _));

    [Fact]
    public void ParseOnlyAcceptsTheExtensionsItIsGiven()
    {
        const string name = "Sales_20260102_020403Z.dump.enc";

        Assert.True(BackupFileName.IsBackupFile(name, [".dump"]));
        Assert.False(BackupFileName.IsBackupFile(name, [".bak"]));
        Assert.False(BackupFileName.IsBackupFile(name, []));
    }

    [Theory]
    [InlineData(".bak", true)]
    [InlineData(".sql.gz", true)]
    [InlineData(".tar", true)]
    [InlineData("bak", false)]
    [InlineData(".", false)]
    [InlineData(".Bak", false)]
    [InlineData(".sql..gz", false)]
    [InlineData(".enc", false)]
    [InlineData(".bak.enc", false)]
    [InlineData(".b-k", false)]
    [InlineData(".abcdefghijklmnop", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void ExtensionsAreLowerCaseDottedSegments(string? extension, bool expected)
        => Assert.Equal(expected, BackupFileName.IsValidExtension(extension));

    [Fact]
    public void CreateRejectsAnInvalidExtension()
        => Assert.Throws<ArgumentException>(() => BackupFileName.Create("Sales", DateTimeOffset.UnixEpoch, "bak"));

    [Fact]
    public void EncryptedSuffixHelpers()
    {
        Assert.True(BackupFileName.IsEncrypted("x.bak.enc"));
        Assert.False(BackupFileName.IsEncrypted("x.bak"));
        Assert.Equal("x.bak", BackupFileName.WithoutEncryptedSuffix("x.bak.enc"));
        Assert.Equal("x.bak", BackupFileName.WithoutEncryptedSuffix("x.bak"));
    }
}
