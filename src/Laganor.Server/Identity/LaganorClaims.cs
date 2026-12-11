using System.Buffers.Text;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using Laganor.Core.Identity;
using Laganor.Persistence.Audit;
using Microsoft.AspNetCore.Authorization;

namespace Laganor.Server.Identity;

public static class LaganorClaims
{
    public const string AuthMethod = "laganor:auth";
    public const string SessionId = "laganor:sid";
    public const string TokenId = "laganor:tid";
    public const string Restriction = "laganor:restricted";
    public const string SessionMethod = "session";
    public const string TokenMethod = "token";
    public const string SsoMethod = "sso";
    public const string PasswordSignIn = "password";

    public static string? UserId(this ClaimsPrincipal principal)
    {
        ArgumentNullException.ThrowIfNull(principal);
        return principal.FindFirstValue(ClaimTypes.NameIdentifier);
    }

    public static string RequireUserId(this ClaimsPrincipal principal)
        => principal.UserId() ?? throw new InvalidOperationException("The request is not authenticated.");

    public static string? UserName(this ClaimsPrincipal principal)
    {
        ArgumentNullException.ThrowIfNull(principal);
        return principal.FindFirstValue(ClaimTypes.Name);
    }

    public static UserRole? Role(this ClaimsPrincipal principal)
    {
        ArgumentNullException.ThrowIfNull(principal);
        return UserRoles.TryParse(principal.FindFirstValue(ClaimTypes.Role), out var role) ? role : null;
    }

    public static bool IsSession(this ClaimsPrincipal principal)
    {
        ArgumentNullException.ThrowIfNull(principal);
        return principal.FindFirstValue(AuthMethod) == SessionMethod;
    }

    public static string? RestrictionOf(this ClaimsPrincipal principal)
    {
        ArgumentNullException.ThrowIfNull(principal);
        return principal.FindFirstValue(Restriction);
    }

    public static string? SessionIdOf(this ClaimsPrincipal principal)
    {
        ArgumentNullException.ThrowIfNull(principal);
        return principal.FindFirstValue(SessionId);
    }

    public static AuditActor Actor(this ClaimsPrincipal principal)
    {
        ArgumentNullException.ThrowIfNull(principal);
        return principal.UserId() is { } id
            ? new AuditActor(id, principal.UserName() ?? id)
            : AuditIdentity.Anonymous;
    }

    public static ClaimsPrincipal Create(string scheme, string userId, string userName, UserRole role, string method, string? sessionId, string? tokenId, string? restriction = null)
    {
        var claims = new List<Claim>
        {
            new(ClaimTypes.NameIdentifier, userId),
            new(ClaimTypes.Name, userName),
            new(ClaimTypes.Role, role.Name()),
            new(AuthMethod, method),
        };
        if (sessionId is not null)
        {
            claims.Add(new Claim(SessionId, sessionId));
        }

        if (tokenId is not null)
        {
            claims.Add(new Claim(TokenId, tokenId));
        }

        if (restriction is not null)
        {
            claims.Add(new Claim(Restriction, restriction));
        }

        return new ClaimsPrincipal(new ClaimsIdentity(claims, scheme, ClaimTypes.Name, ClaimTypes.Role));
    }
}

public static class AuditIdentity
{
    public static AuditActor Anonymous { get; } = new(null, "anonymous");

    public static AuditActor LocalCommand(string osUser) => new(null, $"local:{osUser}");
}

public static class Policies
{
    public const string Read = "laganor.read";
    public const string Operate = "laganor.operate";
    public const string Administer = "laganor.administer";
    public const string Session = "laganor.session";

    public static void Add(AuthorizationOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        var authenticated = new AuthorizationPolicyBuilder(AuthenticationSchemes.Default).RequireAuthenticatedUser().Build();
        options.DefaultPolicy = authenticated;
        options.AddPolicy(Read, RolePolicy(UserRole.Viewer));
        options.AddPolicy(Operate, RolePolicy(UserRole.Operator));
        options.AddPolicy(Administer, RolePolicy(UserRole.Administrator));
        options.AddPolicy(Session, new AuthorizationPolicyBuilder(AuthenticationSchemes.Default)
            .RequireAuthenticatedUser()
            .RequireAssertion(c => c.User.IsSession())
            .Build());
    }

    public static AuthorizationPolicy RolePolicy(UserRole minimum)
        => new AuthorizationPolicyBuilder(AuthenticationSchemes.Default)
            .RequireAuthenticatedUser()
            .RequireAssertion(c => c.User.Role() is { } role && role.Includes(minimum))
            .Build();
}

public static class AuthenticationSchemes
{
    public const string Default = "laganor";
    public const string Session = "laganor-session";
    public const string Token = "laganor-token";
}

public static class SessionCookie
{
    public const string Name = "__Host-laganor-session";
    public const string CsrfHeader = "X-CSRF-Token";
    public const string CsrfItemKey = "laganor.csrf";

    private static readonly byte[] _csrfLabel = Encoding.ASCII.GetBytes("Laganor CSRF v1");

    public static CookieOptions Options() => new()
    {
        HttpOnly = true,
        Secure = true,
        SameSite = SameSiteMode.Strict,
        Path = "/",
        IsEssential = true,
    };

    public static void Write(HttpResponse response, string token)
    {
        ArgumentNullException.ThrowIfNull(response);
        response.Cookies.Append(Name, token, Options());
    }

    public static void Clear(HttpResponse response)
    {
        ArgumentNullException.ThrowIfNull(response);
        response.Cookies.Delete(Name, Options());
    }

    public static string CsrfToken(string sessionToken)
    {
        ArgumentNullException.ThrowIfNull(sessionToken);
        var key = Encoding.UTF8.GetBytes(sessionToken);
        try
        {
            return Base64Url.EncodeToString(HMACSHA256.HashData(key, _csrfLabel));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
        }
    }
}
