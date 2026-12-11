using System.Text;
using System.Text.RegularExpressions;

namespace Laganor.Engines.PostgreSql.Archive;

public sealed partial record DatabaseDefinition
{
    public static readonly IReadOnlyList<string> AllowedOptions =
    [
        "ENCODING", "LOCALE_PROVIDER", "LOCALE", "LC_COLLATE", "LC_CTYPE", "ICU_LOCALE", "ICU_RULES", "BUILTIN_LOCALE",
    ];

    public IReadOnlyList<KeyValuePair<string, string>> Options { get; init; } = [];

    public string? Owner { get; init; }

    public string? Encoding => Options.FirstOrDefault(o => o.Key == "ENCODING").Value is { } value ? Unquote(value) : null;

    public static DatabaseDefinition Parse(IEnumerable<string> scriptLines)
    {
        ArgumentNullException.ThrowIfNull(scriptLines);

        List<KeyValuePair<string, string>>? options = null;
        string? owner = null;
        foreach (var raw in scriptLines)
        {
            var line = raw.Trim();
            if (options is null && line.StartsWith("CREATE DATABASE ", StringComparison.Ordinal))
            {
                options = ParseCreate(line["CREATE DATABASE ".Length..]);
            }
            else if (owner is null && line.StartsWith("ALTER DATABASE ", StringComparison.Ordinal))
            {
                owner = ParseOwner(line["ALTER DATABASE ".Length..]);
            }
        }

        if (options is null)
        {
            throw new FormatException("The archive does not contain a CREATE DATABASE statement.");
        }

        return new DatabaseDefinition { Options = options, Owner = owner };
    }

    public static int SinceMajor(string option) => option switch
    {
        "LOCALE_PROVIDER" or "ICU_LOCALE" => 15,
        "ICU_RULES" => 16,
        "BUILTIN_LOCALE" => 17,
        _ => 0,
    };

    public string? LocaleProvider => Options.FirstOrDefault(o => o.Key == "LOCALE_PROVIDER").Value;

    public string CreateStatement(string newDatabaseName, string? owner, int targetMajor = int.MaxValue)
    {
        var unsupported = Options.Where(o => SinceMajor(o.Key) > targetMajor).ToList();
        if (unsupported.Any(o => o.Key != "LOCALE_PROVIDER" || !string.Equals(o.Value, "libc", StringComparison.OrdinalIgnoreCase)))
        {
            throw new NotSupportedException(
                $"The database uses locale options ({string.Join(", ", unsupported.Select(o => $"{o.Key} = {o.Value}"))}) that PostgreSQL {targetMajor} does not support.");
        }

        var builder = new StringBuilder("CREATE DATABASE ").Append(PostgreSqlStatements.QuoteIdentifier(newDatabaseName));
        builder.Append(" WITH TEMPLATE = template0");
        if (owner is not null)
        {
            builder.Append(" OWNER = ").Append(PostgreSqlStatements.QuoteIdentifier(owner));
        }

        foreach (var (key, value) in Options.Where(o => SinceMajor(o.Key) <= targetMajor))
        {
            builder.Append(' ').Append(key).Append(" = ").Append(value);
        }

        return builder.ToString();
    }

    private static List<KeyValuePair<string, string>> ParseCreate(string rest)
    {
        var afterName = SkipIdentifier(rest);
        var tail = rest[afterName..].TrimStart();
        if (!tail.StartsWith("WITH ", StringComparison.Ordinal))
        {
            return [];
        }

        tail = tail["WITH ".Length..].TrimEnd().TrimEnd(';');
        var options = new List<KeyValuePair<string, string>>();
        var position = 0;
        while (position < tail.Length)
        {
            var match = OptionPattern().Match(tail, position);
            if (!match.Success || match.Index != position)
            {
                throw new FormatException("The CREATE DATABASE statement in the archive has an unexpected shape.");
            }

            var key = match.Groups["key"].Value;
            var value = match.Groups["value"].Value;
            if (AllowedOptions.Contains(key, StringComparer.Ordinal))
            {
                options.Add(new KeyValuePair<string, string>(key, value));
            }
            else if (key != "TEMPLATE")
            {
                throw new FormatException($"The CREATE DATABASE statement in the archive has the unexpected option '{key}'.");
            }

            position = match.Index + match.Length;
        }

        return options;
    }

    private static string? ParseOwner(string rest)
    {
        var afterName = SkipIdentifier(rest);
        var tail = rest[afterName..].Trim();
        const string ownerTo = "OWNER TO ";
        if (!tail.StartsWith(ownerTo, StringComparison.Ordinal))
        {
            return null;
        }

        var identifier = tail[ownerTo.Length..].TrimEnd().TrimEnd(';').Trim();
        return PostgreSqlStatements.UnquoteIdentifier(identifier);
    }

    private static int SkipIdentifier(string text)
    {
        if (text.StartsWith('"'))
        {
            for (var i = 1; i < text.Length; i++)
            {
                if (text[i] != '"')
                {
                    continue;
                }

                if (i + 1 < text.Length && text[i + 1] == '"')
                {
                    i++;
                    continue;
                }

                return i + 1;
            }

            throw new FormatException("The archive contains an unterminated quoted identifier.");
        }

        var space = text.IndexOf(' ', StringComparison.Ordinal);
        return space < 0 ? text.Length : space;
    }

    private static string Unquote(string value)
        => value.Length >= 2 && value[0] == '\'' && value[^1] == '\''
            ? value[1..^1].Replace("''", "'", StringComparison.Ordinal)
            : value;

    [GeneratedRegex(@"\G\s*(?<key>[A-Z_]+)\s*=\s*(?<value>'(?:[^']|'')*'|[A-Za-z0-9_]+)", RegexOptions.CultureInvariant)]
    private static partial Regex OptionPattern();
}
