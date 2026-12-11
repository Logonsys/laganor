using Laganor.Core.Configuration;
using Laganor.Core.Identity;
using Laganor.Persistence;
using Laganor.Persistence.Identity;
using Laganor.Persistence.Settings;
using Laganor.Server.Identity;
using Microsoft.Extensions.Options;

namespace Laganor.Server.Api;

public sealed record RoleCapabilityDto(string Id, CapabilityAnswer Viewer, CapabilityAnswer Operator, CapabilityAnswer Administrator);

public sealed record SignInRulesImpactDto(
    int SessionsEnding,
    int UsersWithoutSecondFactor,
    int TokensStopping,
    int TokensShortened,
    bool PasswordMinimumRaised,
    bool LockoutChanged,
    IReadOnlyList<string> Changes);

public static class IdentityAdministrationEndpoints
{
    public static void Map(RouteGroupBuilder api)
    {
        ArgumentNullException.ThrowIfNull(api);

        var group = api.MapGroup("/administration").RequireAuthorization(Policies.Administer);
        group.MapGet("/roles", ListRoles).Returns<List<RoleCapabilityDto>>("GetRoleCapabilities");
        group.MapGet("/sessions", ListSessionsAsync).Returns<List<SessionDto>>("ListAllSessions");
        group.MapGet("/tokens", ListTokensAsync).Returns<List<ApiTokenDto>>("ListAllTokens");
        group.MapPost("/sign-in-rules/impact", ImpactAsync).Returns<SignInRulesImpactDto>("EvaluateSignInRules");
    }

    private static Microsoft.AspNetCore.Http.HttpResults.Ok<List<RoleCapabilityDto>> ListRoles(EndpointDataSource endpoints)
        => TypedResults.Ok(RoleCapabilities.Evaluate(RoleCapabilities.OperationRoles(endpoints))
            .Select(r => new RoleCapabilityDto(r.Id, r.Answers[UserRole.Viewer], r.Answers[UserRole.Operator], r.Answers[UserRole.Administrator]))
            .ToList());

    private static async Task<IResult> ListSessionsAsync(HttpContext context, ISessionStore sessions, IUserStore users, IOptionsMonitor<LaganorOptions> options, TimeProvider time)
    {
        var live = await UserEndpoints.LiveSessionsAsync(sessions, options.CurrentValue.Security, time.GetUtcNow(), context.RequestAborted).ConfigureAwait(false);
        var names = await UserNamesAsync(users, context.RequestAborted).ConfigureAwait(false);
        var current = context.User.SessionIdOf();
        return TypedResults.Ok(live
            .OrderByDescending(s => s.LastSeenUtc)
            .Select(s => SessionDto.From(s, current) with { UserName = names.GetValueOrDefault(s.UserId) })
            .ToList());
    }

    private static async Task<IResult> ListTokensAsync(HttpContext context, IApiTokenStore tokens, IUserStore users, IOptionsMonitor<LaganorOptions> options, bool? includeRevoked)
    {
        var all = await AllTokensAsync(tokens, context.RequestAborted).ConfigureAwait(false);
        var names = await UserNamesAsync(users, context.RequestAborted).ConfigureAwait(false);
        var security = options.CurrentValue.Security;
        return TypedResults.Ok(all
            .Where(t => includeRevoked == true || t.RevokedUtc is null)
            .OrderByDescending(t => t.CreatedUtc)
            .Select(t => SessionAndTokenEndpoints.Describe(t, security, names.GetValueOrDefault(t.UserId)))
            .ToList());
    }

    private static async Task<IResult> ImpactAsync(
        HttpContext context,
        SecurityOptions? body,
        ISessionStore sessions,
        IUserStore users,
        IApiTokenStore tokens,
        IOptionsMonitor<LaganorOptions> options,
        TimeProvider time)
    {
        var proposed = EndpointSupport.Require(body);
        var errors = SettingsSections.Security.ValidateValue(proposed);
        if (errors.Count > 0)
        {
            throw new ApiException(StatusCodes.Status400BadRequest, ApiCodes.ValidationFailed, [.. errors.Select(e => (e.Field, e.Code))]);
        }

        var ct = context.RequestAborted;
        var now = time.GetUtcNow();
        var current = options.CurrentValue.Security;
        var live = await UserEndpoints.LiveSessionsAsync(sessions, current, now, ct).ConfigureAwait(false);
        var ending = live.Count(s => !UserEndpoints.IsLive(s, proposed, now));

        var withoutSecondFactor = 0;
        if (proposed.RequireSecondFactor)
        {
            var offset = 0;
            while (true)
            {
                var page = await users.ListAsync(offset, Paging.MaxLimit, ct).ConfigureAwait(false);
                withoutSecondFactor += page.Items.Count(u => u.Enabled && u.ConsoleSignIn && !u.SecondFactorEnabled);
                offset += page.Items.Count;
                if (page.Items.Count == 0 || !page.HasMore)
                {
                    break;
                }
            }
        }

        var stopping = 0;
        var shortened = 0;
        foreach (var token in (await AllTokensAsync(tokens, ct).ConfigureAwait(false)).Where(t => t.IsUsable(now)))
        {
            if (proposed.TokenLifetimeEnd(token.CreatedUtc) is not { } end)
            {
                continue;
            }

            var before = Earliest(token.ExpiresUtc, current.TokenLifetimeEnd(token.CreatedUtc));
            if (end <= now)
            {
                if (before is null || before > now)
                {
                    stopping++;
                }
            }
            else if (before is null || end < before)
            {
                shortened++;
            }
        }

        var changes = new List<string>();
        Compare(changes, "requireSecondFactor", current.RequireSecondFactor, proposed.RequireSecondFactor);
        Compare(changes, "lockoutThreshold", current.LockoutThreshold, proposed.LockoutThreshold);
        Compare(changes, "lockoutBaseSeconds", current.LockoutBaseSeconds, proposed.LockoutBaseSeconds);
        Compare(changes, "lockoutMaxSeconds", current.LockoutMaxSeconds, proposed.LockoutMaxSeconds);
        Compare(changes, "sessionIdleTimeoutMinutes", current.SessionIdleTimeoutMinutes, proposed.SessionIdleTimeoutMinutes);
        Compare(changes, "sessionAbsoluteTimeoutMinutes", current.SessionAbsoluteTimeoutMinutes, proposed.SessionAbsoluteTimeoutMinutes);
        Compare(changes, "minimumPasswordLength", current.MinimumPasswordLength, proposed.MinimumPasswordLength);
        Compare(changes, "apiTokenMaxLifetimeDays", current.ApiTokenMaxLifetimeDays, proposed.ApiTokenMaxLifetimeDays);

        return TypedResults.Ok(new SignInRulesImpactDto(
            ending,
            current.RequireSecondFactor ? 0 : withoutSecondFactor,
            stopping,
            shortened,
            proposed.MinimumPasswordLength > current.MinimumPasswordLength,
            proposed.LockoutThreshold != current.LockoutThreshold
                || proposed.LockoutBaseSeconds != current.LockoutBaseSeconds
                || proposed.LockoutMaxSeconds != current.LockoutMaxSeconds,
            changes));
    }

    private static DateTimeOffset? Earliest(DateTimeOffset? first, DateTimeOffset? second)
        => first is null ? second : second is null ? first : first < second ? first : second;

    private static void Compare<T>(List<string> changes, string field, T before, T after)
    {
        if (!EqualityComparer<T>.Default.Equals(before, after))
        {
            changes.Add(field);
        }
    }

    private static async Task<IReadOnlyList<StoredApiToken>> AllTokensAsync(IApiTokenStore tokens, CancellationToken cancellationToken)
    {
        var result = new List<StoredApiToken>();
        var offset = 0;
        while (true)
        {
            var page = await tokens.ListAsync(offset, Paging.MaxLimit, cancellationToken).ConfigureAwait(false);
            result.AddRange(page.Items);
            offset += page.Items.Count;
            if (page.Items.Count == 0 || !page.HasMore)
            {
                return result;
            }
        }
    }

    private static async Task<Dictionary<string, string>> UserNamesAsync(IUserStore users, CancellationToken cancellationToken)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        var offset = 0;
        while (true)
        {
            var page = await users.ListAsync(offset, Paging.MaxLimit, cancellationToken).ConfigureAwait(false);
            foreach (var user in page.Items)
            {
                result[user.Id] = user.UserName;
            }

            offset += page.Items.Count;
            if (page.Items.Count == 0 || !page.HasMore)
            {
                return result;
            }
        }
    }
}
