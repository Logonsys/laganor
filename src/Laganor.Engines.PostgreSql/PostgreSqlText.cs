using System.Globalization;
using System.Resources;

namespace Laganor.Engines.PostgreSql;

public static class PostgreSqlText
{
    public const string FixSuffix = ".fix";

    private static readonly ResourceManager _resources = new("Laganor.Engines.PostgreSql.Resources.PostgreSqlText", typeof(PostgreSqlText).Assembly);

    public static string? Describe(string code, CultureInfo? culture = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(code);
        return _resources.GetString(code, culture ?? CultureInfo.CurrentUICulture);
    }

    public static string? Fix(string code, CultureInfo? culture = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(code);
        return _resources.GetString(code + FixSuffix, culture ?? CultureInfo.CurrentUICulture);
    }
}
