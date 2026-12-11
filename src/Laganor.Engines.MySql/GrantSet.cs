using System.Text;
using System.Text.RegularExpressions;

namespace Laganor.Engines.MySql;

public static class Privileges
{
    public const string All = "ALL PRIVILEGES";
    public const string Select = "SELECT";
    public const string ShowView = "SHOW VIEW";
    public const string Trigger = "TRIGGER";
    public const string Event = "EVENT";
    public const string LockTables = "LOCK TABLES";
    public const string Process = "PROCESS";
    public const string Reload = "RELOAD";
    public const string ReplicationClient = "REPLICATION CLIENT";
    public const string BinlogMonitor = "BINLOG MONITOR";
    public const string Super = "SUPER";
    public const string ShowRoutine = "SHOW_ROUTINE";
    public const string ShowCreateRoutine = "SHOW CREATE ROUTINE";
    public const string FlushTables = "FLUSH_TABLES";
    public const string Create = "CREATE";
    public const string Drop = "DROP";
}

public sealed partial class GrantSet
{
    private readonly HashSet<string> _global = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<(string Pattern, HashSet<string> Privileges)> _schemas = [];
    private readonly HashSet<string> _tableLevelSchemas = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<(string Schema, string Table, HashSet<string> Privileges)> _tables = [];

    public IReadOnlyCollection<string> GlobalPrivileges => _global;

    public static GrantSet Parse(IEnumerable<string> statements)
    {
        ArgumentNullException.ThrowIfNull(statements);
        var set = new GrantSet();
        foreach (var statement in statements)
        {
            set.Add(statement);
        }

        return set;
    }

    public void Add(string statement)
    {
        ArgumentNullException.ThrowIfNull(statement);
        var match = GrantPattern().Match(statement.Trim());
        if (!match.Success)
        {
            return;
        }

        var privileges = SplitPrivileges(match.Groups["privs"].Value);
        if (match.Groups["routine"].Success)
        {
            return;
        }

        var schema = match.Groups["db"].Value;
        var table = match.Groups["obj"].Value;
        if (schema == "*")
        {
            _global.UnionWith(privileges);
            return;
        }

        var name = Unquote(schema);
        if (table != "*")
        {
            _tableLevelSchemas.Add(name);
            _tables.Add((name, Unquote(table), new HashSet<string>(privileges, StringComparer.OrdinalIgnoreCase)));
            return;
        }

        _schemas.Add((name, new HashSet<string>(privileges, StringComparer.OrdinalIgnoreCase)));
    }

    public bool HasGlobal(string privilege)
        => _global.Contains(privilege) || (_global.Contains(Privileges.All) && IsStatic(privilege));

    public bool Has(string privilege, string schema)
    {
        ArgumentNullException.ThrowIfNull(schema);
        if (HasGlobal(privilege))
        {
            return true;
        }

        return _schemas.Any(s => Matches(s.Pattern, schema)
                                 && (s.Privileges.Contains(privilege) || (s.Privileges.Contains(Privileges.All) && IsSchemaLevel(privilege))));
    }

    public bool HasTableLevelGrants(string schema) => _tableLevelSchemas.Contains(schema);

    public bool HasOnTable(string privilege, string schema, string table)
        => Has(privilege, schema)
           || _tables.Any(t => t.Schema.Equals(schema, StringComparison.OrdinalIgnoreCase)
                               && t.Table.Equals(table, StringComparison.OrdinalIgnoreCase)
                               && (t.Privileges.Contains(privilege) || t.Privileges.Contains(Privileges.All)));

    public static bool Matches(string pattern, string schema)
    {
        ArgumentNullException.ThrowIfNull(pattern);
        ArgumentNullException.ThrowIfNull(schema);
        var regex = new StringBuilder("^");
        for (var i = 0; i < pattern.Length; i++)
        {
            var ch = pattern[i];
            if (ch == '\\' && i + 1 < pattern.Length)
            {
                regex.Append(Regex.Escape(pattern[++i].ToString()));
            }
            else if (ch == '%')
            {
                regex.Append(".*");
            }
            else if (ch == '_')
            {
                regex.Append('.');
            }
            else
            {
                regex.Append(Regex.Escape(ch.ToString()));
            }
        }

        return Regex.IsMatch(schema, regex.Append('$').ToString(), RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Singleline);
    }

    private static bool IsStatic(string privilege)
        => !privilege.Contains('_', StringComparison.Ordinal);

    private static bool IsSchemaLevel(string privilege)
        => privilege is not (Privileges.Process or Privileges.Reload or Privileges.ReplicationClient or Privileges.BinlogMonitor or Privileges.Super)
           && IsStatic(privilege);

    private static List<string> SplitPrivileges(string text)
    {
        var parts = new List<string>();
        var depth = 0;
        var current = new StringBuilder();
        foreach (var ch in text)
        {
            if (ch == '(')
            {
                depth++;
            }
            else if (ch == ')')
            {
                depth--;
            }

            if (ch == ',' && depth == 0)
            {
                parts.Add(Normalize(current.ToString()));
                current.Clear();
                continue;
            }

            if (depth == 0 && ch != ')')
            {
                current.Append(ch);
            }
        }

        parts.Add(Normalize(current.ToString()));
        return [.. parts.Where(p => p.Length > 0)];
    }

    private static string Normalize(string privilege)
    {
        var trimmed = WhiteSpace().Replace(privilege.Trim(), " ").ToUpperInvariant();
        return trimmed == "ALL" ? Privileges.All : trimmed;
    }

    private static string Unquote(string identifier)
        => identifier.Length >= 2 && identifier[0] == '`' && identifier[^1] == '`'
            ? identifier[1..^1].Replace("``", "`", StringComparison.Ordinal)
            : identifier;

    [GeneratedRegex(@"^GRANT\s+(?<privs>.+?)\s+ON\s+(?:(?<routine>PROCEDURE|FUNCTION|PACKAGE BODY|PACKAGE)\s+|TABLE\s+)?(?<db>\*|`(?:[^`]|``)*`)\.(?<obj>\*|`(?:[^`]|``)*`)\s+TO\s", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex GrantPattern();

    [GeneratedRegex(@"\s+", RegexOptions.CultureInvariant)]
    private static partial Regex WhiteSpace();
}
