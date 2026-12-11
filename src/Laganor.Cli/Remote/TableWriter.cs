using System.Globalization;
using System.Text.Json.Nodes;

namespace Laganor.Cli.Remote;

internal static class TableWriter
{
    public static void Write(TextWriter writer, IReadOnlyList<string> headers, IReadOnlyList<string[]> rows)
    {
        var widths = headers.Select((h, i) => Math.Max(h.Length, rows.Count == 0 ? 0 : rows.Max(r => r[i].Length))).ToArray();
        writer.WriteLine(Line(headers, widths));
        foreach (var row in rows)
        {
            writer.WriteLine(Line(row, widths));
        }
    }

    public static string Cell(JsonNode? node) => node switch
    {
        null => "",
        JsonValue value when value.TryGetValue<string>(out var text) => text,
        JsonValue value when value.TryGetValue<bool>(out var flag) => flag ? "true" : "false",
        JsonValue value => value.ToJsonString(),
        JsonArray array => string.Join(", ", array.Select(Cell)),
        JsonObject obj when obj["name"] is not null => Cell(obj["name"]),
        JsonObject obj when obj["id"] is not null => Cell(obj["id"]),
        _ => node.ToJsonString(),
    };

    private static string Line(IReadOnlyList<string> cells, int[] widths)
        => string.Join("  ", cells.Select((c, i) => i == cells.Count - 1 ? c : c.PadRight(widths[i]))).TrimEnd();

    public static string Format(IFormattable value) => value.ToString(null, CultureInfo.InvariantCulture);
}
