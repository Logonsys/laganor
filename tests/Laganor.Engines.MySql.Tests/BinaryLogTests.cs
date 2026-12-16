using System.Buffers.Binary;
using Xunit;

namespace Laganor.Engines.MySql.Tests;

public sealed class BinaryLogTests
{
    private static readonly EngineFlavor _mySql = EngineFlavor.MySql;

    private static ServerBinaryLog Log(int number, long size = 1000) => new($"binlog.{number:D6}", size);

    [Fact]
    public void ThePlanCopiesEveryClosedFileFromTheStartAndEndsAtTheNewCurrentFile()
    {
        var plan = BinaryLogPlanner.Plan(new BinaryLogPosition("binlog.000002", 300), [Log(1), Log(2), Log(3), Log(4, 4)], _mySql);

        Assert.True(plan.Possible);
        Assert.Equal(["binlog.000002", "binlog.000003"], plan.Files);
        Assert.Equal(new BinaryLogPosition("binlog.000002", 300), plan.Start);
        Assert.Equal(new BinaryLogPosition("binlog.000004", BinaryLogPosition.FirstEvent), plan.End);
    }

    [Fact]
    public void AStartFileTheServerNoLongerHasIsAGap()
    {
        var plan = BinaryLogPlanner.Plan(new BinaryLogPosition("binlog.000001", 300), [Log(2), Log(3, 4)], _mySql);

        Assert.False(plan.Possible);
        Assert.Equal("mysql.binlog-purged", plan.GapCode);
    }

    [Fact]
    public void AStartBeyondTheEndOfItsFileIsAGapBecauseTheFileWasReplaced()
    {
        var plan = BinaryLogPlanner.Plan(new BinaryLogPosition("binlog.000002", 5000), [Log(2, 1000), Log(3, 4)], _mySql);

        Assert.Equal("mysql.binlog-purged", plan.GapCode);
    }

    [Fact]
    public void AStartInTheCurrentFileCopiesNothingAndEndsWhereItStarted()
    {
        var plan = BinaryLogPlanner.Plan(new BinaryLogPosition("binlog.000003", 4), [Log(2), Log(3, 4)], _mySql);

        Assert.True(plan.Possible);
        Assert.Empty(plan.Files);
        Assert.Equal(plan.Start, plan.End);
    }

    [Fact]
    public void NoBinaryLogsMeansBinaryLoggingIsOff()
        => Assert.Equal("mysql.binlog-off", BinaryLogPlanner.Plan(new BinaryLogPosition("binlog.000001", 4), [], _mySql).GapCode);

    [Fact]
    public void PositionsOrderByFileSequenceThenOffset()
    {
        Assert.True(new BinaryLogPosition("binlog.000010", 4).CompareTo(new BinaryLogPosition("binlog.000009", 9000)) > 0);
        Assert.True(new BinaryLogPosition("binlog.000009", 100).CompareTo(new BinaryLogPosition("binlog.000009", 200)) < 0);
        Assert.Equal(12, BinaryLogPosition.SequenceOf("mysql-bin.000012"));
        Assert.Equal("mysql-bin", BinaryLogPosition.BaseOf("mysql-bin.000012"));
        Assert.Equal(-1, BinaryLogPosition.SequenceOf("binlog"));
    }

    private static byte[] Event(uint timestamp, byte type, int bodyLength)
    {
        var size = BinaryLogScanner.HeaderLength + bodyLength;
        var bytes = new byte[size];
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(0, 4), timestamp);
        bytes[4] = type;
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(9, 4), (uint)size);
        return bytes;
    }

    private static MemoryStream File(params byte[][] events)
    {
        var stream = new MemoryStream();
        stream.Write([0xFE, 0x62, 0x69, 0x6E]);
        foreach (var e in events)
        {
            stream.Write(e);
        }

        stream.Position = 0;
        return stream;
    }

    [Fact]
    public void EventsAreReadWithTheirPositionsAndTimes()
    {
        using var stream = File(Event(100, 15, 80), Event(200, BinaryLogScanner.GtidEvent, 30), Event(200, 2, 50), Event(201, 16, 12));

        var events = BinaryLogScanner.Events("binlog.000001", stream).ToList();

        Assert.Equal([4L, 103, 152, 221], events.Select(e => e.Start));
        Assert.Equal([103L, 152, 221, 252], events.Select(e => e.End));
        Assert.Equal([100u, 200, 200, 201], events.Select(e => e.Timestamp));
    }

    [Fact]
    public void TheStopIsTheFirstTransactionThatStartedAfterThePointAndNotBeforeTheStart()
    {
        var point = DateTimeOffset.FromUnixTimeSeconds(1000);
        var events = new[]
        {
            new BinaryLogEvent("binlog.000001", 4, 120, 900, 15),
            new BinaryLogEvent("binlog.000001", 120, 200, 1001, BinaryLogScanner.GtidEvent),
            new BinaryLogEvent("binlog.000001", 400, 480, 999, BinaryLogScanner.AnonymousGtidEvent),
            new BinaryLogEvent("binlog.000001", 480, 560, 1000, 2),
            new BinaryLogEvent("binlog.000002", 4, 120, 1001, 15),
            new BinaryLogEvent("binlog.000002", 120, 200, 1001, BinaryLogScanner.MariaDbGtidEvent),
        };

        Assert.Equal(new BinaryLogStop("binlog.000002", 120), BinaryLogScanner.FindStop(events, new BinaryLogPosition("binlog.000001", 300), point));
        Assert.Equal(new BinaryLogStop("binlog.000001", 120), BinaryLogScanner.FindStop(events, new BinaryLogPosition("binlog.000001", 4), point));
        Assert.Null(BinaryLogScanner.FindStop(events, new BinaryLogPosition("binlog.000001", 4), DateTimeOffset.FromUnixTimeSeconds(5000)));
    }

    [Fact]
    public void AFileThatIsNotABinaryLogOrIsCutShortIsRefused()
    {
        using var wrong = new MemoryStream([1, 2, 3, 4, 5]);
        Assert.Throws<InvalidDataException>(() => BinaryLogScanner.Events("x", wrong).ToList());

        using var cut = File(Event(100, 15, 80));
        cut.SetLength(cut.Length - 10);
        Assert.Throws<InvalidDataException>(() => BinaryLogScanner.Events("x", cut).ToList());
    }

    [Fact]
    public async Task TheArchiveKeepsTheFilesAndRefusesEntriesThatAreNotPlainBinaryLogs()
    {
        var root = Directory.CreateTempSubdirectory("lg-binlog-");
        try
        {
            var first = Path.Combine(root.FullName, "binlog.000007");
            var second = Path.Combine(root.FullName, "binlog.000008");
            await System.IO.File.WriteAllBytesAsync(first, [0xFE, 0x62, 0x69, 0x6E, 1], TestContext.Current.CancellationToken);
            await System.IO.File.WriteAllBytesAsync(second, [0xFE, 0x62, 0x69, 0x6E, 2], TestContext.Current.CancellationToken);
            var archive = Path.Combine(root.FullName, "logs.binlog.tar");

            await BinaryLogArchive.WriteAsync(archive, [first, second], TestContext.Current.CancellationToken);
            var extracted = await BinaryLogArchive.ExtractAsync(archive, Path.Combine(root.FullName, "out"), TestContext.Current.CancellationToken);

            Assert.Equal(["binlog.000007", "binlog.000008"], extracted.Select(Path.GetFileName));
            Assert.Equal([0xFE, 0x62, 0x69, 0x6E, 2], await System.IO.File.ReadAllBytesAsync(extracted[1], TestContext.Current.CancellationToken));

            var evil = Path.Combine(root.FullName, "evil.tar");
            using (var stream = System.IO.File.Create(evil))
            using (var writer = new System.Formats.Tar.TarWriter(stream))
            {
                writer.WriteEntry(first, "../binlog.000001");
            }

            await Assert.ThrowsAsync<InvalidDataException>(() => BinaryLogArchive.ExtractAsync(evil, Path.Combine(root.FullName, "evil-out"), TestContext.Current.CancellationToken));
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }
}

public sealed class BinaryLogNameTests
{
    [Theory]
    [InlineData("binlog.000001", true)]
    [InlineData("mysql-bin.000042", true)]
    [InlineData("host_name-relay.123", true)]
    [InlineData("--result-file=x.000001", false)]
    [InlineData("-binlog.000001", false)]
    [InlineData("../binlog.000001", false)]
    [InlineData("dir/binlog.000001", false)]
    [InlineData("binlog.000001 --host=x", false)]
    [InlineData("binlog", false)]
    [InlineData("", false)]
    public void OnlyPlainLogFileNamesAreAccepted(string name, bool safe)
        => Xunit.Assert.Equal(safe, BinaryLogPosition.IsSafeName(name));
}
