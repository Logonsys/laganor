using System.Text.Json.Nodes;

namespace Laganor.Cli.Remote;

internal sealed record ApiParameter(string Name, string In, bool Required, JsonObject? Schema);

internal sealed record ApiOperation(
    string Id,
    HttpMethod Method,
    string Path,
    IReadOnlyList<ApiParameter> PathParameters,
    IReadOnlyList<ApiParameter> QueryParameters,
    JsonObject? BodySchema,
    bool BodyRequired)
{
    public bool HasBody => BodySchema is not null;
}

internal sealed class OpenApiCatalog
{
    public const string ResourceName = "Laganor.Cli.openapi.json";

    private static readonly Lazy<OpenApiCatalog> _embedded = new(Load);

    private readonly JsonObject _schemas;
    private readonly Dictionary<string, ApiOperation> _operations;

    private OpenApiCatalog(JsonObject document)
    {
        _schemas = document["components"]?["schemas"] as JsonObject ?? [];
        _operations = new Dictionary<string, ApiOperation>(StringComparer.Ordinal);
        foreach (var (path, item) in document["paths"] as JsonObject ?? [])
        {
            foreach (var (method, value) in item as JsonObject ?? [])
            {
                if (value is not JsonObject operation || (string?)operation["operationId"] is not { } id)
                {
                    continue;
                }

                var parameters = (operation["parameters"] as JsonArray ?? [])
                    .OfType<JsonObject>()
                    .Select(p => new ApiParameter((string)p["name"]!, (string)p["in"]!, (bool?)p["required"] ?? false, Resolve(p["schema"] as JsonObject)))
                    .ToList();
                var body = operation["requestBody"] as JsonObject;
                _operations[id] = new ApiOperation(
                    id,
                    HttpMethod.Parse(method.ToUpperInvariant()),
                    path,
                    parameters.Where(p => p.In == "path").ToList(),
                    parameters.Where(p => p.In == "query").ToList(),
                    body is null ? null : Resolve(body["content"]?["application/json"]?["schema"] as JsonObject) ?? [],
                    (bool?)body?["required"] ?? false);
            }
        }
    }

    public static OpenApiCatalog Embedded => _embedded.Value;

    public IReadOnlyCollection<ApiOperation> Operations => _operations.Values;

    public ApiOperation? Find(string operationId) => _operations.GetValueOrDefault(operationId);

    public JsonObject? Resolve(JsonObject? schema)
    {
        var depth = 0;
        while (schema?["$ref"] is JsonValue reference && depth++ < 16)
        {
            var name = ((string)reference!).Split('/')[^1];
            schema = _schemas[name] as JsonObject;
        }

        return schema;
    }

    public JsonObject? Property(JsonObject? schema, string name)
    {
        foreach (var variant in Variants(schema))
        {
            if (variant["properties"] is JsonObject properties && properties[name] is JsonObject property)
            {
                return property;
            }

            if (variant["additionalProperties"] is JsonObject additional)
            {
                return additional;
            }
        }

        return null;
    }

    public IReadOnlyList<JsonObject> Variants(JsonObject? schema)
    {
        var resolved = Resolve(schema);
        if (resolved is null)
        {
            return [];
        }

        var variants = resolved["oneOf"] as JsonArray ?? resolved["anyOf"] as JsonArray;
        return variants is null ? [resolved] : [.. variants.OfType<JsonObject>().SelectMany(Variants)];
    }

    public IReadOnlyList<string> PropertyNames(JsonObject? schema)
        => [.. Variants(schema).SelectMany(v => v["properties"] is JsonObject properties ? properties.Select(p => p.Key) : []).Distinct(StringComparer.Ordinal)];

    public IReadOnlySet<string> Types(JsonObject? schema)
    {
        var types = new HashSet<string>(StringComparer.Ordinal);
        foreach (var variant in Variants(schema))
        {
            switch (variant["type"])
            {
                case JsonValue single:
                    types.Add((string)single!);
                    break;
                case JsonArray many:
                    foreach (var type in many)
                    {
                        types.Add((string)type!);
                    }

                    break;
            }

            if (variant["enum"] is not null)
            {
                types.Add("string");
            }

            if (variant["properties"] is not null)
            {
                types.Add("object");
            }
        }

        return types;
    }

    private static OpenApiCatalog Load()
    {
        using var stream = typeof(OpenApiCatalog).Assembly.GetManifestResourceStream(ResourceName)
            ?? throw new InvalidOperationException("The embedded API description is missing.");
        return new OpenApiCatalog(JsonNode.Parse(stream) as JsonObject ?? throw new InvalidOperationException("The embedded API description is not an object."));
    }
}
