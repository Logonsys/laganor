using System.Diagnostics.CodeAnalysis;
using System.Text.Json;

namespace Laganor.Core.Crypto;

internal static class StrictJson
{
    public static bool TryReadObject(
        JsonElement element,
        IReadOnlyCollection<string> requiredNames,
        [NotNullWhen(true)] out Dictionary<string, JsonElement>? properties)
    {
        properties = null;
        if (element.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        var found = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var property in element.EnumerateObject())
        {
            if (!requiredNames.Contains(property.Name, StringComparer.Ordinal) || !found.TryAdd(property.Name, property.Value))
            {
                return false;
            }
        }

        if (found.Count != requiredNames.Count)
        {
            return false;
        }

        properties = found;
        return true;
    }

    public static bool TryGetFirst(JsonElement element, string name, out JsonElement value)
    {
        value = default;
        if (element.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        foreach (var property in element.EnumerateObject())
        {
            if (string.Equals(property.Name, name, StringComparison.Ordinal))
            {
                value = property.Value;
                return true;
            }
        }

        return false;
    }

    public static bool TryGetString(JsonElement element, [NotNullWhen(true)] out string? value)
    {
        value = element.ValueKind == JsonValueKind.String ? element.GetString() : null;
        return value is not null;
    }

    public static bool TryGetInt32(JsonElement element, out int value)
    {
        value = 0;
        return element.ValueKind == JsonValueKind.Number && element.TryGetInt32(out value);
    }

    public static bool TryGetHex(JsonElement element, int length, [NotNullWhen(true)] out byte[]? value)
    {
        value = null;
        if (!TryGetString(element, out var text) || text.Length != length * 2)
        {
            return false;
        }

        foreach (var ch in text)
        {
            if (!char.IsAsciiHexDigit(ch))
            {
                return false;
            }
        }

        value = Convert.FromHexString(text);
        return true;
    }
}
