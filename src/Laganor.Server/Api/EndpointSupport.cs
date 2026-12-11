using System.Text.Json.Nodes;
using Laganor.Persistence;
using Laganor.Persistence.Audit;
using Laganor.Server.Identity;
using Laganor.Server.Operations;

namespace Laganor.Server.Api;

public static class EndpointSupport
{
    public const string OperationsPath = "/api/v1/operations/";

    public static T Require<T>(T? body)
        where T : class
        => body ?? throw new ApiException(StatusCodes.Status400BadRequest, ApiCodes.RequestBodyInvalid);

    public static ApiException NotFound() => new(StatusCodes.Status404NotFound, ApiCodes.NotFound);

    public static IResult Accepted(Operation operation)
    {
        ArgumentNullException.ThrowIfNull(operation);
        return TypedResults.Accepted(OperationsPath + operation.Id, OperationDto.From(operation));
    }

    public static RouteHandlerBuilder Returns<T>(this RouteHandlerBuilder builder, string name, int status = StatusCodes.Status200OK)
    {
        ArgumentNullException.ThrowIfNull(builder);
        return builder.WithName(name).Produces<T>(status);
    }

    public static RouteHandlerBuilder ReturnsNothing(this RouteHandlerBuilder builder, string name)
    {
        ArgumentNullException.ThrowIfNull(builder);
        return builder.WithName(name).Produces(StatusCodes.Status204NoContent);
    }

    public static RouteHandlerBuilder StartsOperation(this RouteHandlerBuilder builder, string name)
        => builder.Returns<OperationDto>(name, StatusCodes.Status202Accepted);

    public static async Task AuditAsync(
        HttpContext context,
        AuditWriter audit,
        string action,
        string targetType,
        string? targetId,
        JsonObject? detail = null,
        AuditOutcome outcome = AuditOutcome.Success)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(audit);
        await audit.WriteAsync(context, action, outcome, context.User.Actor(), targetType, targetId, detail).ConfigureAwait(false);
    }

    public static async Task<T> AuditedAsync<T>(
        HttpContext context,
        AuditWriter audit,
        string action,
        string targetType,
        string? targetId,
        Func<Task<T>> operation,
        Func<T, JsonObject?>? detail = null)
    {
        ArgumentNullException.ThrowIfNull(operation);
        T result;
        try
        {
            result = await operation().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is PersistenceException or ApiException || DomainErrors.Translate(ex) is not null)
        {
            var code = ex is PersistenceException persistence ? persistence.Code : DomainErrors.CodeOf(ex);
            await AuditAsync(context, audit, action, targetType, targetId, new JsonObject { ["error"] = code }, AuditOutcome.Failure)
                .ConfigureAwait(false);
            throw;
        }

        await AuditAsync(context, audit, action, targetType, targetId, detail?.Invoke(result)).ConfigureAwait(false);
        return result;
    }

    public static (int Offset, int Limit) Paging(int? offset, int? limit) => ApiPaging.Read(offset, limit);

    public static TEnum? ParseEnum<TEnum>(string? value, string field)
        where TEnum : struct, Enum
    {
        if (value is null)
        {
            return null;
        }

        foreach (var candidate in Enum.GetValues<TEnum>())
        {
            if (string.Equals(System.Text.Json.JsonNamingPolicy.KebabCaseLower.ConvertName(candidate.ToString()), value, StringComparison.Ordinal))
            {
                return candidate;
            }
        }

        throw ApiException.Validation(field, ValidationCodes.InvalidFormat);
    }

    public static void RequireRange(DateTimeOffset? from, DateTimeOffset? to)
    {
        if (from is { } f && to is { } t && t <= f)
        {
            throw ApiException.Validation("to", ValidationCodes.OutOfRange);
        }
    }
}
