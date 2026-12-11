using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text.RegularExpressions;

namespace Laganor.Engines.PostgreSql.Tools;

public enum ClientToolSource
{
    Configured,
    WellKnown,
    Path,
}

public enum ClientTool
{
    PgDump,
    PgDumpAll,
    PgRestore,
    Psql,
    PgBaseBackup,
    PgReceiveWal,
    PgCtl,
    Postgres,
}

public sealed partial record ToolVersion(int Major, int Minor, string Text)
{
    public static bool TryParse(string? output, [NotNullWhen(true)] out ToolVersion? version)
    {
        version = null;
        if (string.IsNullOrWhiteSpace(output))
        {
            return false;
        }

        var match = VersionPattern().Match(output);
        if (!match.Success
            || !int.TryParse(match.Groups["major"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var major))
        {
            return false;
        }

        var minor = match.Groups["minor"].Success
                    && int.TryParse(match.Groups["minor"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var parsedMinor)
            ? parsedMinor
            : 0;
        version = new ToolVersion(major, minor, match.Groups["text"].Value);
        return true;
    }

    public static ToolVersion FromServerVersionNumber(int serverVersionNumber)
        => new(serverVersionNumber / 10000, serverVersionNumber % 10000, string.Create(
            CultureInfo.InvariantCulture, $"{serverVersionNumber / 10000}.{serverVersionNumber % 10000}"));

    public int Rank => (Major * 10000) + Math.Min(Minor, 9999);

    public override string ToString() => Text;

    [GeneratedRegex(@"\(PostgreSQL\)\s+(?<text>(?<major>\d+)(?:\.(?<minor>\d+))?[0-9A-Za-z.]*)", RegexOptions.CultureInvariant)]
    private static partial Regex VersionPattern();
}

public sealed record ClientToolSet(string Directory, ToolVersion Version, ClientToolSource Source)
{
    public static readonly IReadOnlyList<ClientTool> RequiredTools = [ClientTool.PgDump, ClientTool.PgDumpAll, ClientTool.PgRestore, ClientTool.Psql];

    public static readonly IReadOnlyList<ClientTool> PhysicalBackupTools = [ClientTool.PgBaseBackup, ClientTool.PgReceiveWal];

    public static readonly IReadOnlyList<ClientTool> ServerTools = [ClientTool.PgCtl, ClientTool.Postgres];

    public required IReadOnlyDictionary<ClientTool, string> Paths { get; init; }

    public string PathOf(ClientTool tool) => Paths[tool];

    public bool Has(ClientTool tool) => Paths.ContainsKey(tool);

    public bool HasAll(IEnumerable<ClientTool> tools) => tools.All(Has);

    public bool IsCompatibleWith(int serverMajor) => Version.Major >= serverMajor;

    public static string ExecutableName(ClientTool tool) => tool switch
    {
        ClientTool.PgDump => "pg_dump",
        ClientTool.PgDumpAll => "pg_dumpall",
        ClientTool.PgRestore => "pg_restore",
        ClientTool.PgBaseBackup => "pg_basebackup",
        ClientTool.PgReceiveWal => "pg_receivewal",
        ClientTool.PgCtl => "pg_ctl",
        ClientTool.Postgres => "postgres",
        _ => "psql",
    };
}

public sealed record ToolSelection(ClientToolSet? Selected, IReadOnlyList<ClientToolSet> Installed, int RequiredMajor)
{
    public bool Found => Selected is not null;

    public ClientToolSet? NewestInstalled => Installed.MaxBy(t => t.Version.Rank);
}
