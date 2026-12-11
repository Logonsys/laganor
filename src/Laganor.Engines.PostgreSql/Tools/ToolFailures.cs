using Laganor.Core.Engines;

namespace Laganor.Engines.PostgreSql.Tools;

public static class ToolFailures
{
    private static readonly (string Pattern, string Code)[] _patterns =
    [
        ("password authentication failed", PostgreSqlErrorCodes.AuthenticationFailed),
        ("no password supplied", PostgreSqlErrorCodes.AuthenticationFailed),
        ("fe_sendauth", PostgreSqlErrorCodes.AuthenticationFailed),
        ("authentication failed for user", PostgreSqlErrorCodes.AuthenticationFailed),
        ("no pg_hba.conf entry", PostgreSqlErrorCodes.ConnectionRejected),
        ("pg_hba.conf rejects connection", PostgreSqlErrorCodes.ConnectionRejected),
        ("server version mismatch", PostgreSqlErrorCodes.ToolVersionMismatch),
        ("unsupported version", PostgreSqlErrorCodes.ToolVersionMismatch),
        ("server does not support ssl", PostgreSqlErrorCodes.TlsFailed),
        ("ssl is not enabled on the server", PostgreSqlErrorCodes.TlsFailed),
        ("certificate verify failed", PostgreSqlErrorCodes.TlsFailed),
        ("root certificate file", PostgreSqlErrorCodes.TlsFailed),
        ("server certificate for", PostgreSqlErrorCodes.TlsFailed),
        ("ssl error", PostgreSqlErrorCodes.TlsFailed),
        ("ssl syscall error", PostgreSqlErrorCodes.TlsFailed),
        ("query would be affected by row-level security policy", PostgreSqlErrorCodes.RowLevelSecurity),
        ("could not obtain lock", PostgreSqlErrorCodes.LockTimeout),
        ("waiting for accesssharelock", PostgreSqlErrorCodes.LockTimeout),
        ("lock timeout", PostgreSqlErrorCodes.LockTimeout),
        ("conflict with recovery", PostgreSqlErrorCodes.StandbyConflict),
        ("no space left on device", PostgreSqlErrorCodes.StagingWriteFailed),
        ("could not write to output file", PostgreSqlErrorCodes.StagingWriteFailed),
        ("could not open output file", PostgreSqlErrorCodes.StagingWriteFailed),
        ("compression with", PostgreSqlErrorCodes.CompressionUnsupported),
        ("compression method", PostgreSqlErrorCodes.CompressionUnsupported),
        ("permission denied", PostgreSqlErrorCodes.PermissionDenied),
        ("must be superuser", PostgreSqlErrorCodes.PermissionDenied),
        ("must be owner", PostgreSqlErrorCodes.PermissionDenied),
        ("does not exist", PostgreSqlErrorCodes.DatabaseNotFound),
        ("could not translate host name", PostgreSqlErrorCodes.ConnectionFailed),
        ("could not connect to server", PostgreSqlErrorCodes.ConnectionFailed),
        ("connection refused", PostgreSqlErrorCodes.ConnectionFailed),
        ("timeout expired", PostgreSqlErrorCodes.ConnectionFailed),
        ("connection to server", PostgreSqlErrorCodes.ConnectionFailed),
        ("server closed the connection unexpectedly", PostgreSqlErrorCodes.ConnectionFailed),
        ("input file appears to be a text format dump", PostgreSqlErrorCodes.ArchiveUnreadable),
        ("input file does not appear to be a valid archive", PostgreSqlErrorCodes.ArchiveUnreadable),
        ("did not find magic string in file header", PostgreSqlErrorCodes.ArchiveUnreadable),
        ("could not read input file", PostgreSqlErrorCodes.ArchiveUnreadable),
        ("unexpected end of file", PostgreSqlErrorCodes.ArchiveUnreadable),
        ("could not uncompress data", PostgreSqlErrorCodes.ArchiveUnreadable),
        ("could not decompress data", PostgreSqlErrorCodes.ArchiveUnreadable),
    ];

    public static string Classify(IEnumerable<string> errorLines, string fallback = PostgreSqlErrorCodes.ToolFailed)
    {
        ArgumentNullException.ThrowIfNull(errorLines);
        var text = string.Join('\n', errorLines);
        foreach (var (pattern, code) in _patterns)
        {
            if (text.Contains(pattern, StringComparison.OrdinalIgnoreCase))
            {
                if (code == PostgreSqlErrorCodes.DatabaseNotFound && !text.Contains("database \"", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                return code;
            }
        }

        return fallback;
    }

    public static string Summarize(IReadOnlyList<string> errorLines, int maxLines = 10)
    {
        ArgumentNullException.ThrowIfNull(errorLines);
        var relevant = errorLines.Where(l => !string.IsNullOrWhiteSpace(l)).ToList();
        var errors = relevant.Where(IsErrorLine).ToList();
        var chosen = (errors.Count > 0 ? errors : relevant).TakeLast(maxLines);
        return string.Join(" | ", chosen.Select(l => l.Trim()));
    }

    public static bool IsErrorLine(string line)
        => line.Contains("error:", StringComparison.OrdinalIgnoreCase)
           || line.Contains("FATAL:", StringComparison.Ordinal)
           || line.Contains("ERROR:", StringComparison.Ordinal);

    public static EngineOperationException ToException(string tool, ToolResult result, string fallback = PostgreSqlErrorCodes.ToolFailed)
    {
        ArgumentNullException.ThrowIfNull(result);
        if (result.TimedOut)
        {
            return new EngineOperationException(PostgreSqlErrorCodes.ToolTimeout, $"{tool} did not finish within the configured time and was stopped.");
        }

        var code = Classify(result.ErrorLines, fallback);
        var summary = Summarize(result.ErrorLines);
        return new EngineOperationException(
            code,
            string.IsNullOrEmpty(summary)
                ? $"{tool} failed with exit code {result.ExitCode}."
                : $"{tool} failed with exit code {result.ExitCode}: {summary}");
    }
}
