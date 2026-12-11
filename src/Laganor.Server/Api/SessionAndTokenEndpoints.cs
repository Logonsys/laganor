using System.Text.Json.Nodes;
using Laganor.Core.Configuration;
using Laganor.Core.Identity;
using Laganor.Persistence;
using Laganor.Persistence.Audit;
using Laganor.Persistence.Identity;
using Laganor.Server.Identity;
using Microsoft.Extensions.Options;

namespace Laganor.Server.Api;

public static class SessionAndTokenEndpoints
{
    public static void Map(RouteGroupBuilder api)
    {
        ArgumentNullException.ThrowIfNull(api);

        var sessions = api.MapGroup("/sessions").RequireAuthorization(Policies.Read);
        sessions.MapGet("/", ListSessionsAsync).Returns<List<SessionDto>>("ListOwnSessions");
        sessions.MapDelete("/{id}", RevokeSessionAsync).ReturnsNothing("RevokeSession");

        var tokens = api.MapGroup("/tokens").RequireAuthorization(Policies.Read);
        tokens.MapGet("/", ListTokensAsync).Returns<List<ApiTokenDto>>("ListOwnTokens");
        tokens.MapPost("/", CreateTokenAsync)
            .RequireAuthorization(Policies.Session)
            .RequireRateLimiting(RateLimitPolicies.Authentication)
            .Returns<CreatedApiTokenDto>("CreateToken", StatusCodes.Status201Created);
        tokens.MapDelete("/{id}", RevokeTokenAsync).ReturnsNothing("RevokeToken");
    }

    private static async Task<IResult> ListSessionsAsync(HttpContext context, ISessionStore sessions)
    {
        var list = await sessions.ListForUserAsync(context.User.RequireUserId(), context.RequestAborted).ConfigureAwait(false);
        return TypedResults.Ok(list.Select(s => SessionDto.From(s, context.User.SessionIdOf())).ToList());
    }

    private static async Task<IResult> RevokeSessionAsync(HttpContext context, string id, ISessionStore sessions, AuditWriter audit)
    {
        var session = await sessions.GetAsync(id, context.RequestAborted).ConfigureAwait(false);
        if (session is null || !MayManage(context, session.UserId))
        {
            throw new ApiException(StatusCodes.Status404NotFound, ApiCodes.NotFound);
        }

        await sessions.DeleteAsync(id, context.RequestAborted).ConfigureAwait(false);
        if (id == context.User.SessionIdOf())
        {
            SessionCookie.Clear(context.Response);
        }

        await audit.WriteAsync(
                context,
                AuditActions.SessionRevoked,
                AuditOutcome.Success,
                context.User.Actor(),
                AuditActions.SessionTarget,
                id,
                new JsonObject { ["userId"] = session.UserId })
            .ConfigureAwait(false);
        return TypedResults.NoContent();
    }

    private static async Task<IResult> ListTokensAsync(HttpContext context, IApiTokenStore tokens, IOptionsMonitor<LaganorOptions> options)
    {
        var list = await tokens.ListForUserAsync(context.User.RequireUserId(), context.RequestAborted).ConfigureAwait(false);
        var security = options.CurrentValue.Security;
        return TypedResults.Ok(list.Select(t => Describe(t, security, null)).ToList());
    }

    public static ApiTokenDto Describe(StoredApiToken token, SecurityOptions security, string? ownerName)
    {
        ArgumentNullException.ThrowIfNull(token);
        ArgumentNullException.ThrowIfNull(security);
        return ApiTokenDto.From(token) with { OwnerName = ownerName, LifetimeEndUtc = security.TokenLifetimeEnd(token.CreatedUtc) };
    }

    public static IReadOnlyList<(string Field, string Code)> CheckExpiry(DateTimeOffset? expiresUtc, SecurityOptions security, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(security);
        if (expiresUtc is { } expires && expires <= now)
        {
            return [("expiresUtc", ValidationCodes.OutOfRange)];
        }

        if (security.TokenLifetimeEnd(now) is { } latest)
        {
            if (expiresUtc is null)
            {
                return [("expiresUtc", ApiCodes.TokenExpiryRequired)];
            }

            if (expiresUtc > latest)
            {
                return [("expiresUtc", ApiCodes.TokenLifetimeTooLong)];
            }
        }

        return [];
    }

    private static async Task<IResult> CreateTokenAsync(
        HttpContext context,
        CreateTokenRequest? body,
        IUserStore users,
        IApiTokenStore tokens,
        AuditWriter audit,
        IOptionsMonitor<LaganorOptions> options,
        TimeProvider time)
    {
        var request = body ?? throw new ApiException(StatusCodes.Status400BadRequest, ApiCodes.RequestBodyInvalid);
        var callerId = context.User.RequireUserId();
        var caller = await users.GetAsync(callerId, context.RequestAborted).ConfigureAwait(false)
            ?? throw new ApiException(StatusCodes.Status401Unauthorized, ApiCodes.AuthenticationRequired);
        var user = caller;
        if (request.OwnerId is { } ownerId && ownerId != callerId)
        {
            if (context.User.Role() is not UserRole.Administrator)
            {
                throw ApiException.Validation("ownerId", ApiCodes.TokenOwnerInvalid);
            }

            user = await users.GetAsync(ownerId, context.RequestAborted).ConfigureAwait(false);
            if (user is null || !user.Enabled)
            {
                throw ApiException.Validation("ownerId", ApiCodes.TokenOwnerInvalid);
            }
        }

        var role = request.Role ?? user.Role;
        if (!Enum.IsDefined(role) || !user.Role.Includes(role))
        {
            throw ApiException.Validation("role", ValidationCodes.OutOfRange);
        }

        var security = options.CurrentValue.Security;
        if (CheckExpiry(request.ExpiresUtc, security, time.GetUtcNow()) is { Count: > 0 } expiryErrors)
        {
            throw new ApiException(StatusCodes.Status400BadRequest, ApiCodes.ValidationFailed, expiryErrors);
        }

        var secret = SecureTokens.NewToken(SecureTokens.ApiTokenPrefix);
        var prefix = SecureTokens.DisplayPrefix(secret);
        var created = await UserEndpoints.AuditedAsync(
                context,
                audit,
                AuditActions.TokenCreated,
                AuditActions.TokenTarget,
                prefix,
                () => tokens.CreateAsync(new NewApiToken(user.Id, request.Name ?? "", role, request.ExpiresUtc, prefix), SecureTokens.Hash(secret), context.RequestAborted),
                t => new JsonObject
                {
                    ["id"] = t.Id,
                    ["prefix"] = t.DisplayPrefix,
                    ["role"] = t.Role.Name(),
                    ["ownerId"] = t.UserId,
                    ["expiresUtc"] = t.ExpiresUtc?.ToString("O", System.Globalization.CultureInfo.InvariantCulture),
                })
            .ConfigureAwait(false);
        context.Response.Headers.CacheControl = "no-store";
        return TypedResults.Created($"/api/v1/tokens/{created.Id}", new CreatedApiTokenDto(secret, Describe(created, security, user.UserName)));
    }

    private static async Task<IResult> RevokeTokenAsync(HttpContext context, string id, IApiTokenStore tokens, AuditWriter audit)
    {
        var token = await tokens.GetAsync(id, context.RequestAborted).ConfigureAwait(false);
        if (token is null || !MayManage(context, token.UserId))
        {
            throw new ApiException(StatusCodes.Status404NotFound, ApiCodes.NotFound);
        }

        var revoked = await tokens.RevokeAsync(id, context.RequestAborted).ConfigureAwait(false);
        await audit.WriteAsync(
                context,
                AuditActions.TokenRevoked,
                revoked ? AuditOutcome.Success : AuditOutcome.Failure,
                context.User.Actor(),
                AuditActions.TokenTarget,
                id,
                new JsonObject { ["prefix"] = token.DisplayPrefix, ["userId"] = token.UserId })
            .ConfigureAwait(false);
        return TypedResults.NoContent();
    }

    private static bool MayManage(HttpContext context, string ownerId)
        => ownerId == context.User.UserId() || context.User.Role() is UserRole.Administrator;
}
