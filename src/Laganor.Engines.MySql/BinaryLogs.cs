using System.Buffers.Binary;
using System.Formats.Tar;
using System.Globalization;

namespace Laganor.Engines.MySql;

public static class BinaryLogNames
{
    public const string StartFile = "binlogStartFile";
    public const string StartPosition = "binlogStartPosition";
    public const string EndFile = "binlogEndFile";
    public const string EndPosition = "binlogEndPosition";
    public const string Files = "binlogFiles";
    public const string ServerIdentity = "binlogServer";
    public const string LogArtifact = "binlog";
    public const string ArchiveExtension = ".binlog.tar";
}

public sealed record BinaryLogPosition(string File, long Position) : IComparable<BinaryLogPosition>
{
    public const long FirstEvent = 4;

    public static long SequenceOf(string file)
    {
        ArgumentNullException.ThrowIfNull(file);
        var dot = file.LastIndexOf('.');
        return dot >= 0 && long.TryParse(file.AsSpan(dot + 1), NumberStyles.None, CultureInfo.InvariantCulture, out var number) ? number : -1;
    }

    public static bool IsSafeName(string file)
    {
        ArgumentNullException.ThrowIfNull(file);
        return file.Length is > 0 and <= 255
               && char.IsAsciiLetterOrDigit(file[0])
               && file.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-')
               && SequenceOf(file) >= 0;
    }

    public static string BaseOf(string file)
    {
        ArgumentNullException.ThrowIfNull(file);
        var dot = file.LastIndexOf('.');
        return dot >= 0 ? file[..dot] : file;
    }

    public int CompareTo(BinaryLogPosition? other)
    {
        if (other is null)
        {
            return 1;
        }

        var bySequence = SequenceOf(File).CompareTo(SequenceOf(other.File));
        return bySequence != 0 ? bySequence : Position.CompareTo(other.Position);
    }

    public static bool operator <(BinaryLogPosition left, BinaryLogPosition right) => Compare(left, right) < 0;

    public static bool operator <=(BinaryLogPosition left, BinaryLogPosition right) => Compare(left, right) <= 0;

    public static bool operator >(BinaryLogPosition left, BinaryLogPosition right) => Compare(left, right) > 0;

    public static bool operator >=(BinaryLogPosition left, BinaryLogPosition right) => Compare(left, right) >= 0;

    private static int Compare(BinaryLogPosition? left, BinaryLogPosition? right)
        => left is null ? (right is null ? 0 : -1) : left.CompareTo(right);

    public static BinaryLogPosition? From(IReadOnlyDictionary<string, string> metadata, string fileKey, string positionKey)
    {
        ArgumentNullException.ThrowIfNull(metadata);
        return metadata.TryGetValue(fileKey, out var file) && !string.IsNullOrWhiteSpace(file)
               && metadata.TryGetValue(positionKey, out var position)
               && long.TryParse(position, NumberStyles.None, CultureInfo.InvariantCulture, out var value)
            ? new BinaryLogPosition(file.Trim(), value)
            : null;
    }
}

public sealed record ServerBinaryLog(string Name, long Size);

public sealed record BinaryLogFetchPlan(IReadOnlyList<string> Files, BinaryLogPosition Start, BinaryLogPosition End, string? GapCode)
{
    public bool Possible => GapCode is null;
}

public static class BinaryLogPlanner
{
    public static BinaryLogFetchPlan Plan(BinaryLogPosition start, IReadOnlyList<ServerBinaryLog> logsAfterFlush, EngineFlavor flavor)
    {
        ArgumentNullException.ThrowIfNull(start);
        ArgumentNullException.ThrowIfNull(logsAfterFlush);
        ArgumentNullException.ThrowIfNull(flavor);
        if (logsAfterFlush.Count == 0)
        {
            return new BinaryLogFetchPlan([], start, start, flavor.Code(MySqlErrorNames.BinaryLogOff));
        }

        var current = logsAfterFlush[^1];
        var end = new BinaryLogPosition(current.Name, BinaryLogPosition.FirstEvent);
        var index = -1;
        for (var i = 0; i < logsAfterFlush.Count; i++)
        {
            if (string.Equals(logsAfterFlush[i].Name, start.File, StringComparison.Ordinal))
            {
                index = i;
                break;
            }
        }

        if (index < 0)
        {
            return new BinaryLogFetchPlan([], start, end, flavor.Code(MySqlErrorNames.BinaryLogPurged));
        }

        if (index == logsAfterFlush.Count - 1)
        {
            return new BinaryLogFetchPlan([], start, start, null);
        }

        if (start.Position > logsAfterFlush[index].Size)
        {
            return new BinaryLogFetchPlan([], start, end, flavor.Code(MySqlErrorNames.BinaryLogPurged));
        }

        return new BinaryLogFetchPlan([.. logsAfterFlush.Skip(index).Take(logsAfterFlush.Count - 1 - index).Select(l => l.Name)], start, end, null);
    }
}

public sealed record BinaryLogEvent(string File, long Start, long End, uint Timestamp, byte Type);

public sealed record BinaryLogStop(string File, long Position);

public static class BinaryLogScanner
{
    public const int HeaderLength = 19;
    public const byte GtidEvent = 33;
    public const byte AnonymousGtidEvent = 34;
    public const byte MariaDbGtidEvent = 162;
    private static readonly byte[] _magic = [0xFE, 0x62, 0x69, 0x6E];

    public static bool IsTransactionStart(byte type) => type is GtidEvent or AnonymousGtidEvent or MariaDbGtidEvent;

    public static IEnumerable<BinaryLogEvent> Events(string file, Stream stream)
    {
        ArgumentNullException.ThrowIfNull(file);
        ArgumentNullException.ThrowIfNull(stream);
        var magic = new byte[4];
        if (stream.ReadAtLeast(magic, 4, throwOnEndOfStream: false) < 4 || !magic.AsSpan().SequenceEqual(_magic))
        {
            throw new InvalidDataException($"{file} is not a binary log file.");
        }

        long position = BinaryLogPosition.FirstEvent;
        var header = new byte[HeaderLength];
        while (true)
        {
            var read = stream.ReadAtLeast(header, HeaderLength, throwOnEndOfStream: false);
            if (read == 0)
            {
                yield break;
            }

            if (read < HeaderLength)
            {
                throw new InvalidDataException($"{file} ends inside an event header at {position}.");
            }

            var timestamp = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(0, 4));
            var type = header[4];
            var size = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(9, 4));
            if (size < HeaderLength)
            {
                throw new InvalidDataException($"{file} has an event of {size} bytes at {position}.");
            }

            var end = position + size;
            yield return new BinaryLogEvent(file, position, end, timestamp, type);
            var rest = size - HeaderLength;
            if (stream.CanSeek)
            {
                if (stream.Seek(rest, SeekOrigin.Current) > stream.Length)
                {
                    throw new InvalidDataException($"{file} ends inside the event at {position}.");
                }
            }
            else
            {
                var skip = new byte[Math.Min(rest, 64 * 1024)];
                long left = rest;
                while (left > 0)
                {
                    var n = stream.Read(skip, 0, (int)Math.Min(left, skip.Length));
                    if (n == 0)
                    {
                        throw new InvalidDataException($"{file} ends inside the event at {position}.");
                    }

                    left -= n;
                }
            }

            position = end;
        }
    }

    public static BinaryLogStop? FindStop(IEnumerable<BinaryLogEvent> events, BinaryLogPosition start, DateTimeOffset stopAtUtc)
    {
        ArgumentNullException.ThrowIfNull(events);
        ArgumentNullException.ThrowIfNull(start);
        var limit = stopAtUtc.ToUnixTimeSeconds();
        foreach (var e in events)
        {
            if (string.Equals(e.File, start.File, StringComparison.Ordinal) && e.Start < start.Position)
            {
                continue;
            }

            if (IsTransactionStart(e.Type) && e.Timestamp > limit)
            {
                return new BinaryLogStop(e.File, e.Start);
            }
        }

        return null;
    }
}

public static class BinaryLogArchive
{
    public static async Task WriteAsync(string archivePath, IReadOnlyList<string> files, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(files);
        var stream = new FileStream(archivePath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 64 * 1024, FileOptions.Asynchronous);
        await using (stream.ConfigureAwait(false))
        {
            var writer = new TarWriter(stream, TarEntryFormat.Pax, leaveOpen: true);
            await using (writer.ConfigureAwait(false))
            {
                foreach (var file in files)
                {
                    await writer.WriteEntryAsync(file, Path.GetFileName(file), cancellationToken).ConfigureAwait(false);
                }
            }

            await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    public static async Task<IReadOnlyList<string>> ExtractAsync(string archivePath, string directory, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(directory);
        var extracted = new List<string>();
        var stream = new FileStream(archivePath, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024, FileOptions.Asynchronous);
        await using (stream.ConfigureAwait(false))
        {
            var reader = new TarReader(stream);
            await using (reader.ConfigureAwait(false))
            {
                while (await reader.GetNextEntryAsync(copyData: false, cancellationToken).ConfigureAwait(false) is { } entry)
                {
                    var name = Path.GetFileName(entry.Name);
                    if (entry.EntryType is not (TarEntryType.RegularFile or TarEntryType.V7RegularFile) || name.Length == 0 || name != entry.Name || BinaryLogPosition.SequenceOf(name) < 0)
                    {
                        throw new InvalidDataException($"The binary log archive holds an unexpected entry '{entry.Name}'.");
                    }

                    var target = Path.Combine(directory, name);
                    await entry.ExtractToFileAsync(target, overwrite: false, cancellationToken).ConfigureAwait(false);
                    extracted.Add(target);
                }
            }
        }

        return extracted;
    }
}
