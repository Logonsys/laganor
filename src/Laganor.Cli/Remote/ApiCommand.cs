using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Laganor.Cli.Remote;

internal static class ApiCommand
{
    public const string BodyOption = "--body";
    public const string SetOption = "--set";
    public const string SecretOption = "--secret";
    public const string IfMatchOption = "--if-match";
    public const string JsonFlag = "--json";
    public const string WaitFlag = "--wait";
    public const string OutputFileOption = "--output-file";
    public const string ForceFlag = "--force";

    private static readonly JsonSerializerOptions _pretty = new() { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private static readonly string[] _secretNames =
    [
        "password", "newpassword", "currentpassword", "passphrase", "token", "setuptoken", "code", "recoverycode", "secret",
        "secretaccesskey", "clientsecret", "privatekey", "privatekeypassphrase", "accountkey", "sastoken", "connectionstring",
        "apikey", "secretid", "serviceaccountkey",
    ];

    public static bool IsSecretPath(string path)
    {
        var segments = path.Split('.', StringSplitOptions.RemoveEmptyEntries);
        return segments.Any(s => s.Equals("secrets", StringComparison.OrdinalIgnoreCase))
            || segments.Any(s => _secretNames.Contains(s.ToLowerInvariant(), StringComparer.Ordinal));
    }

    public static async Task<int> RunAsync(CliOperation command, IReadOnlyList<string> arguments, CliContext context, CancellationToken cancellationToken)
    {
        var catalog = OpenApiCatalog.Embedded;
        var operation = catalog.Find(command.OperationId) ?? throw new InvalidOperationException($"The API operation {command.OperationId} is not described.");
        var positional = arguments.TakeWhile(a => !a.StartsWith(OptionParser.OptionPrefix, StringComparison.Ordinal)).ToList();
        if (positional.Count != operation.PathParameters.Count)
        {
            throw OptionParser.Usage(TextKeys.ErrorArguments, string.Join(" ", operation.PathParameters.Select(p => "<" + CliOperations.ArgumentName(operation.Path, p.Name) + ">")));
        }

        var queryOptions = operation.QueryParameters.Select(p => OptionParser.OptionPrefix + Kebab(p.Name)).ToList();
        var valueOptions = new List<string>(queryOptions) { RemoteContext.ProfileOption, IfMatchOption, OutputFileOption };
        var flags = new List<string> { JsonFlag, WaitFlag, ForceFlag };
        if (operation.HasBody)
        {
            valueOptions.Add(BodyOption);
        }

        var options = ParseWithRepeats(arguments.Skip(positional.Count).ToList(), positional.Count + 3, valueOptions, flags, operation.HasBody, out var sets, out var secrets);

        var path = operation.Path;
        for (var i = 0; i < operation.PathParameters.Count; i++)
        {
            path = path.Replace("{" + operation.PathParameters[i].Name + "}", Uri.EscapeDataString(positional[i]), StringComparison.Ordinal);
        }

        var query = operation.QueryParameters
            .Where(p => options.Value(OptionParser.OptionPrefix + Kebab(p.Name)) is not null)
            .Select(p => Uri.EscapeDataString(p.Name) + "=" + Uri.EscapeDataString(options.Value(OptionParser.OptionPrefix + Kebab(p.Name))!))
            .ToList();
        var pathAndQuery = path + (query.Count > 0 ? "?" + string.Join("&", query) : "");

        JsonNode? body = null;
        if (operation.HasBody)
        {
            body = BuildBody(operation, options.Value(BodyOption), sets, secrets, context, catalog);
            if (body is null && operation.BodyRequired)
            {
                body = new JsonObject();
            }
        }

        using var connection = RemoteContext.Connect(context, options.Value(RemoteContext.ProfileOption));
        var response = await connection.SendAsync(operation.Method, pathAndQuery, body, options.Value(IfMatchOption), cancellationToken).ConfigureAwait(false);
        if (response.Status == HttpStatusCode.PreconditionRequired && options.Value(IfMatchOption) is null)
        {
            var etag = await CurrentVersionAsync(connection, catalog, operation, path, cancellationToken).ConfigureAwait(false);
            if (etag is not null)
            {
                response = await connection.SendAsync(operation.Method, pathAndQuery, body, etag, cancellationToken).ConfigureAwait(false);
            }
        }

        if ((int)response.Status >= 400)
        {
            throw ApiConnection.Failure(response);
        }

        if (!response.IsJson && response.Body.Length > 0)
        {
            return WriteFile(response, options.Value(OutputFileOption), options.Flags.Contains(ForceFlag), context);
        }

        var json = response.Json();
        if (options.Flags.Contains(WaitFlag) && response.Status == HttpStatusCode.Accepted && OperationIdOf(json) is { } operationId)
        {
            return await OperationWaiter.WaitAsync(connection, operationId, options.Flags.Contains(JsonFlag), context, cancellationToken).ConfigureAwait(false);
        }

        Write(json, response, options.Flags.Contains(JsonFlag), context);
        return ExitCodes.Success;
    }

    public static string Kebab(string name)
    {
        var builder = new StringBuilder();
        foreach (var c in name)
        {
            if (char.IsUpper(c))
            {
                builder.Append('-').Append(char.ToLowerInvariant(c));
            }
            else
            {
                builder.Append(c);
            }
        }

        return builder.ToString();
    }

    private static ParsedOptions ParseWithRepeats(
        List<string> tokens,
        int position,
        List<string> valueOptions,
        List<string> flags,
        bool hasBody,
        out List<string> sets,
        out List<string> secrets)
    {
        sets = [];
        secrets = [];
        var rest = new List<string>();
        for (var i = 0; i < tokens.Count; i++)
        {
            var name = OptionParser.OptionName(tokens[i]);
            if (hasBody && (name == SetOption || name == SecretOption))
            {
                string value;
                if (tokens[i].Length > name.Length)
                {
                    value = tokens[i][(name.Length + 1)..];
                }
                else if (i + 1 < tokens.Count && !tokens[i + 1].StartsWith(OptionParser.OptionPrefix, StringComparison.Ordinal))
                {
                    value = tokens[++i];
                }
                else
                {
                    throw OptionParser.Usage(TextKeys.ErrorMissingValue, name);
                }

                (name == SetOption ? sets : secrets).Add(value);
                continue;
            }

            rest.Add(tokens[i]);
        }

        return OptionParser.Parse(rest, position, valueOptions, flags);
    }

    private static JsonNode? BuildBody(ApiOperation operation, string? bodySource, List<string> sets, List<string> secrets, CliContext context, OpenApiCatalog catalog)
    {
        JsonNode? body = null;
        if (bodySource is not null)
        {
            var text = bodySource == "-" ? (context.Input ?? Console.In).ReadToEnd() : ReadText(bodySource);
            try
            {
                body = JsonNode.Parse(text);
            }
            catch (JsonException ex)
            {
                throw new CliFailure(ExitCodes.Usage, TextKeys.ErrorBodyJson, [bodySource, ex.Message], ex);
            }
        }

        foreach (var assignment in sets)
        {
            var equals = assignment.IndexOf('=', StringComparison.Ordinal);
            if (equals <= 0)
            {
                throw OptionParser.Usage(TextKeys.ErrorSetSyntax, SetOption);
            }

            var target = assignment[..equals];
            if (IsSecretPath(target))
            {
                throw OptionParser.Usage(TextKeys.ErrorSetSecret, target);
            }

            body = Assign(body, target, Coerce(assignment[(equals + 1)..], catalog.Types(SchemaAt(catalog, operation.BodySchema, target))));
        }

        foreach (var secret in secrets)
        {
            var equals = secret.IndexOf('=', StringComparison.Ordinal);
            var target = equals < 0 ? secret : secret[..equals];
            var value = equals < 0
                ? context.Passphrases.Read(context.Text.Format(TextKeys.SecretPrompt, target))
                : SecretFiles.ReadPassphrase(secret[(equals + 1)..]);
            body = Assign(body, target, JsonValue.Create(value));
        }

        return body;
    }

    private static string ReadText(string path)
    {
        try
        {
            return File.ReadAllText(path);
        }
        catch (Exception ex) when (Failures.IsIo(ex))
        {
            throw Failures.Io(path, ex);
        }
    }

    private static JsonObject? SchemaAt(OpenApiCatalog catalog, JsonObject? schema, string path)
    {
        foreach (var segment in path.Split('.'))
        {
            schema = catalog.Property(schema, segment);
            if (schema is null)
            {
                return null;
            }
        }

        return schema;
    }

    private static JsonNode? Coerce(string value, IReadOnlySet<string> types)
    {
        if (types.Contains("string") && !types.Contains("integer") && !types.Contains("number") && !types.Contains("boolean") && !types.Contains("array") && !types.Contains("object"))
        {
            return value == "null" && types.Contains("null") ? null : JsonValue.Create(value);
        }

        try
        {
            return JsonNode.Parse(value);
        }
        catch (JsonException)
        {
            return JsonValue.Create(value);
        }
    }

    private static JsonObject Assign(JsonNode? body, string path, JsonNode? value)
    {
        var root = body as JsonObject ?? [];
        var current = root;
        var segments = path.Split('.');
        for (var i = 0; i < segments.Length - 1; i++)
        {
            if (current[segments[i]] is not JsonObject child)
            {
                child = [];
                current[segments[i]] = child;
            }

            current = child;
        }

        current[segments[^1]] = value;
        return root;
    }

    private static async Task<string?> CurrentVersionAsync(ApiConnection connection, OpenApiCatalog catalog, ApiOperation operation, string path, CancellationToken cancellationToken)
    {
        var candidates = new List<string> { path };
        var trimmed = path;
        while (trimmed.LastIndexOf('/') > ApiConnection.ApiPrefix.Length)
        {
            trimmed = trimmed[..trimmed.LastIndexOf('/')];
            candidates.Add(trimmed);
        }

        foreach (var candidate in candidates)
        {
            var template = Template(candidate, operation);
            if (catalog.Operations.Any(o => o.Method == HttpMethod.Get && o.Path == template))
            {
                var current = await connection.SendAsync(HttpMethod.Get, candidate, null, null, cancellationToken).ConfigureAwait(false);
                return current.Status == HttpStatusCode.OK ? current.ETag : null;
            }
        }

        return null;
    }

    private static string Template(string concrete, ApiOperation operation)
    {
        var template = operation.Path;
        var templateSegments = template.Split('/');
        var concreteSegments = concrete.Split('/');
        return string.Join('/', templateSegments.Take(concreteSegments.Length));
    }

    private static string? OperationIdOf(JsonNode? json)
        => json is JsonObject obj && obj["state"] is not null && obj["kind"] is not null ? (string?)obj["id"]
            : (string?)json?["operation"]?["id"] ?? (string?)json?["operationId"];

    private static int WriteFile(ApiResponse response, string? outputFile, bool force, CliContext context)
    {
        var text = response.ContentType is { } type && type.StartsWith("text/", StringComparison.OrdinalIgnoreCase);
        if (outputFile is null)
        {
            if (!text)
            {
                throw OptionParser.Usage(TextKeys.ErrorOutputFileRequired, OutputFileOption);
            }

            context.Out.Write(Encoding.UTF8.GetString(response.Body));
            return ExitCodes.Success;
        }

        if (File.Exists(outputFile) && !force)
        {
            throw new CliFailure(ExitCodes.OutputExists, TextKeys.ErrorOutputExists, [outputFile]);
        }

        try
        {
            File.WriteAllBytes(outputFile, response.Body);
        }
        catch (Exception ex) when (Failures.IsIo(ex))
        {
            throw Failures.Io(outputFile, ex);
        }

        context.Out.WriteLine(context.Text.Format(TextKeys.FileWritten, outputFile, response.Body.Length.ToString("N0", context.Text.Culture)));
        return ExitCodes.Success;
    }

    public static void Write(JsonNode? json, ApiResponse response, bool raw, CliContext context)
    {
        if (json is null)
        {
            context.Out.WriteLine(context.Text.Format(TextKeys.RequestDone, ((int)response.Status).ToString(CultureInfo.InvariantCulture)));
            return;
        }

        var items = json switch
        {
            JsonArray array => array,
            JsonObject obj when obj["items"] is JsonArray paged => paged,
            _ => null,
        };
        if (raw || items is null || items.Count == 0 || items.Any(i => i is not JsonObject))
        {
            context.Out.WriteLine(json.ToJsonString(_pretty));
            return;
        }

        var columns = items.OfType<JsonObject>()
            .SelectMany(o => o.Where(p => p.Value is JsonValue || p.Value is null).Select(p => p.Key))
            .Distinct(StringComparer.Ordinal)
            .Where(k => k is not "version" and not "etag")
            .Take(8)
            .ToList();
        var rows = items.OfType<JsonObject>().Select(o => columns.Select(c => TableWriter.Cell(o[c])).ToArray()).ToList();
        TableWriter.Write(context.Out, columns, rows);
        if (json is JsonObject page && page["total"] is JsonValue total)
        {
            context.Out.WriteLine(context.Text.Format(TextKeys.PageLine, rows.Count, total.ToJsonString(), (string?)page["offset"]?.ToJsonString() ?? "0"));
        }
    }
}
