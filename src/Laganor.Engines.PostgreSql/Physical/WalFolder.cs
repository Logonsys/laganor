using System.Globalization;

namespace Laganor.Engines.PostgreSql.Physical;

public sealed record WalFolderSegment(string Path, ulong Number);

public static class WalFolder
{
    public const string Prefix = "laganor-wal-";

    private const ulong BytesPerLogId = 0x100000000;

    public static string For(string stagingDirectory, string slot, string systemId, int timeline)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(stagingDirectory);
        return Path.Combine(stagingDirectory, string.Create(CultureInfo.InvariantCulture, $"{PrefixOf(slot)}{systemId}-{timeline}"));
    }

    public static ulong SegmentOf(Lsn position, long segmentSize) => position.Value / (ulong)segmentSize;

    public static Lsn StartOf(ulong segment, long segmentSize) => new(segment * (ulong)segmentSize);

    public static long SegmentsBetween(Lsn start, Lsn end, long segmentSize)
        => end <= start ? 0 : (long)(SegmentOf(new Lsn(end.Value - 1), segmentSize) - SegmentOf(start, segmentSize)) + 1;

    public static string NameOf(ulong segment, int timeline, long segmentSize)
    {
        var perLogId = BytesPerLogId / (ulong)segmentSize;
        return string.Create(CultureInfo.InvariantCulture, $"{timeline:X8}{segment / perLogId:X8}{segment % perLogId:X8}");
    }

    public static ulong NumberOf(string segment, long segmentSize)
    {
        ArgumentNullException.ThrowIfNull(segment);
        var logId = ulong.Parse(segment.AsSpan(8, 8), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture);
        var part = ulong.Parse(segment.AsSpan(16, 8), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture);
        return (logId * (BytesPerLogId / (ulong)segmentSize)) + part;
    }

    public static IReadOnlyList<WalFolderSegment> Complete(string directory, long segmentSize)
    {
        if (segmentSize <= 0 || !Directory.Exists(directory))
        {
            return [];
        }

        var segments = Directory.EnumerateFiles(directory)
            .Select(f => WalSegmentFile.From(f, 0))
            .OfType<WalSegmentFile>()
            .Where(s => !s.Partial && (s.Compressed || (new FileInfo(s.Path).Length == segmentSize && !IsPlaceholder(s.Path))))
            .Select(s => new WalFolderSegment(s.Path, NumberOf(s.Segment, segmentSize)))
            .OrderByDescending(s => s.Number)
            .ToList();
        var newest = segments.TakeWhile((s, i) => i == 0 || segments[i - 1].Number == s.Number + 1).ToList();
        newest.Reverse();
        return newest;
    }

    public static bool Covers(string directory, Lsn from, Lsn serverKeepsFrom, long segmentSize)
        => segmentSize > 0 && Covers(Complete(directory, segmentSize), from, serverKeepsFrom, segmentSize);

    public static Lsn Prepare(string directory, int timeline, Lsn from, Lsn serverKeepsFrom, long segmentSize)
    {
        Directory.CreateDirectory(directory);
        var first = SegmentOf(from, segmentSize);
        var complete = Complete(directory, segmentSize);
        var kept = Covers(complete, from, serverKeepsFrom, segmentSize) ? complete.Where(s => s.Number >= first).ToList() : [];
        var keptPaths = kept.Select(s => s.Path).ToHashSet(StringComparer.Ordinal);
        foreach (var file in Directory.EnumerateFiles(directory).Where(f => !keptPaths.Contains(f)).ToList())
        {
            File.Delete(file);
        }

        if (kept.Count > 0)
        {
            return StartOf(kept[^1].Number + 1, segmentSize);
        }

        if (first > 0)
        {
            using var placeholder = new FileStream(Path.Combine(directory, NameOf(first - 1, timeline, segmentSize)), FileMode.CreateNew, FileAccess.Write, FileShare.None);
            placeholder.SetLength(segmentSize);
        }

        return StartOf(first, segmentSize);
    }

    public static IReadOnlyList<string> Received(string directory)
        =>
        [
            .. Directory.EnumerateFiles(directory)
                .Where(f => WalSegmentFile.From(f, 0) is { } segment && (segment.Compressed || !IsPlaceholder(f)))
                .Order(StringComparer.Ordinal),
        ];

    public static IReadOnlyList<string> Others(string stagingDirectory, string slot, string? current)
        => !Directory.Exists(stagingDirectory)
            ? []
            : [.. Directory.EnumerateDirectories(stagingDirectory, PrefixOf(slot) + "*").Where(d => current is null || !string.Equals(Path.GetFileName(d), Path.GetFileName(current), StringComparison.Ordinal))];

    private static string PrefixOf(string slot) => Prefix + slot + "-";

    private static bool Covers(IReadOnlyList<WalFolderSegment> complete, Lsn from, Lsn serverKeepsFrom, long segmentSize)
        => complete.Count == 0
            ? SegmentOf(from, segmentSize) >= SegmentOf(serverKeepsFrom, segmentSize)
            : complete[0].Number <= SegmentOf(from, segmentSize) && complete[^1].Number + 1 >= SegmentOf(serverKeepsFrom, segmentSize);

    private static bool IsPlaceholder(string path)
    {
        using var stream = File.OpenRead(path);
        Span<byte> magic = stackalloc byte[sizeof(ushort)];
        return stream.ReadAtLeast(magic, magic.Length, throwOnEndOfStream: false) < magic.Length || magic.IndexOfAnyExcept((byte)0) < 0;
    }
}
