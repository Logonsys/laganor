using System.Formats.Tar;
using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Laganor.Engines.PostgreSql.Physical;

public readonly record struct Lsn(ulong Value) : IComparable<Lsn>
{
    public static Lsn Parse(string text)
    {
        if (!TryParse(text, out var lsn))
        {
            throw new FormatException($"'{text}' is not a PostgreSQL WAL location.");
        }

        return lsn;
    }

    public static bool TryParse(string? text, out Lsn lsn)
    {
        lsn = default;
        var slash = text?.IndexOf('/', StringComparison.Ordinal) ?? -1;
        if (text is null || slash <= 0 || slash == text.Length - 1
            || !uint.TryParse(text.AsSpan(0, slash), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var high)
            || !uint.TryParse(text.AsSpan(slash + 1), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var low))
        {
            return false;
        }

        lsn = new Lsn(((ulong)high << 32) | low);
        return true;
    }

    public int CompareTo(Lsn other) => Value.CompareTo(other.Value);

    public static bool operator <(Lsn left, Lsn right) => left.Value < right.Value;

    public static bool operator >(Lsn left, Lsn right) => left.Value > right.Value;

    public static bool operator <=(Lsn left, Lsn right) => left.Value <= right.Value;

    public static bool operator >=(Lsn left, Lsn right) => left.Value >= right.Value;

    public static Lsn Max(Lsn left, Lsn right) => left >= right ? left : right;

    public override string ToString()
        => string.Create(CultureInfo.InvariantCulture, $"{Value >> 32:X}/{Value & 0xFFFFFFFF:X}");
}

public static class PhysicalNames
{
    public const string InstanceExtension = ".pgbase.tar";
    public const string WalExtension = ".wal.tar";
    public const string ManifestEntry = "backup_manifest";
    public const string BaseEntry = "base.tar";
    public const string WalEntry = "pg_wal.tar";
    public const string GzipSuffix = ".gz";
    public const string PartialSuffix = ".partial";

    public const string Format = "postgresql.format";
    public const string PhysicalFormat = "physical";
    public const string WalFormat = "wal";
    public const string StartLsn = "postgresql.startLsn";
    public const string EndLsn = "postgresql.endLsn";
    public const string Timeline = "postgresql.timeline";
    public const string SystemId = "postgresql.systemId";
    public const string Slot = "postgresql.slot";
    public const string Databases = "postgresql.databases";
    public const string WalFiles = "postgresql.walFiles";
    public const string ServerMajor = "postgresql.serverMajor";
    public const string WalSegmentSize = "postgresql.walSegmentSize";
    public const string DataBytes = "postgresql.dataBytes";

    public const int MaxSlotNameLength = 63;

    public static bool IsInstanceArtifact(string path) => Path.GetFileName(path).EndsWith(InstanceExtension, StringComparison.Ordinal);

    public static bool IsWalArtifact(string path) => Path.GetFileName(path).EndsWith(WalExtension, StringComparison.Ordinal);

    public static string SlotFor(string sourceId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceId);
        var name = "laganor_" + sourceId.Replace('-', '_');
        return name.Length <= MaxSlotNameLength ? name : name[..MaxSlotNameLength];
    }
}

public sealed record WalRange(int Timeline, Lsn Start, Lsn End);

public static class BaseBackupManifest
{
    public static IReadOnlyList<WalRange> WalRanges(string json)
    {
        ArgumentNullException.ThrowIfNull(json);
        using var document = JsonDocument.Parse(json);
        if (!document.RootElement.TryGetProperty("WAL-Ranges", out var ranges) || ranges.ValueKind != JsonValueKind.Array)
        {
            throw new InvalidDataException("The backup manifest has no WAL ranges.");
        }

        var result = new List<WalRange>();
        foreach (var range in ranges.EnumerateArray())
        {
            result.Add(new WalRange(
                range.GetProperty("Timeline").GetInt32(),
                Lsn.Parse(range.GetProperty("Start-LSN").GetString() ?? ""),
                Lsn.Parse(range.GetProperty("End-LSN").GetString() ?? "")));
        }

        if (result.Count == 0)
        {
            throw new InvalidDataException("The backup manifest has no WAL ranges.");
        }

        return result;
    }

    public static IReadOnlyDictionary<string, long> FileSizes(string json)
    {
        ArgumentNullException.ThrowIfNull(json);
        using var document = JsonDocument.Parse(json);
        var sizes = new Dictionary<string, long>(StringComparer.Ordinal);
        if (document.RootElement.TryGetProperty("Files", out var files) && files.ValueKind == JsonValueKind.Array)
        {
            foreach (var file in files.EnumerateArray())
            {
                if (file.TryGetProperty("Path", out var path) && path.GetString() is { } name && file.TryGetProperty("Size", out var size))
                {
                    sizes[name] = size.GetInt64();
                }
            }
        }

        return sizes;
    }
}

public sealed partial record WalSegmentFile(string Path, string Segment, bool Partial, bool Compressed, int Order)
{
    public static WalSegmentFile? From(string path, int order)
    {
        ArgumentNullException.ThrowIfNull(path);
        var name = System.IO.Path.GetFileName(path);
        var match = SegmentPattern().Match(name);
        return match.Success
            ? new WalSegmentFile(path, match.Groups["segment"].Value, match.Groups["partial"].Success, match.Groups["gz"].Success, order)
            : null;
    }

    public static bool IsSegmentName(string name) => SegmentPattern().IsMatch(name);

    [GeneratedRegex(@"^(?<segment>[0-9A-F]{24})(?<gz>\.gz)?(?<partial>\.partial)?$", RegexOptions.CultureInvariant)]
    private static partial Regex SegmentPattern();
}

public static class WalSelection
{
    public static IReadOnlyList<WalSegmentFile> Choose(IEnumerable<WalSegmentFile> files)
    {
        ArgumentNullException.ThrowIfNull(files);
        return
        [
            .. files
                .GroupBy(f => f.Segment, StringComparer.Ordinal)
                .Select(g => g.OrderBy(f => f.Partial).ThenByDescending(f => f.Order).First())
                .OrderBy(f => f.Segment, StringComparer.Ordinal),
        ];
    }
}

public enum RecoveryTargetKind
{
    Immediate,
    Time,
    Latest,
}

public sealed record RecoverySettings
{
    public required string SocketDirectory { get; init; }

    public required string HbaFile { get; init; }

    public required string IdentFile { get; init; }

    public int Port { get; init; } = 5432;

    public RecoveryTargetKind Target { get; init; }

    public DateTimeOffset? TargetTimeUtc { get; init; }
}

public static class RecoveryConfiguration
{
    public const string HbaFileName = "laganor_hba.conf";
    public const string IdentFileName = "laganor_ident.conf";
    public const string AutoConfFileName = "postgresql.auto.conf";
    public const string ConfFileName = "postgresql.conf";
    public const string SignalFileName = "recovery.signal";
    public const string HbaContent = "local all all trust\n";

    public static string Render(RecoverySettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var builder = new StringBuilder();
        Line(builder, "listen_addresses", Quote(""));
        Line(builder, "port", settings.Port.ToString(CultureInfo.InvariantCulture));
        Line(builder, "unix_socket_directories", Quote(settings.SocketDirectory));
        Line(builder, "hba_file", Quote(settings.HbaFile));
        Line(builder, "ident_file", Quote(settings.IdentFile));
        Line(builder, "shared_preload_libraries", Quote(""));
        Line(builder, "archive_mode", "off");
        Line(builder, "hot_standby", "off");
        Line(builder, "ssl", "off");
        Line(builder, "max_connections", "20");
        Line(builder, "max_prepared_transactions", "64");
        Line(builder, "shared_buffers", Quote("128MB"));
        Line(builder, "huge_pages", "off");
        Line(builder, "logging_collector", "off");
        Line(builder, "log_destination", Quote("stderr"));
        Line(builder, "primary_conninfo", Quote(""));
        Line(builder, "restore_command", Quote("exit 1"));
        Line(builder, "recovery_target_timeline", Quote("current"));
        Line(builder, "recovery_target_action", Quote("promote"));
        switch (settings.Target)
        {
            case RecoveryTargetKind.Immediate:
                Line(builder, "recovery_target", Quote("immediate"));
                break;
            case RecoveryTargetKind.Time:
                var at = settings.TargetTimeUtc ?? throw new ArgumentException("A time target needs a time.", nameof(settings));
                Line(builder, "recovery_target_time", Quote(at.UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss.ffffff", CultureInfo.InvariantCulture) + "+00"));
                Line(builder, "recovery_target_inclusive", "true");
                break;
        }

        return builder.ToString();
    }

    public static string Quote(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (value.Contains('\n', StringComparison.Ordinal) || value.Contains('\r', StringComparison.Ordinal) || value.Contains('\0', StringComparison.Ordinal))
        {
            throw new ArgumentException("A configuration value cannot contain a line break.", nameof(value));
        }

        return "'" + value.Replace('\\', '/').Replace("'", "''", StringComparison.Ordinal) + "'";
    }

    public static string TablespaceMap(IEnumerable<(string Oid, string Path)> tablespaces)
    {
        ArgumentNullException.ThrowIfNull(tablespaces);
        var builder = new StringBuilder();
        foreach (var (oid, path) in tablespaces)
        {
            if (!oid.All(char.IsAsciiDigit) || oid.Length == 0 || path.Contains('\n', StringComparison.Ordinal))
            {
                throw new InvalidDataException($"Tablespace '{oid}' cannot be mapped.");
            }

            builder.Append(oid).Append(' ').Append(path.Replace('\\', '/')).Append('\n');
        }

        return builder.ToString();
    }

    public static IReadOnlyList<string> TablespaceOids(string map)
    {
        ArgumentNullException.ThrowIfNull(map);
        return
        [
            .. map.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(line => line.Split(' ', 2)[0])
                .Where(oid => oid.Length > 0 && oid.All(char.IsAsciiDigit)),
        ];
    }

    private static void Line(StringBuilder builder, string name, string value)
        => builder.Append(name).Append(" = ").Append(value).Append('\n');
}

public static class PhysicalArchive
{
    public static async Task WriteAsync(string archivePath, IReadOnlyList<(string File, string Name)> entries, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(entries);
        var stream = new FileStream(archivePath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 64 * 1024, FileOptions.Asynchronous);
        await using (stream.ConfigureAwait(false))
        {
            var writer = new TarWriter(stream, TarEntryFormat.Pax, leaveOpen: true);
            await using (writer.ConfigureAwait(false))
            {
                foreach (var (file, name) in entries)
                {
                    await writer.WriteEntryAsync(file, name, cancellationToken).ConfigureAwait(false);
                }
            }

            await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
            stream.Flush(flushToDisk: true);
        }
    }

    public static async Task<IReadOnlyList<string>> ExtractFlatAsync(string archivePath, string directory, Func<string, bool> accepts, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(accepts);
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
                    if (entry.EntryType is not (TarEntryType.RegularFile or TarEntryType.V7RegularFile) || name.Length == 0 || name != entry.Name || !accepts(name))
                    {
                        throw new InvalidDataException($"The archive holds an unexpected entry '{entry.Name}'.");
                    }

                    var target = Path.Combine(directory, name);
                    await entry.ExtractToFileAsync(target, overwrite: false, cancellationToken).ConfigureAwait(false);
                    extracted.Add(target);
                }
            }
        }

        return extracted;
    }

    public static async Task<long> ExtractTreeAsync(string tarPath, string directory, CancellationToken cancellationToken)
    {
        var root = Path.GetFullPath(directory);
        Directory.CreateDirectory(root);
        var rootWithSeparator = Path.EndsInDirectorySeparator(root) ? root : root + Path.DirectorySeparatorChar;
        long bytes = 0;
        var file = new FileStream(tarPath, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024, FileOptions.Asynchronous);
        await using (file.ConfigureAwait(false))
        {
            Stream input = tarPath.EndsWith(PhysicalNames.GzipSuffix, StringComparison.Ordinal) ? new GZipStream(file, CompressionMode.Decompress, leaveOpen: true) : file;
            await using (input.ConfigureAwait(false))
            {
                var reader = new TarReader(input);
                await using (reader.ConfigureAwait(false))
                {
                    while (await reader.GetNextEntryAsync(copyData: false, cancellationToken).ConfigureAwait(false) is { } entry)
                    {
                        var relative = entry.Name.Replace('\\', '/').TrimStart('/');
                        if (relative.Length == 0 || relative == ".")
                        {
                            continue;
                        }

                        var target = Path.GetFullPath(Path.Combine(root, relative));
                        if (!target.StartsWith(rootWithSeparator, StringComparison.Ordinal) && !string.Equals(target, root, StringComparison.Ordinal))
                        {
                            throw new InvalidDataException($"The backup holds an entry '{entry.Name}' outside its folder.");
                        }

                        switch (entry.EntryType)
                        {
                            case TarEntryType.Directory:
                                Directory.CreateDirectory(target);
                                break;
                            case TarEntryType.RegularFile or TarEntryType.V7RegularFile:
                                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                                await entry.ExtractToFileAsync(target, overwrite: true, cancellationToken).ConfigureAwait(false);
                                bytes += entry.Length;
                                break;
                            case TarEntryType.SymbolicLink when relative.StartsWith("pg_tblspc/", StringComparison.Ordinal):
                                break;
                            default:
                                throw new InvalidDataException($"The backup holds an entry '{entry.Name}' of an unexpected type {entry.EntryType}.");
                        }
                    }
                }
            }
        }

        return bytes;
    }

    public static async Task<IReadOnlyList<string>> EntryNamesAsync(string archivePath, CancellationToken cancellationToken)
    {
        var names = new List<string>();
        var stream = new FileStream(archivePath, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024, FileOptions.Asynchronous);
        await using (stream.ConfigureAwait(false))
        {
            var reader = new TarReader(stream);
            await using (reader.ConfigureAwait(false))
            {
                while (await reader.GetNextEntryAsync(copyData: false, cancellationToken).ConfigureAwait(false) is { } entry)
                {
                    names.Add(entry.Name);
                }
            }
        }

        return names;
    }

    public static async Task<long> CopyDecompressedAsync(string source, string target, CancellationToken cancellationToken)
    {
        var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024, FileOptions.Asynchronous);
        await using (input.ConfigureAwait(false))
        {
            Stream reader = source.Contains(PhysicalNames.GzipSuffix, StringComparison.Ordinal) ? new GZipStream(input, CompressionMode.Decompress, leaveOpen: true) : input;
            await using (reader.ConfigureAwait(false))
            {
                var output = new FileStream(target, FileMode.Create, FileAccess.Write, FileShare.None, 64 * 1024, FileOptions.Asynchronous);
                await using (output.ConfigureAwait(false))
                {
                    await reader.CopyToAsync(output, cancellationToken).ConfigureAwait(false);
                    return output.Length;
                }
            }
        }
    }
}
