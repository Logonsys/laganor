using System.Globalization;
using System.Resources;
using Laganor.Core.Diagnostics;

namespace Laganor.Engines.MySql;

public static class MySqlText
{
    public const string FixSuffix = ".fix";

    private static readonly ResourceManager _resources = new("Laganor.Engines.MySql.Resources.MySqlText", typeof(MySqlText).Assembly);

    public static string? Describe(string code, CultureInfo? culture = null)
        => _resources.GetString(KeyOf(code), culture ?? CultureInfo.CurrentUICulture);

    public static string? Fix(string code, CultureInfo? culture = null)
        => _resources.GetString(KeyOf(code) + FixSuffix, culture ?? CultureInfo.CurrentUICulture);

    public static string KeyOf(string code)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(code);
        if (!DiagnosticCode.IsValid(code))
        {
            return code;
        }

        var space = DiagnosticCode.NamespaceOf(code);
        return space is MySqlEngine.EngineId or MariaDbEngine.EngineId ? code[(space.Length + 1)..] : code;
    }
}
