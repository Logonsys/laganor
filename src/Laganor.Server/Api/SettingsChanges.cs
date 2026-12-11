using System.Text.Json;
using System.Text.Json.Nodes;

namespace Laganor.Server.Api;

public static class SettingsChanges
{
    public static JsonObject Describe<T>(T before, T after)
    {
        var old = JsonSerializer.SerializeToNode(before, ApiJson.Options) as JsonObject ?? [];
        var current = JsonSerializer.SerializeToNode(after, ApiJson.Options) as JsonObject ?? [];
        var result = new JsonObject();
        foreach (var name in old.Select(p => p.Key).Union(current.Select(p => p.Key), StringComparer.Ordinal).Order(StringComparer.Ordinal))
        {
            var from = old[name];
            var to = current[name];
            if (JsonNode.DeepEquals(from, to))
            {
                continue;
            }

            result[name] = from is JsonValue or null && to is JsonValue or null
                ? new JsonObject { ["from"] = from?.DeepClone(), ["to"] = to?.DeepClone() }
                : new JsonObject { ["changed"] = true };
        }

        return result;
    }
}
