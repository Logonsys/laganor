using System.Text.Json.Nodes;
using Laganor.Core.Configuration;
using Laganor.Core.Identity;
using Laganor.Persistence;
using Laganor.Persistence.Audit;
using Laganor.Persistence.Identity;
using Laganor.Server.Hosting;
using Laganor.Server.Identity;
using Microsoft.Extensions.Options;

namespace Laganor.Server.Api;

public static class UserEndpoints
{
    public static void Map(RouteGroupBuilder api)
    {
        ArgumentNullException.ThrowIfNull(api);

        var users = api.MapGroup("/users").RequireAuthorization(Policies.Administer);
        users.MapGet("/", ListAsync).Returns<PageDto<UserDto>>("ListUsers");
        users.MapPost("/", CreateAsync).Returns<UserDto>("CreateUser", StatusCodes.Status201Created);
        users.MapGet("/{id}", GetAsync).Returns<UserDto>("GetUser");
        users.MapPatch("/{id}", UpdateAsync).Returns<UserDto>("UpdateUser");
        users.MapDelete("/{id}", DeleteAsync).ReturnsNothing("DeleteUser");
        users.MapPost("/{id}/enable", (HttpContext c, string id, IUserStore s, ISessionStore x, AuditWriter a) => SetEnabledAsync(c, id, true, s, x, a))
            .Returns<UserDto>("EnableUser");
        users.MapPost("/{id}/disable", (HttpContext c, string id, IUserStore s, ISessionStore x, AuditWriter a) => SetEnabledAsync(c, id, false, s, x, a))
            .Returns<UserDto>("DisableUser");
        users.MapPut("/{id}/role", SetRoleAsync).Returns<UserDto>("SetUserRole");
        users.MapPost("/{id}/reset-password", ResetPasswordAsync).Returns<UserDto>("ResetUserPassword");
        users.MapPost("/{id}/unlock", UnlockAsync).Returns<UserDto>("UnlockUser");
        users.MapPost("/{id}/second-factor/reset", ResetSecondFactorAsync).Returns<UserDto>("ResetUserSecondFactor");
        users.MapGet("/{id}/sessions", ListSessionsAsync).Returns<List<SessionDto>>("ListUserSessions");
        users.MapDelete("/{id}/sessions", EndSessionsAsync).Returns<EndedSessionsDto>("EndUserSessions");
        users.MapPost("/password-check", CheckPassword)
            .RequireRateLimiting(RateLimitPolicies.PasswordCheck)
            .Returns<PasswordCheckDto>("CheckUserPassword");
        users.MapGet("/{id}/tokens", ListTokensAsync).Returns<List<ApiTokenDto>>("ListUserTokens");
    }

    public static async Task<T> AuditedAsync<T>(
        HttpContext context,
        AuditWriter audit,
        string action,
        string targetType,
        string targetId,
        Func<Task<T>> operation,
        Func<T, JsonObject?>? detail = null)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(audit);
        ArgumentNullException.ThrowIfNull(operation);
        T result;
        try
        {
            result = await operation().ConfigureAwait(false);
        }
        catch (PersistenceException ex)
        {
            await audit.WriteAsync(context, action, AuditOutcome.Failure, context.User.Actor(), targetType, targetId, new JsonObject { ["error"] = ex.Code })
                .ConfigureAwait(false);
            throw;
        }

        await audit.WriteAsync(context, action, AuditOutcome.Success, context.User.Actor(), targetType, targetId, detail?.Invoke(result))
            .ConfigureAwait(false);
        return result;
    }

    private static async Task<IResult> ListAsync(HttpContext context, IUserStore users, ISessionStore sessions, IOptionsMonitor<LaganorOptions> options, TimeProvider time, int? offset, int? limit)
    {
        var (resolvedOffset, resolvedLimit) = ApiPaging.Read(offset, limit);
        var page = await users.ListAsync(resolvedOffset, resolvedLimit, context.RequestAborted).ConfigureAwait(false);
        var active = await ActiveSessionCountsAsync(sessions, options.CurrentValue.Security, time.GetUtcNow(), context.RequestAborted).ConfigureAwait(false);
        return TypedResults.Ok(ApiPaging.Map(page, u => UserDto.From(u) with { ActiveSessions = active.GetValueOrDefault(u.Id) }));
    }

    public static async Task<IReadOnlyList<StoredSession>> LiveSessionsAsync(ISessionStore sessions, SecurityOptions security, DateTimeOffset now, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(sessions);
        ArgumentNullException.ThrowIfNull(security);
        var result = new List<StoredSession>();
        var offset = 0;
        while (true)
        {
            var page = await sessions.ListAsync(offset, Persistence.Paging.MaxLimit, cancellationToken).ConfigureAwait(false);
            result.AddRange(page.Items.Where(s => IsLive(s, security, now)));
            offset += page.Items.Count;
            if (page.Items.Count == 0 || !page.HasMore)
            {
                return result;
            }
        }
    }

    public static bool IsLive(StoredSession session, SecurityOptions security, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(security);
        return now - session.LastSeenUtc <= TimeSpan.FromMinutes(security.SessionIdleTimeoutMinutes)
               && now - session.CreatedUtc <= TimeSpan.FromMinutes(security.SessionAbsoluteTimeoutMinutes);
    }

    private static async Task<Dictionary<string, int>> ActiveSessionCountsAsync(ISessionStore sessions, SecurityOptions security, DateTimeOffset now, CancellationToken cancellationToken)
        => (await LiveSessionsAsync(sessions, security, now, cancellationToken).ConfigureAwait(false))
            .GroupBy(s => s.UserId, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);

    private static Microsoft.AspNetCore.Http.HttpResults.Ok<PasswordCheckDto> CheckPassword(UserPasswordCheckRequest? body, IOptionsMonitor<LaganorOptions> options)
    {
        var request = EndpointSupport.Require(body);
        var evaluation = PasswordPolicy.Evaluate(request.Password, request.UserName, options.CurrentValue.Security.MinimumPasswordLength);
        return TypedResults.Ok(new PasswordCheckDto(evaluation.Length, evaluation.MinLength, evaluation.Code, evaluation.Compromised));
    }

    private static async Task<IResult> EndSessionsAsync(HttpContext context, string id, IUserStore users, ISessionStore sessions, AuditWriter audit)
    {
        _ = await users.GetAsync(id, context.RequestAborted).ConfigureAwait(false)
            ?? throw new ApiException(StatusCodes.Status404NotFound, ApiCodes.NotFound);
        var keep = id == context.User.UserId() ? context.User.SessionIdOf() : null;
        var ended = await sessions.DeleteForUserAsync(id, keep, context.RequestAborted).ConfigureAwait(false);
        await audit.WriteAsync(
                context,
                AuditActions.UserSessionsEnded,
                AuditOutcome.Success,
                context.User.Actor(),
                AuditActions.UserTarget,
                id,
                new JsonObject { ["sessionsEnded"] = ended, ["keptCurrent"] = keep is not null })
            .ConfigureAwait(false);
        return TypedResults.Ok(new EndedSessionsDto(ended));
    }

    private static async Task<IResult> CreateAsync(HttpContext context, CreateUserRequest? body, IUserStore users, IPasswordHasher hasher, AuditWriter audit, IOptionsMonitor<LaganorOptions> options)
    {
        var request = body ?? throw new ApiException(StatusCodes.Status400BadRequest, ApiCodes.RequestBodyInvalid);
        var errors = new List<(string, string)>();
        if (!UserNames.IsValid(request.UserName))
        {
            errors.Add(("userName", IdentityCodes.UserNameInvalid));
        }

        if (!UserNames.IsValidDisplayName(request.DisplayName))
        {
            errors.Add(("displayName", IdentityCodes.DisplayNameInvalid));
        }

        if (request.Role is not { } role || !Enum.IsDefined(role))
        {
            errors.Add(("role", ValidationCodes.Required));
        }

        var consoleSignIn = request.ConsoleSignIn ?? true;
        if (!consoleSignIn)
        {
            if (request.Password is not null)
            {
                errors.Add(("password", ApiCodes.ValueNotAllowed));
            }

            if (request.PasswordChangeRequired == true)
            {
                errors.Add(("passwordChangeRequired", ApiCodes.ValueNotAllowed));
            }
        }
        else if (PasswordPolicy.Check(request.Password, request.UserName, options.CurrentValue.Security.MinimumPasswordLength) is { } passwordError)
        {
            errors.Add(("password", passwordError));
        }

        if (errors.Count > 0)
        {
            throw new ApiException(StatusCodes.Status400BadRequest, ApiCodes.ValidationFailed, errors);
        }

        var hash = hasher.Hash(consoleSignIn ? request.Password! : SecureTokens.NewToken());
        var created = await AuditedAsync(
                context,
                audit,
                AuditActions.UserCreated,
                AuditActions.UserTarget,
                UserNames.Normalize(request.UserName!),
                () => users.CreateAsync(
                    new NewUser(request.UserName!, request.DisplayName, request.Role!.Value, request.Enabled ?? true)
                    {
                        ConsoleSignIn = consoleSignIn,
                        PasswordChangeRequired = request.PasswordChangeRequired ?? false,
                    },
                    hash,
                    context.RequestAborted),
                u => new JsonObject
                {
                    ["id"] = u.Id,
                    ["role"] = u.Role.Name(),
                    ["enabled"] = u.Enabled,
                    ["consoleSignIn"] = u.ConsoleSignIn,
                    ["passwordChangeRequired"] = u.PasswordChangeRequired,
                })
            .ConfigureAwait(false);
        ETags.Set(context.Response, created.Version);
        return TypedResults.Created($"/api/v1/users/{created.Id}", UserDto.From(created));
    }

    private static async Task<IResult> ResetSecondFactorAsync(HttpContext context, string id, IUserStore users, SecondFactorService factors, AuditWriter audit)
    {
        var version = ETags.RequireIfMatch(context.Request);
        var user = await users.GetAsync(id, context.RequestAborted).ConfigureAwait(false)
            ?? throw new ApiException(StatusCodes.Status404NotFound, ApiCodes.NotFound);
        var updated = await AuditedAsync(
                context,
                audit,
                AuditActions.SecondFactorReset,
                AuditActions.UserTarget,
                id,
                () => factors.RemoveAsync(user.Id, version, context.RequestAborted),
                _ => new JsonObject { ["wasEnabled"] = user.SecondFactorEnabled })
            .ConfigureAwait(false);
        return Ok(context, updated);
    }

    private static async Task<IResult> GetAsync(HttpContext context, string id, IUserStore users)
    {
        var user = await users.GetAsync(id, context.RequestAborted).ConfigureAwait(false)
            ?? throw new ApiException(StatusCodes.Status404NotFound, ApiCodes.NotFound);
        ETags.Set(context.Response, user.Version);
        return TypedResults.Ok(UserDto.From(user));
    }

    private static async Task<IResult> UpdateAsync(HttpContext context, string id, UpdateUserRequest? body, IUserStore users, AuditWriter audit)
    {
        var request = body ?? throw new ApiException(StatusCodes.Status400BadRequest, ApiCodes.RequestBodyInvalid);
        var version = ETags.RequireIfMatch(context.Request);
        var updated = await AuditedAsync(
                context,
                audit,
                AuditActions.UserUpdated,
                AuditActions.UserTarget,
                id,
                () => users.UpdateDisplayNameAsync(id, request.DisplayName, version, context.RequestAborted),
                _ => new JsonObject { ["fields"] = new JsonArray("displayName") })
            .ConfigureAwait(false);
        return Ok(context, updated);
    }

    private static async Task<IResult> DeleteAsync(HttpContext context, string id, IUserStore users, AuditWriter audit)
    {
        var version = ETags.RequireIfMatch(context.Request);
        await AuditedAsync(
                context,
                audit,
                AuditActions.UserDeleted,
                AuditActions.UserTarget,
                id,
                async () =>
                {
                    await users.DeleteAsync(id, version, context.RequestAborted).ConfigureAwait(false);
                    return true;
                })
            .ConfigureAwait(false);
        return TypedResults.NoContent();
    }

    private static async Task<IResult> SetEnabledAsync(HttpContext context, string id, bool enabled, IUserStore users, ISessionStore sessions, AuditWriter audit)
    {
        var version = ETags.RequireIfMatch(context.Request);
        var updated = await AuditedAsync(
                context,
                audit,
                enabled ? AuditActions.UserEnabled : AuditActions.UserDisabled,
                AuditActions.UserTarget,
                id,
                () => users.SetEnabledAsync(id, enabled, version, context.RequestAborted))
            .ConfigureAwait(false);
        if (!enabled)
        {
            await sessions.DeleteForUserAsync(id, null, context.RequestAborted).ConfigureAwait(false);
        }

        return Ok(context, updated);
    }

    private static async Task<IResult> SetRoleAsync(HttpContext context, string id, SetRoleRequest? body, IUserStore users, AuditWriter audit)
    {
        var request = body ?? throw new ApiException(StatusCodes.Status400BadRequest, ApiCodes.RequestBodyInvalid);
        if (request.Role is not { } role || !Enum.IsDefined(role))
        {
            throw ApiException.Validation("role", ValidationCodes.Required);
        }

        var version = ETags.RequireIfMatch(context.Request);
        var previous = await users.GetAsync(id, context.RequestAborted).ConfigureAwait(false);
        var updated = await AuditedAsync(
                context,
                audit,
                AuditActions.UserRoleChanged,
                AuditActions.UserTarget,
                id,
                () => users.SetRoleAsync(id, role, version, context.RequestAborted),
                u => new JsonObject { ["from"] = previous?.Role.Name(), ["to"] = u.Role.Name() })
            .ConfigureAwait(false);
        return Ok(context, updated);
    }

    private static async Task<IResult> ResetPasswordAsync(
        HttpContext context,
        string id,
        ResetPasswordRequest? body,
        IUserStore users,
        ISessionStore sessions,
        IPasswordHasher hasher,
        AuditWriter audit,
        IOptionsMonitor<LaganorOptions> options)
    {
        var request = body ?? throw new ApiException(StatusCodes.Status400BadRequest, ApiCodes.RequestBodyInvalid);
        var version = ETags.RequireIfMatch(context.Request);
        var user = await users.GetAsync(id, context.RequestAborted).ConfigureAwait(false)
            ?? throw new ApiException(StatusCodes.Status404NotFound, ApiCodes.NotFound);
        if (!user.ConsoleSignIn)
        {
            throw new ApiException(StatusCodes.Status409Conflict, ApiCodes.ConsoleSignInDisabled);
        }

        if (user.SignsInWithSso)
        {
            throw new ApiException(StatusCodes.Status409Conflict, ApiCodes.UserSignsInWithSso);
        }

        if (PasswordPolicy.Check(request.NewPassword, user.UserName, options.CurrentValue.Security.MinimumPasswordLength) is { } error)
        {
            throw ApiException.Validation("newPassword", error);
        }

        var changeRequired = request.ChangeRequired ?? false;
        var updated = await AuditedAsync(
                context,
                audit,
                AuditActions.UserPasswordReset,
                AuditActions.UserTarget,
                id,
                () => users.SetPasswordAsync(id, hasher.Hash(request.NewPassword!), version, changeRequired, context.RequestAborted),
                _ => new JsonObject { ["changeRequired"] = changeRequired })
            .ConfigureAwait(false);
        await sessions.DeleteForUserAsync(id, null, context.RequestAborted).ConfigureAwait(false);
        return Ok(context, updated);
    }

    private static async Task<IResult> UnlockAsync(HttpContext context, string id, IUserStore users, AuditWriter audit)
    {
        var version = ETags.RequireIfMatch(context.Request);
        var updated = await AuditedAsync(
                context,
                audit,
                AuditActions.UserUnlocked,
                AuditActions.UserTarget,
                id,
                () => users.UnlockAsync(id, version, context.RequestAborted))
            .ConfigureAwait(false);
        return Ok(context, updated);
    }

    private static async Task<IResult> ListSessionsAsync(HttpContext context, string id, IUserStore users, ISessionStore sessions)
    {
        _ = await users.GetAsync(id, context.RequestAborted).ConfigureAwait(false)
            ?? throw new ApiException(StatusCodes.Status404NotFound, ApiCodes.NotFound);
        var list = await sessions.ListForUserAsync(id, context.RequestAborted).ConfigureAwait(false);
        return TypedResults.Ok(list.Select(s => SessionDto.From(s, context.User.SessionIdOf())).ToList());
    }

    private static async Task<IResult> ListTokensAsync(HttpContext context, string id, IUserStore users, IApiTokenStore tokens)
    {
        _ = await users.GetAsync(id, context.RequestAborted).ConfigureAwait(false)
            ?? throw new ApiException(StatusCodes.Status404NotFound, ApiCodes.NotFound);
        var list = await tokens.ListForUserAsync(id, context.RequestAborted).ConfigureAwait(false);
        return TypedResults.Ok(list.Select(ApiTokenDto.From).ToList());
    }

    private static Microsoft.AspNetCore.Http.HttpResults.Ok<UserDto> Ok(HttpContext context, StoredUser user)
    {
        ETags.Set(context.Response, user.Version);
        return TypedResults.Ok(UserDto.From(user));
    }
}
