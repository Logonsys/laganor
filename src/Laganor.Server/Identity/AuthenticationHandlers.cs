using System.Text.Encodings.Web;
using Laganor.Core.Configuration;
using Laganor.Core.Identity;
using Laganor.Persistence.Identity;
using Laganor.Server.Api;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Options;

namespace Laganor.Server.Identity;

public sealed class SessionAuthenticationHandler : AuthenticationHandler<AuthenticationSchemeOptions>
{
    public static readonly TimeSpan TouchInterval = TimeSpan.FromMinutes(1);

    private readonly ISessionStore _sessions;
    private readonly IUserStore _users;
    private readonly IOptionsMonitor<LaganorOptions> _settings;
    private readonly TimeProvider _time;

    public SessionAuthenticationHandler(
        IOptionsMonitor<AuthenticationSchemeOptions> options,
        ILoggerFactory logger,
        UrlEncoder encoder,
        ISessionStore sessions,
        IUserStore users,
        IOptionsMonitor<LaganorOptions> settings,
        TimeProvider time)
        : base(options, logger, encoder)
    {
        _sessions = sessions;
        _users = users;
        _settings = settings;
        _time = time;
    }

    protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        if (!Request.Cookies.TryGetValue(SessionCookie.Name, out var token) || string.IsNullOrEmpty(token))
        {
            return AuthenticateResult.NoResult();
        }

        if (!SecureTokens.HasPlausibleShape(token, ""))
        {
            return AuthenticateResult.Fail("The session cookie is malformed.");
        }

        var session = await _sessions.FindByTokenHashAsync(SecureTokens.Hash(token), Context.RequestAborted).ConfigureAwait(false);
        if (session is null)
        {
            return AuthenticateResult.Fail("The session does not exist.");
        }

        var now = _time.GetUtcNow();
        var security = _settings.CurrentValue.Security;
        if (now - session.LastSeenUtc > TimeSpan.FromMinutes(security.SessionIdleTimeoutMinutes)
            || now - session.CreatedUtc > TimeSpan.FromMinutes(security.SessionAbsoluteTimeoutMinutes))
        {
            await _sessions.DeleteAsync(session.Id, Context.RequestAborted).ConfigureAwait(false);
            return AuthenticateResult.Fail("The session expired.");
        }

        var user = await _users.GetAsync(session.UserId, Context.RequestAborted).ConfigureAwait(false);
        if (user is null || !user.Enabled)
        {
            await _sessions.DeleteAsync(session.Id, Context.RequestAborted).ConfigureAwait(false);
            return AuthenticateResult.Fail("The session's user cannot sign in.");
        }

        if (now - session.LastSeenUtc >= TouchInterval)
        {
            await _sessions.TouchAsync(session.Id, now, Context.RequestAborted).ConfigureAwait(false);
        }

        Context.Items[SessionCookie.CsrfItemKey] = SessionCookie.CsrfToken(token);
        var principal = LaganorClaims.Create(Scheme.Name, user.Id, user.UserName, user.Role, LaganorClaims.SessionMethod, session.Id, null, SessionRestrictions.For(user, security));
        return AuthenticateResult.Success(new AuthenticationTicket(principal, Scheme.Name));
    }

    protected override Task HandleChallengeAsync(AuthenticationProperties properties)
        => ApiProblems.WriteAsync(Context, StatusCodes.Status401Unauthorized, ApiCodes.AuthenticationRequired);

    protected override Task HandleForbiddenAsync(AuthenticationProperties properties)
        => ApiProblems.WriteAsync(Context, StatusCodes.Status403Forbidden, ApiCodes.Forbidden);
}

public sealed class ApiTokenAuthenticationHandler : AuthenticationHandler<AuthenticationSchemeOptions>
{
    public const string BearerPrefix = "Bearer ";
    public static readonly TimeSpan TouchInterval = TimeSpan.FromMinutes(1);

    private readonly IApiTokenStore _tokens;
    private readonly IUserStore _users;
    private readonly IOptionsMonitor<LaganorOptions> _settings;
    private readonly TimeProvider _time;

    public ApiTokenAuthenticationHandler(
        IOptionsMonitor<AuthenticationSchemeOptions> options,
        ILoggerFactory logger,
        UrlEncoder encoder,
        IApiTokenStore tokens,
        IUserStore users,
        IOptionsMonitor<LaganorOptions> settings,
        TimeProvider time)
        : base(options, logger, encoder)
    {
        _tokens = tokens;
        _users = users;
        _settings = settings;
        _time = time;
    }

    public static bool HasBearer(HttpRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var header = request.Headers.Authorization.ToString();
        return header.StartsWith(BearerPrefix, StringComparison.OrdinalIgnoreCase);
    }

    protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        if (!HasBearer(Request))
        {
            return AuthenticateResult.NoResult();
        }

        var token = Request.Headers.Authorization.ToString()[BearerPrefix.Length..].Trim();
        if (!SecureTokens.HasPlausibleShape(token, SecureTokens.ApiTokenPrefix))
        {
            return AuthenticateResult.Fail("The API token is malformed.");
        }

        var stored = await _tokens.FindByTokenHashAsync(SecureTokens.Hash(token), Context.RequestAborted).ConfigureAwait(false);
        var now = _time.GetUtcNow();
        if (stored is null || !stored.IsUsable(now))
        {
            return AuthenticateResult.Fail("The API token is unknown, expired or revoked.");
        }

        if (_settings.CurrentValue.Security.TokenLifetimeEnd(stored.CreatedUtc) is { } end && end <= now)
        {
            return AuthenticateResult.Fail("The API token is older than the longest allowed token life.");
        }

        var user = await _users.GetAsync(stored.UserId, Context.RequestAborted).ConfigureAwait(false);
        if (user is null || !user.Enabled)
        {
            return AuthenticateResult.Fail("The API token's user cannot sign in.");
        }

        var address = Context.Connection.RemoteIpAddress?.ToString();
        if (stored.LastUsedUtc is not { } lastUsed || now - lastUsed >= TouchInterval || stored.LastUsedAddress != address)
        {
            await _tokens.TouchAsync(stored.Id, now, address, Context.RequestAborted).ConfigureAwait(false);
        }

        var role = UserRoles.Narrowest(stored.Role, user.Role);
        var principal = LaganorClaims.Create(Scheme.Name, user.Id, user.UserName, role, LaganorClaims.TokenMethod, null, stored.Id);
        return AuthenticateResult.Success(new AuthenticationTicket(principal, Scheme.Name));
    }

    protected override Task HandleChallengeAsync(AuthenticationProperties properties)
    {
        Response.Headers.WWWAuthenticate = "Bearer";
        return ApiProblems.WriteAsync(Context, StatusCodes.Status401Unauthorized, ApiCodes.AuthenticationRequired);
    }

    protected override Task HandleForbiddenAsync(AuthenticationProperties properties)
        => ApiProblems.WriteAsync(Context, StatusCodes.Status403Forbidden, ApiCodes.Forbidden);
}

public static class SessionRestrictions
{
    public const string PasswordChange = "password-change";
    public const string SecondFactorEnrolment = "second-factor-enrolment";

    public static string? For(StoredUser user, SecurityOptions security)
    {
        ArgumentNullException.ThrowIfNull(user);
        ArgumentNullException.ThrowIfNull(security);
        if (user.PasswordChangeRequired)
        {
            return PasswordChange;
        }

        return security.RequireSecondFactor && !user.SecondFactorEnabled && !user.SignsInWithSso ? SecondFactorEnrolment : null;
    }

    public static string ProblemCode(string restriction)
        => restriction == PasswordChange ? ApiCodes.PasswordChangeRequired : ApiCodes.SecondFactorEnrolmentRequired;
}

public sealed class AllowedWhileRestricted
{
    public static AllowedWhileRestricted Instance { get; } = new();
}

public sealed class SessionRestrictionMiddleware
{
    private readonly RequestDelegate _next;

    public SessionRestrictionMiddleware(RequestDelegate next)
    {
        ArgumentNullException.ThrowIfNull(next);
        _next = next;
    }

    public Task InvokeAsync(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (context.User.RestrictionOf() is { } restriction
            && context.GetEndpoint() is { } endpoint
            && endpoint.Metadata.GetMetadata<AllowedWhileRestricted>() is null
            && endpoint.Metadata.GetMetadata<Microsoft.AspNetCore.Authorization.IAllowAnonymous>() is null)
        {
            return ApiProblems.WriteAsync(context, StatusCodes.Status403Forbidden, SessionRestrictions.ProblemCode(restriction));
        }

        return _next(context);
    }
}

public sealed class CsrfExempt
{
    public static CsrfExempt Instance { get; } = new();
}

public sealed class CsrfMiddleware
{
    private readonly RequestDelegate _next;

    public CsrfMiddleware(RequestDelegate next)
    {
        ArgumentNullException.ThrowIfNull(next);
        _next = next;
    }

    public static bool IsSafe(string method)
        => HttpMethods.IsGet(method) || HttpMethods.IsHead(method) || HttpMethods.IsOptions(method) || HttpMethods.IsTrace(method);

    public Task InvokeAsync(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (IsSafe(context.Request.Method))
        {
            return _next(context);
        }

        if (string.Equals(context.Request.Headers["Sec-Fetch-Site"].ToString(), "cross-site", StringComparison.OrdinalIgnoreCase))
        {
            return ApiProblems.WriteAsync(context, StatusCodes.Status403Forbidden, ApiCodes.CrossSiteRequest);
        }

        if (context.User.IsSession() && context.GetEndpoint()?.Metadata.GetMetadata<CsrfExempt>() is null)
        {
            var expected = context.Items[SessionCookie.CsrfItemKey] as string;
            var provided = context.Request.Headers[SessionCookie.CsrfHeader].ToString();
            if (expected is null || provided.Length == 0 || !SecureTokens.FixedTimeEquals(expected, provided))
            {
                return ApiProblems.WriteAsync(context, StatusCodes.Status403Forbidden, ApiCodes.CsrfTokenInvalid);
            }
        }

        return _next(context);
    }
}
