using System.Globalization;
using System.Text.RegularExpressions;
using Laganor.Core.Diagnostics;
using Laganor.Engines.MySql;
using Laganor.Engines.PostgreSql;

namespace Laganor.Server.Api;

public static partial class CheckText
{
    public const string CheckPrefix = "check.";
    public const string DetailSuffix = ".detail";
    public const string EnginePlaceholder = "engine";
    public const string SingularSuffix = ".one";
    public const string UnitSeparator = "\u00A0";

    private static readonly string[] _units = ["B", "KiB", "MiB", "GiB", "TiB", "PiB"];
    private static readonly string[] _countArguments = ["databaseCount", "concurrentBackups", "parts", "maxParts"];

    public static string Name(string kind, string? engineId, string engineDisplayName, CultureInfo? culture = null)
    {
        ArgumentNullException.ThrowIfNull(kind);
        var key = CheckPrefix + kind;
        var space = DiagnosticCode.IsValid(kind) ? DiagnosticCode.NamespaceOf(kind) : null;
        var engineName = space switch
        {
            PostgreSqlEngine.EngineId => PostgreSqlText.Describe(key, culture),
            MySqlEngine.EngineId or MariaDbEngine.EngineId => MySqlText.Describe(CheckPrefix + MySqlText.KeyOf(kind), culture),
            _ => null,
        };
        var template = engineName ?? ApiText.Find(key, culture) ?? kind;
        return Fill(template, new Dictionary<string, string> { [EnginePlaceholder] = engineDisplayName }, culture) ?? template;
    }

    public static string Detail(string finding, string? engineId, IReadOnlyDictionary<string, string>? arguments, string engineDisplayName, CultureInfo? culture = null)
    {
        ArgumentNullException.ThrowIfNull(finding);
        var key = finding + DetailSuffix;
        var singular = IsSingular(arguments) ? key + SingularSuffix : null;
        var template = (singular is null ? null : EngineText(singular, engineId, culture) ?? ApiText.Find(singular, culture))
                       ?? EngineText(key, engineId, culture)
                       ?? ApiText.Find(key, culture);
        var values = new Dictionary<string, string>(StringComparer.Ordinal) { [EnginePlaceholder] = engineDisplayName };
        foreach (var (name, value) in arguments ?? new Dictionary<string, string>())
        {
            values[name] = name.EndsWith("Bytes", StringComparison.Ordinal) && long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var bytes)
                ? Bytes(bytes, culture ?? CultureInfo.CurrentUICulture)
                : value;
        }

        return (template is null ? null : Fill(template, values, culture))
               ?? Fill(DiagnosticText.Message(finding, engineId, culture), values, culture)
               ?? DiagnosticText.Message(finding, engineId, culture);
    }

    public static string? Fill(string template, IReadOnlyDictionary<string, string> values, CultureInfo? culture = null)
    {
        ArgumentNullException.ThrowIfNull(template);
        ArgumentNullException.ThrowIfNull(values);
        var missing = false;
        var text = Placeholder().Replace(template, match =>
        {
            var name = match.Groups[1].Value;
            if (values.TryGetValue(name, out var value))
            {
                return value;
            }

            missing = true;
            return match.Value;
        });
        return missing ? null : text;
    }

    public static string Bytes(long value, CultureInfo culture)
    {
        ArgumentNullException.ThrowIfNull(culture);
        double size = Math.Max(0, value);
        var unit = 0;
        while (size >= 1024 && unit < _units.Length - 1)
        {
            size /= 1024;
            unit++;
        }

        return size.ToString(unit == 0 ? "0" : "0.#", culture) + UnitSeparator + _units[unit];
    }

    private static bool IsSingular(IReadOnlyDictionary<string, string>? arguments)
    {
        if (arguments is null)
        {
            return false;
        }

        foreach (var name in _countArguments)
        {
            if (arguments.TryGetValue(name, out var value))
            {
                return value == "1";
            }
        }

        return false;
    }

    private static string? EngineText(string key, string? engineId, CultureInfo? culture)
    {
        var space = DiagnosticCode.IsValid(StripPrefix(key)) ? DiagnosticCode.NamespaceOf(StripPrefix(key)) : null;
        var engine = space is DiagnosticCode.CoreNamespace ? engineId : space;
        return engine switch
        {
            PostgreSqlEngine.EngineId => PostgreSqlText.Describe(key, culture),
            MySqlEngine.EngineId or MariaDbEngine.EngineId => MySqlText.Describe(key, culture),
            _ => null,
        };
    }

    private static string StripPrefix(string key)
    {
        var withoutCheck = key.StartsWith(CheckPrefix, StringComparison.Ordinal) ? key[CheckPrefix.Length..] : key;
        var withoutSingular = withoutCheck.EndsWith(DetailSuffix + SingularSuffix, StringComparison.Ordinal) ? withoutCheck[..^SingularSuffix.Length] : withoutCheck;
        return withoutSingular.EndsWith(DetailSuffix, StringComparison.Ordinal) ? withoutSingular[..^DetailSuffix.Length] : withoutSingular;
    }

    [GeneratedRegex(@"\{([A-Za-z][A-Za-z0-9_.]*)\}", RegexOptions.CultureInvariant)]
    private static partial Regex Placeholder();
}
