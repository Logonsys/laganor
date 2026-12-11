using System.Globalization;

namespace Laganor.Core.Engines;

public static class EngineSettingValues
{
    public static string? GetString(IReadOnlyDictionary<string, string>? settings, string key)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        if (settings is null)
        {
            return null;
        }

        if (settings.TryGetValue(key, out var exact))
        {
            return Normalize(exact);
        }

        foreach (var (name, value) in settings)
        {
            if (string.Equals(name, key, StringComparison.OrdinalIgnoreCase))
            {
                return Normalize(value);
            }
        }

        return null;
    }

    public static bool GetBoolean(IReadOnlyDictionary<string, string>? settings, string key, bool defaultValue)
    {
        var raw = GetString(settings, key);
        if (raw is null)
        {
            return defaultValue;
        }

        return bool.TryParse(raw, out var value)
            ? value
            : throw Invalid(key, raw, "true or false");
    }

    public static int GetInt32(IReadOnlyDictionary<string, string>? settings, string key, int defaultValue, int minimum, int maximum)
    {
        var raw = GetString(settings, key);
        if (raw is null)
        {
            return defaultValue;
        }

        return int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) && value >= minimum && value <= maximum
            ? value
            : throw Invalid(key, raw, $"a whole number from {minimum} to {maximum}");
    }

    public static string Format(bool value) => value ? "true" : "false";

    public static string Format(int value) => value.ToString(CultureInfo.InvariantCulture);

    private static string? Normalize(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static EngineOperationException Invalid(string key, string raw, string expected)
        => new(EngineErrorCodes.InvalidSetting, $"Engine setting '{key}' has the value '{raw}', but {expected} is required.");
}
