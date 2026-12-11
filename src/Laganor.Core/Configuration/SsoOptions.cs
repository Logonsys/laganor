using Laganor.Core.Identity;

namespace Laganor.Core.Configuration;

public static class SsoRoleSources
{
    public const string Provider = "provider";
    public const string Laganor = "laganor";

    public static IReadOnlyList<string> All { get; } = [Provider, Laganor];
}

public static class SsoPasswordSignIn
{
    public const string Everyone = "everyone";
    public const string Administrators = "administrators";
    public const string Nobody = "nobody";

    public static IReadOnlyList<string> All { get; } = [Everyone, Administrators, Nobody];
}

public sealed record SsoRoleMapping(string Group, UserRole Role);

public sealed class SsoOptions
{
    public const string ClientSecretName = "sso-client-secret";
    public const string DefaultScopes = "openid profile email";
    public const string DefaultUserNameClaim = "preferred_username";
    public const string DefaultDisplayNameClaim = "name";
    public const string DefaultGroupsClaim = "groups";
    public const int MaxRoleMappings = 50;

    public bool Enabled { get; set; }

    public string DisplayName { get; set; } = "";

    public string Issuer { get; set; } = "";

    public string ClientId { get; set; } = "";

    public string Scopes { get; set; } = DefaultScopes;

    public string UserNameClaim { get; set; } = DefaultUserNameClaim;

    public string DisplayNameClaim { get; set; } = DefaultDisplayNameClaim;

    public string GroupsClaim { get; set; } = DefaultGroupsClaim;

    public List<SsoRoleMapping> RoleMappings { get; set; } = [];

    public string RoleSource { get; set; } = SsoRoleSources.Provider;

    public UserRole? DefaultRole { get; set; }

    public bool CreateUsers { get; set; } = true;

    public string PasswordSignIn { get; set; } = SsoPasswordSignIn.Everyone;

    public bool PasswordAllowedFor(UserRole role) => !Enabled || PasswordSignIn switch
    {
        SsoPasswordSignIn.Administrators => role == UserRole.Administrator,
        SsoPasswordSignIn.Nobody => false,
        _ => true,
    };

    public UserRole? RoleFor(IReadOnlyCollection<string> groups)
    {
        UserRole? best = null;
        foreach (var mapping in RoleMappings)
        {
            if (groups.Contains(mapping.Group, StringComparer.Ordinal) && (best is null || mapping.Role > best))
            {
                best = mapping.Role;
            }
        }

        return best ?? (RoleSource == SsoRoleSources.Laganor ? DefaultRole : null);
    }
}

public static class SsoValidationCodes
{
    public const string IssuerInvalid = "sso.issuer-invalid";
    public const string IssuerInsecure = "sso.issuer-insecure";
    public const string OpenIdScopeMissing = "sso.openid-scope-missing";
    public const string RoleMappingRequired = "sso.role-mapping-required";
    public const string DuplicateGroup = "sso.duplicate-group";
}

public static class SsoIssuer
{
    public static string? Problem(string value)
    {
        if (!Uri.TryCreate(value.Trim(), UriKind.Absolute, out var issuer)
            || (issuer.Scheme != Uri.UriSchemeHttps && issuer.Scheme != Uri.UriSchemeHttp)
            || !string.IsNullOrEmpty(issuer.Query)
            || !string.IsNullOrEmpty(issuer.Fragment)
            || !string.IsNullOrEmpty(issuer.UserInfo))
        {
            return SsoValidationCodes.IssuerInvalid;
        }

        return issuer.Scheme == Uri.UriSchemeHttp && !issuer.IsLoopback ? SsoValidationCodes.IssuerInsecure : null;
    }
}
