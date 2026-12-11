using Laganor.Core.Engines;

namespace Laganor.Engines.PostgreSql.Archive;

public sealed record GlobalsScript(int Roles, int Tablespaces, int Statements)
{
    public const string ClusterDumpMarker = "PostgreSQL database cluster dump";
    public const int HeaderLines = 20;

    private static readonly string[] _allowedMetaCommands = ["\\restrict", "\\unrestrict"];

    public static async Task<GlobalsScript> ReadAsync(string path, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var lines = new List<string>();
        using var reader = new StreamReader(path, System.Text.Encoding.UTF8, detectEncodingFromByteOrderMarks: false);
        while (await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false) is { } line)
        {
            lines.Add(line);
        }

        return Parse(lines);
    }

    public static GlobalsScript Parse(IReadOnlyList<string> lines)
    {
        ArgumentNullException.ThrowIfNull(lines);
        if (!lines.Take(HeaderLines).Any(l => l.Contains(ClusterDumpMarker, StringComparison.Ordinal)))
        {
            throw new EngineOperationException(
                PostgreSqlErrorCodes.ArchiveUnreadable,
                "The file is not a pg_dumpall globals script: its header is missing.");
        }

        int roles = 0, tablespaces = 0, statements = 0;
        foreach (var line in lines)
        {
            if (line.StartsWith('\\'))
            {
                var command = line.Split(' ', 2)[0];
                if (!_allowedMetaCommands.Contains(command, StringComparer.Ordinal))
                {
                    throw new EngineOperationException(
                        PostgreSqlErrorCodes.GlobalsScriptUnsafe,
                        $"The globals script contains the psql meta-command '{command}', which Laganor does not run.");
                }

                continue;
            }

            if (line.StartsWith("CREATE ROLE ", StringComparison.Ordinal))
            {
                roles++;
            }
            else if (line.StartsWith("CREATE TABLESPACE ", StringComparison.Ordinal))
            {
                tablespaces++;
            }

            if (line.EndsWith(';') && !line.StartsWith("--", StringComparison.Ordinal))
            {
                statements++;
            }
        }

        return new GlobalsScript(roles, tablespaces, statements);
    }
}
