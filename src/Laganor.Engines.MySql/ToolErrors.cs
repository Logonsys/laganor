using System.Globalization;
using System.Text.RegularExpressions;

namespace Laganor.Engines.MySql;

public static partial class ToolErrors
{
    public const int MaxReportedLines = 20;

    private static readonly (string Name, int[] Numbers, string[] Markers)[] _rules =
    [
        (MySqlErrorNames.AuthenticationFailed, [1045], ["(using password"]),
        (MySqlErrorNames.TlsFailed, [2026], ["SSL connection error", "TLS/SSL error", "SSL is required", "SSL error"]),
        (MySqlErrorNames.ServerUnreachable, [2002, 2003, 2005], ["Can't connect", "Unknown MySQL server host", "Unknown server host"]),
        (MySqlErrorNames.SchemaNotFound, [1049], ["Unknown database"]),
        (MySqlErrorNames.LockNotPermitted, [], ["FLUSH TABLES WITH READ LOCK", "RELOAD or FLUSH_TABLES", "Couldn't execute 'FLUSH"]),
        (MySqlErrorNames.PrivilegeMissing, [1044, 1142, 1143, 1227, 1370], ["command denied", "Access denied", "insufficient privileges"]),
        (MySqlErrorNames.PacketTooLarge, [1153], ["max_allowed_packet", "packet bigger than"]),
        (MySqlErrorNames.ConnectionLost, [2013, 2006], ["Lost connection", "server has gone away"]),
    ];

    public static string Classify(IReadOnlyList<string> errorLines)
    {
        ArgumentNullException.ThrowIfNull(errorLines);
        var numbers = errorLines
            .SelectMany(line => ErrorNumber().Matches(line))
            .Select(m => int.Parse(m.Groups["n"].Value, CultureInfo.InvariantCulture))
            .ToHashSet();
        foreach (var (name, codes, markers) in _rules)
        {
            if (codes.Any(numbers.Contains)
                || errorLines.Any(line => markers.Any(marker => line.Contains(marker, StringComparison.OrdinalIgnoreCase))))
            {
                return name;
            }
        }

        return MySqlErrorNames.ToolFailed;
    }

    public static IReadOnlyList<int> ErrorNumbers(IReadOnlyList<string> errorLines)
    {
        ArgumentNullException.ThrowIfNull(errorLines);
        return [.. errorLines
            .SelectMany(line => ErrorNumber().Matches(line))
            .Select(m => int.Parse(m.Groups["n"].Value, CultureInfo.InvariantCulture))
            .Distinct()];
    }

    public static string Describe(string toolPath, ToolRunResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        var tool = Path.GetFileName(toolPath);
        var lines = result.ErrorLines.Where(l => !IsNoise(l)).Take(MaxReportedLines).ToList();
        var text = lines.Count == 0 ? "no error output" : string.Join(" | ", lines);
        return string.Create(CultureInfo.InvariantCulture, $"{tool} exited with code {result.ExitCode}: {text}");
    }

    public static IReadOnlyList<string> Warnings(IReadOnlyList<string> errorLines)
    {
        ArgumentNullException.ThrowIfNull(errorLines);
        return [.. errorLines.Where(l => !IsNoise(l))];
    }

    public static bool IsNoise(string line)
        => line.Contains("Unknown OS character set", StringComparison.OrdinalIgnoreCase)
           || line.Contains("Switching to the default character set", StringComparison.OrdinalIgnoreCase)
           || line.Contains("Using a password on the command line", StringComparison.OrdinalIgnoreCase)
           || line.Contains("[Warning] unknown variable 'loose-", StringComparison.OrdinalIgnoreCase);

    [GeneratedRegex(@"(?:ERROR\s+|error:\s*|Got error:\s*|\()(?<n>[12]\d{3})\b", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex ErrorNumber();
}
