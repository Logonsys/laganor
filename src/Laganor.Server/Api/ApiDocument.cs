using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http.Metadata;
using Microsoft.AspNetCore.OpenApi;
using Microsoft.OpenApi;

namespace Laganor.Server.Api;

public static class ApiDocument
{
    public const string PoliciesExtension = "x-laganor-policies";
    public const string ErrorCodesExtension = "x-laganor-error-codes";
    public const string ErrorFamiliesExtension = "x-laganor-error-families";
    public const string AuthenticatedPolicy = "authenticated";
    public const string AnonymousPolicy = "anonymous";

    public static IReadOnlyList<int> ProblemStatuses { get; } =
    [
        StatusCodes.Status400BadRequest, StatusCodes.Status401Unauthorized, StatusCodes.Status403Forbidden, StatusCodes.Status404NotFound,
        StatusCodes.Status409Conflict, StatusCodes.Status412PreconditionFailed, StatusCodes.Status428PreconditionRequired,
        StatusCodes.Status429TooManyRequests, StatusCodes.Status500InternalServerError, StatusCodes.Status502BadGateway,
        StatusCodes.Status503ServiceUnavailable,
    ];

    public static IReadOnlyList<string> ErrorFamilies { get; } =
    [
        "api.*", "auth.*", "setup.*", "server.*", "identity.*", "persistence.*", "run.*", "operation.*", "storage-target.*", "catalog.*",
        "restore.*", "diagnostic.*", "core.* (engine-neutral engine, preflight, restore, encryption and keyring codes)",
        "storage.* (storage codes shared by every provider)", "<engine id>.* (engine-specific codes)", "<storage kind>.* (provider-specific codes)",
    ];

    public static void AddProblemResponses(RouteGroupBuilder api)
    {
        ArgumentNullException.ThrowIfNull(api);
        foreach (var status in ProblemStatuses)
        {
            api.WithMetadata(new ProducesResponseTypeMetadata(status, typeof(ProblemBody), [ApiProblems.ContentType]));
        }
    }

    public static void Configure(OpenApiOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        options.AddDocumentTransformer((document, _, _) =>
        {
            document.Info = new OpenApiInfo { Title = "Laganor API", Version = "v1" };
            document.Extensions ??= new Dictionary<string, IOpenApiExtension>();
            document.Extensions[ErrorCodesExtension] = new JsonNodeExtension(
                new JsonArray([.. ApiCodes.ProblemCodes.Concat(ApiCodes.FieldCodes).Concat(OverviewCodes.All).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).Select(c => JsonValue.Create(c))]));
            document.Extensions[ErrorFamiliesExtension] = new JsonNodeExtension(new JsonArray([.. ErrorFamilies.Select(f => JsonValue.Create(f))]));
            return Task.CompletedTask;
        });
        options.AddOperationTransformer((operation, context, _) =>
        {
            var metadata = context.Description.ActionDescriptor.EndpointMetadata;
            var policies = PoliciesOf(metadata);
            operation.Extensions ??= new Dictionary<string, IOpenApiExtension>();
            operation.Extensions[PoliciesExtension] = new JsonNodeExtension(new JsonArray([.. policies.Select(p => JsonValue.Create(p))]));
            operation.Description = "Policy: " + string.Join(", ", policies) + ".";
            return Task.CompletedTask;
        });
    }

    public static IReadOnlyList<string> PoliciesOf(IEnumerable<object> metadata)
    {
        ArgumentNullException.ThrowIfNull(metadata);
        var items = metadata.ToList();
        var last = items.FindLastIndex(m => m is IAllowAnonymous);
        if (last >= 0 && !items.Skip(last + 1).Any(m => m is IAuthorizeData))
        {
            return [AnonymousPolicy];
        }

        var named = items.OfType<IAuthorizeData>().Select(a => a.Policy).OfType<string>().Distinct(StringComparer.Ordinal).ToList();
        return named.Count > 0 ? named : [AuthenticatedPolicy];
    }
}
