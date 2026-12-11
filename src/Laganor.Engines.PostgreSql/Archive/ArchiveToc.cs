using System.Globalization;
using System.Text.RegularExpressions;

namespace Laganor.Engines.PostgreSql.Archive;

public sealed partial record ArchiveToc
{
    public string? Format { get; init; }

    public string? ArchiveVersion { get; init; }

    public string? Compression { get; init; }

    public string? DatabaseName { get; init; }

    public int? DeclaredEntries { get; init; }

    public int Entries { get; init; }

    public string? ServerVersion { get; init; }

    public string? DumpVersion { get; init; }

    public int? DatabaseEntryId { get; init; }

    public IReadOnlyList<string> Extensions { get; init; } = [];

    public int? DumpMajor => MajorOf(DumpVersion);

    public int? ServerMajor => MajorOf(ServerVersion);

    public int ObjectCount => DeclaredEntries ?? Entries;

    public static ArchiveToc Parse(IEnumerable<string> lines)
    {
        ArgumentNullException.ThrowIfNull(lines);

        string? format = null, archiveVersion = null, compression = null, database = null, server = null, dump = null;
        int? declared = null, databaseEntry = null;
        var entries = 0;
        var extensions = new List<string>();
        foreach (var raw in lines)
        {
            var line = raw.TrimEnd();
            if (line.StartsWith(';', StringComparison.Ordinal))
            {
                var header = HeaderPattern().Match(line);
                if (!header.Success)
                {
                    continue;
                }

                var value = header.Groups["value"].Value.Trim();
                switch (header.Groups["key"].Value.Trim())
                {
                    case "dbname":
                        database = value;
                        break;
                    case "TOC Entries":
                        declared = int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var count) ? count : null;
                        break;
                    case "Compression":
                        compression = value;
                        break;
                    case "Dump Version":
                        archiveVersion = value;
                        break;
                    case "Format":
                        format = value;
                        break;
                    case "Dumped from database version":
                        server = value;
                        break;
                    case "Dumped by pg_dump version":
                        dump = value;
                        break;
                }

                continue;
            }

            var entry = EntryPattern().Match(line);
            if (!entry.Success)
            {
                continue;
            }

            entries++;
            var description = entry.Groups["desc"].Value;
            if (description == "EXTENSION")
            {
                extensions.Add(entry.Groups["tag"].Value);
            }
            else if (description == "DATABASE" && databaseEntry is null)
            {
                databaseEntry = int.Parse(entry.Groups["id"].Value, NumberStyles.None, CultureInfo.InvariantCulture);
            }
        }

        return new ArchiveToc
        {
            Format = format,
            ArchiveVersion = archiveVersion,
            Compression = compression,
            DatabaseName = database,
            DeclaredEntries = declared,
            Entries = entries,
            ServerVersion = server,
            DumpVersion = dump,
            DatabaseEntryId = databaseEntry,
            Extensions = [.. extensions.Distinct(StringComparer.Ordinal)],
        };
    }

    public static int? MajorOf(string? version)
    {
        if (string.IsNullOrWhiteSpace(version))
        {
            return null;
        }

        var match = MajorPattern().Match(version);
        return match.Success && int.TryParse(match.Value, NumberStyles.None, CultureInfo.InvariantCulture, out var major) ? major : null;
    }

    [GeneratedRegex(@"^;\s+(?<key>[A-Za-z_ ]+?):\s*(?<value>.*)$", RegexOptions.CultureInvariant)]
    private static partial Regex HeaderPattern();

    [GeneratedRegex(@"^(?<id>\d+);\s+\d+\s+\d+\s+(?<desc>[A-Z][A-Z ]*?)\s+(?<schema>\S+)\s+(?<tag>\S+)", RegexOptions.CultureInvariant)]
    private static partial Regex EntryPattern();

    [GeneratedRegex(@"^\d+", RegexOptions.CultureInvariant)]
    private static partial Regex MajorPattern();
}
