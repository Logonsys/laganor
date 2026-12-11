using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Laganor.Server.Tests;

public sealed partial class OpenApiContractTests
{
    private static readonly Dictionary<Requirement, string[]> _policies = new()
    {
        [Requirement.Anonymous] = ["anonymous"],
        [Requirement.Viewer] = ["laganor.read"],
        [Requirement.Operator] = ["laganor.operate"],
        [Requirement.Administrator] = ["laganor.administer"],
        [Requirement.Session] = ["laganor.session"],
        [Requirement.AdministratorSession] = ["laganor.administer", "laganor.session"],
    };

    [Fact]
    public async Task EveryRouteIsDocumentedWithItsPolicyAndCoveredByTheAuthorizationMatrix()
    {
        await using var world = await ApiWorld.CreateAsync();
        var document = await world.Admin.JsonAsync("/api/v1/openapi.json");
        var paths = document.GetProperty("paths");
        var routes = world.Factory.Services.GetRequiredService<EndpointDataSource>().Endpoints
            .OfType<RouteEndpoint>()
            .Where(e => e.RoutePattern.RawText is { } raw && raw.StartsWith("/api/v1", StringComparison.Ordinal))
            .SelectMany(e => (e.Metadata.GetMetadata<HttpMethodMetadata>()?.HttpMethods ?? []).Select(m => (Method: m, Template: Normalize(e.RoutePattern.RawText!))))
            .ToList();

        Assert.True(routes.Count >= 90, routes.Count.ToString(System.Globalization.CultureInfo.InvariantCulture));
        foreach (var (method, template) in routes)
        {
            Assert.True(paths.TryGetProperty(template, out var item), $"{method} {template} is not in the OpenAPI document.");
            Assert.True(item.TryGetProperty(method.ToLowerInvariant(), out var operation), $"{method} {template} is not in the OpenAPI document.");
            Assert.True(operation.TryGetProperty("x-laganor-policies", out _), $"{method} {template} has no policy.");
            var covered = AuthorizationMatrixTests.Endpoints.Where(e => e.Method == method && Matches(template, e.Path)).ToList();
            Assert.True(covered.Count > 0, $"{method} {template} is not in the authorization matrix.");
            foreach (var (_, _, requirement) in covered)
            {
                var documented = operation.GetProperty("x-laganor-policies").EnumerateArray().Select(p => p.GetString()).ToList();
                if (requirement == Requirement.Viewer && documented.SequenceEqual(["authenticated"]))
                {
                    continue;
                }

                Assert.All(_policies[requirement], p => Assert.Contains(p, documented));
            }
        }

        var codes = document.GetProperty("x-laganor-error-codes").EnumerateArray().Select(c => c.GetString()).ToList();
        Assert.Contains("run.already-running", codes);
        Assert.Contains("catalog.copy-immutable", codes);
        Assert.Contains(document.GetProperty("x-laganor-error-families").EnumerateArray(), f => f.GetString()!.StartsWith("storage.*", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ResponsesMatchTheirDocumentedSchemas()
    {
        await using var world = await CatalogAndRestoreApiTests.BackedUpWorldAsync();
        var document = await world.Admin.JsonAsync("/api/v1/openapi.json");
        var artifact = (await world.Admin.JsonAsync("/api/v1/catalog/artifacts")).GetProperty("items")[0].GetProperty("id").GetString();
        var operation = (await world.Admin.JsonAsync("/api/v1/operations")).GetProperty("items")[0].GetProperty("id").GetString();
        var run = (await world.Admin.JsonAsync("/api/v1/runs")).GetProperty("items")[0].GetProperty("id").GetInt64();
        var checkedCount = 0;
        var properties = new List<string>();

        foreach (var (path, template) in new[]
                 {
                     ("/api/v1/engines", "/api/v1/engines"), ("/api/v1/storage-kinds", "/api/v1/storage-kinds"), ("/api/v1/settings", "/api/v1/settings"),
                     ("/api/v1/settings/schedule", "/api/v1/settings/schedule"), ("/api/v1/settings/security", "/api/v1/settings/security"),
                     ("/api/v1/sources", "/api/v1/sources"), ("/api/v1/sources/erp", "/api/v1/sources/{id}"), ("/api/v1/sources/erp/units", "/api/v1/sources/{id}/units"),
                     ("/api/v1/storage-targets", "/api/v1/storage-targets"), ("/api/v1/storage-targets/vault", "/api/v1/storage-targets/{id}"),
                     ("/api/v1/operations", "/api/v1/operations"), ($"/api/v1/operations/{operation}", "/api/v1/operations/{id}"),
                     ("/api/v1/runs", "/api/v1/runs"), ($"/api/v1/runs/{run}", "/api/v1/runs/{id}"),
                     ("/api/v1/catalog/artifacts", "/api/v1/catalog/artifacts"), ($"/api/v1/catalog/artifacts/{artifact}", "/api/v1/catalog/artifacts/{id}"),
                     ("/api/v1/keys", "/api/v1/keys"), ("/api/v1/audit", "/api/v1/audit"), ("/api/v1/audit/verification", "/api/v1/audit/verification"),
                     ("/api/v1/overview", "/api/v1/overview"),
                     ("/api/v1/sources/erp/protection", "/api/v1/sources/{id}/protection"), ("/api/v1/sources/erp/backups", "/api/v1/sources/{id}/backups"),
                     ("/api/v1/sources/erp/checks", "/api/v1/sources/{id}/checks"), ($"/api/v1/sources/erp/runs/{run}", "/api/v1/sources/{id}/runs/{runId}"),
                     ("/api/v1/system/info", "/api/v1/system/info"), ("/api/v1/auth/me", "/api/v1/auth/me"), ("/api/v1/setup", "/api/v1/setup"),
                     ("/api/v1/users", "/api/v1/users"), ("/api/v1/sessions", "/api/v1/sessions"), ("/api/v1/tokens", "/api/v1/tokens"),
                 })
        {
            using var response = await world.Admin.GetAsync(path);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var schema = ResponseSchema(document, template, "get", "200");
            Check(document, await response.Body(), schema, path, properties);
            checkedCount++;
        }

        foreach (var (path, template, body) in new (string, string, object?)[]
                 {
                     ("/api/v1/storage-targets/validate", "/api/v1/storage-targets/validate", new { name = "x", kind = "memory", settings = new { } }),
                     ("/api/v1/sources/erp/test-connection", "/api/v1/sources/{id}/test-connection", null),
                 })
        {
            using var response = await world.Admin.PostAsync(path, body);
            Check(document, await response.Body(), ResponseSchema(document, template, "post", "200"), path, properties);
            checkedCount++;
        }

        using (var accepted = await world.Admin.PostAsync("/api/v1/sources/erp/preflight"))
        {
            Assert.Equal(HttpStatusCode.Accepted, accepted.StatusCode);
            Check(document, await accepted.Body(), ResponseSchema(document, "/api/v1/sources/{id}/preflight", "post", "202"), "preflight", properties);
        }

        using (var problem = await world.Admin.GetAsync("/api/v1/sources/missing"))
        {
            Check(document, await problem.Body(), ResponseSchema(document, "/api/v1/sources/{id}", "get", "404"), "problem", properties);
        }

        using (var validation = await world.Admin.PostAsync("/api/v1/sources", new { name = "x" }))
        {
            Check(document, await validation.Body(), ResponseSchema(document, "/api/v1/sources", "post", "400"), "validation", properties);
        }

        Assert.True(checkedCount >= 22);
        Assert.True(properties.Count > 300, properties.Count.ToString(System.Globalization.CultureInfo.InvariantCulture));
        Assert.Contains("validation.errors", properties);
        Assert.Contains("/api/v1/overview.sources[].backupKinds[].lastSuccessRunId", properties);
        Assert.Contains("/api/v1/system/info.hostName", properties);
        Assert.Contains("/api/v1/auth/me.csrfToken", properties);
        Assert.Contains("/api/v1/users.items[].userName", properties);
    }

    private static string Normalize(string template) => ConstraintPattern().Replace(template, "{$1}").TrimEnd('/');

    private static bool Matches(string template, string path)
        => Regex.IsMatch(path.Split('?')[0], "^" + ParameterPattern().Replace(Regex.Escape(template).Replace("\\{", "{", StringComparison.Ordinal), "[^/]+") + "$");

    private static JsonElement ResponseSchema(JsonElement document, string template, string method, string status)
    {
        var responses = document.GetProperty("paths").GetProperty(template).GetProperty(method).GetProperty("responses");
        Assert.True(responses.TryGetProperty(status, out var response), $"{method} {template} documents no {status} response.");
        var content = response.GetProperty("content");
        var media = content.EnumerateObject().First();
        return media.Value.GetProperty("schema");
    }

    private static void Check(JsonElement document, JsonElement value, JsonElement schema, string path, List<string> seen)
    {
        schema = Resolve(document, schema);
        if (schema.TryGetProperty("oneOf", out var oneOf) || schema.TryGetProperty("anyOf", out oneOf))
        {
            var candidates = oneOf.EnumerateArray().Select(s => Resolve(document, s)).Where(s => !IsNullType(s)).ToList();
            if (candidates.Count == 1)
            {
                Check(document, value, candidates[0], path, seen);
            }

            return;
        }

        switch (value.ValueKind)
        {
            case JsonValueKind.Object when schema.TryGetProperty("properties", out var properties):
                foreach (var property in value.EnumerateObject())
                {
                    Assert.True(properties.TryGetProperty(property.Name, out var propertySchema), $"{path}: '{property.Name}' is not in the documented schema.");
                    seen.Add(path + "." + property.Name);
                    Check(document, property.Value, propertySchema, path + "." + property.Name, seen);
                }

                break;
            case JsonValueKind.Object when schema.TryGetProperty("additionalProperties", out var additional) && additional.ValueKind == JsonValueKind.Object:
                foreach (var property in value.EnumerateObject())
                {
                    Check(document, property.Value, additional, path + "." + property.Name, seen);
                }

                break;
            case JsonValueKind.Array when schema.TryGetProperty("items", out var items):
                foreach (var item in value.EnumerateArray().Take(5))
                {
                    Check(document, item, items, path + "[]", seen);
                }

                break;
        }
    }

    private static bool IsNullType(JsonElement schema)
        => schema.TryGetProperty("type", out var type) && type.ValueKind == JsonValueKind.String && type.GetString() == "null";

    private static JsonElement Resolve(JsonElement document, JsonElement schema)
    {
        while (schema.ValueKind == JsonValueKind.Object && schema.TryGetProperty("$ref", out var reference))
        {
            var name = reference.GetString()!.Split('/')[^1];
            schema = document.GetProperty("components").GetProperty("schemas").GetProperty(name);
        }

        return schema;
    }

    [GeneratedRegex(@"\{([a-zA-Z]+)(:[a-z]+)?\}")]
    private static partial Regex ConstraintPattern();

    [GeneratedRegex(@"\{[a-zA-Z]+\}")]
    private static partial Regex ParameterPattern();
}
