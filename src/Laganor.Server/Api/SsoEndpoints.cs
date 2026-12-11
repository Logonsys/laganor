using System.Text.Json.Nodes;
using Laganor.Core.Configuration;
using Laganor.Core.Identity;
using Laganor.Core.Secrets;
using Laganor.Persistence;
using Laganor.Persistence.Settings;
using Laganor.Server.Identity;
using Microsoft.Extensions.Options;

namespace Laganor.Server.Api;

public sealed record SsoButtonDto(string DisplayName);

public sealed record SignInOptionsDto(string PasswordSignIn)
{
    public SsoButtonDto? Sso { get; init; }
}

public sealed record SignOutDto
{
    public string? ProviderSignOutUrl { get; init; }
}

public sealed record SsoRoleMappingDto(string Group, UserRole Role);

public sealed record SsoSettingsDto(
    bool Enabled,
    string DisplayName,
    string Issuer,
    string ClientId,
    string Scopes,
    string UserNameClaim,
    string DisplayNameClaim,
    string GroupsClaim,
    IReadOnlyList<SsoRoleMappingDto> RoleMappings,
    string RoleSource,
    bool CreateUsers,
    string PasswordSignIn,
    IReadOnlyList<SecretStateDto> Secrets,
    string RedirectUri,
    string SignOutRedirectUri,
    long Version)
{
    public UserRole? DefaultRole { get; init; }
}

public sealed record SsoSettingsRequest
{
    public bool? Enabled { get; init; }

    public string? DisplayName { get; init; }

    public string? Issuer { get; init; }

    public string? ClientId { get; init; }

    public string? Scopes { get; init; }

    public string? UserNameClaim { get; init; }

    public string? DisplayNameClaim { get; init; }

    public string? GroupsClaim { get; init; }

    public IReadOnlyList<SsoRoleMappingDto>? RoleMappings { get; init; }

    public string? RoleSource { get; init; }

    public UserRole? DefaultRole { get; init; }

    public bool? ClearDefaultRole { get; init; }

    public bool? CreateUsers { get; init; }

    public string? PasswordSignIn { get; init; }

    public IReadOnlyDictionary<string, string>? Secrets { get; init; }

    public IReadOnlyDictionary<string, ExternalSecretReferenceRequest>? SecretReferences { get; init; }
}

public sealed record SsoTestDto(bool Ok)
{
    public string? Issuer { get; init; }

    public string? AuthorizationEndpoint { get; init; }

    public string? TokenEndpoint { get; init; }

    public string? EndSessionEndpoint { get; init; }

    public int SigningKeys { get; init; }

    public IReadOnlyList<string> Algorithms { get; init; } = [];

    public string? ErrorCode { get; init; }

    public string? ErrorMessage { get; init; }

    public string? ErrorFix { get; init; }
}

public static class SsoEndpoints
{
    public const string ClientSecretField = "client-secret";
    public const string SettingsTarget = "settings";

    private static readonly string[] _secretFields = [ClientSecretField];

    public static void Map(RouteGroupBuilder api)
    {
        ArgumentNullException.ThrowIfNull(api);
        var auth = api.MapGroup("/auth");
        auth.MapGet("/sign-in-options", SignInOptions)
            .AllowAnonymous()
            .Returns<SignInOptionsDto>("GetSignInOptions");
        auth.MapGet("/sso/start", StartAsync)
            .AllowAnonymous()
            .RequireRateLimiting(RateLimitPolicies.Authentication)
            .WithName("StartSingleSignOn")
            .Produces(StatusCodes.Status302Found);
        auth.MapGet("/sso/callback", CallbackAsync)
            .AllowAnonymous()
            .RequireRateLimiting(RateLimitPolicies.Authentication)
            .WithName("CompleteSingleSignOn")
            .Produces(StatusCodes.Status302Found);

        var settings = api.MapGroup("/settings/sso").RequireAuthorization(Policies.Administer);
        settings.MapGet("/", GetAsync).Returns<SsoSettingsDto>("GetSsoSettings");
        settings.MapPut("/", UpdateAsync).Returns<SsoSettingsDto>("UpdateSsoSettings");
        settings.MapPost("/test", TestAsync).Returns<SsoTestDto>("TestSsoSettings");
    }

    private static SignInOptionsDto SignInOptions(IOptionsMonitor<LaganorOptions> options)
    {
        var sso = options.CurrentValue.Sso;
        return sso.Enabled
            ? new SignInOptionsDto(sso.PasswordSignIn) { Sso = new SsoButtonDto(sso.DisplayName) }
            : new SignInOptionsDto(SsoPasswordSignIn.Everyone);
    }

    private static async Task<IResult> StartAsync(HttpContext context, string? returnTo, SsoService sso)
    {
        context.Response.Headers.CacheControl = "no-store";
        return TypedResults.Redirect(await sso.StartAsync(context, returnTo).ConfigureAwait(false));
    }

    private static async Task<IResult> CallbackAsync(HttpContext context, string? code, string? state, string? error, SsoService sso)
    {
        context.Response.Headers.CacheControl = "no-store";
        return TypedResults.Redirect(await sso.CompleteAsync(context, code, state, error).ConfigureAwait(false));
    }

    private static async Task<IResult> GetAsync(HttpContext context, ISettingsRepository settings, ISecretStore secrets)
    {
        var value = await settings.GetAsync(SettingsSections.Sso, context.RequestAborted).ConfigureAwait(false);
        ETags.Set(context.Response, value.Version);
        return TypedResults.Ok(Dto(context.Request, value.Value, value.Version, secrets));
    }

    private static async Task<IResult> UpdateAsync(HttpContext context, SsoSettingsRequest? body, ISettingsRepository settings, ISecretStore secrets, AuditWriter audit)
    {
        var request = EndpointSupport.Require(body);
        var version = ETags.RequireIfMatch(context.Request);
        var before = await settings.GetAsync(SettingsSections.Sso, context.RequestAborted).ConfigureAwait(false);
        var value = Merge(before.Value, request);
        ValidateSecrets(context, request);
        var errors = SettingsSections.Sso.ValidateValue(value);
        if (errors.Count > 0)
        {
            throw new ApiException(StatusCodes.Status400BadRequest, ApiCodes.ValidationFailed, [.. errors.Select(e => (e.Field, e.Code))]);
        }

        var updated = await EndpointSupport.AuditedAsync(
                context,
                audit,
                "settings.updated",
                SettingsTarget,
                SettingsSections.Sso.Name,
                async () =>
                {
                    var stored = await settings.UpdateAsync(SettingsSections.Sso, value, version, context.RequestAborted).ConfigureAwait(false);
                    ApplySecrets(secrets, request);
                    return stored;
                },
                v => new JsonObject
                {
                    ["version"] = v.Version,
                    ["changes"] = SettingsChanges.Describe(before.Value, v.Value),
                    ["secrets"] = new JsonArray([.. ChangedSecrets(request).Select(s => JsonValue.Create(s))]),
                })
            .ConfigureAwait(false);
        ETags.Set(context.Response, updated.Version);
        return TypedResults.Ok(Dto(context.Request, updated.Value, updated.Version, secrets));
    }

    private static async Task<IResult> TestAsync(HttpContext context, SsoSettingsRequest? body, ISettingsRepository settings, SsoProviderClient provider, AuditWriter audit)
    {
        var request = EndpointSupport.Require(body);
        var current = await settings.GetAsync(SettingsSections.Sso, context.RequestAborted).ConfigureAwait(false);
        var value = Merge(current.Value, request);
        if (string.IsNullOrWhiteSpace(value.Issuer) || SsoIssuer.Problem(value.Issuer) is { } problem)
        {
            throw ApiException.Validation("issuer", string.IsNullOrWhiteSpace(value.Issuer) ? ValidationCodes.Required : SsoIssuer.Problem(value.Issuer)!);
        }

        SsoTestDto result;
        try
        {
            var metadata = await provider.DiscoverFreshAsync(value.Issuer, context.RequestAborted).ConfigureAwait(false);
            result = new SsoTestDto(true)
            {
                Issuer = metadata.Issuer,
                AuthorizationEndpoint = metadata.AuthorizationEndpoint,
                TokenEndpoint = metadata.TokenEndpoint,
                EndSessionEndpoint = metadata.EndSessionEndpoint,
                SigningKeys = metadata.SigningKeys.Count,
                Algorithms = metadata.SigningAlgorithms,
            };
        }
        catch (SsoException ex)
        {
            result = new SsoTestDto(false)
            {
                ErrorCode = ex.Code,
                ErrorMessage = ApiText.Find(ex.Code) ?? ex.Code,
                ErrorFix = ApiText.Find(ex.Code + ".fix"),
            };
        }

        await EndpointSupport.AuditAsync(
                context,
                audit,
                "sso.tested",
                SettingsTarget,
                SettingsSections.Sso.Name,
                new JsonObject { ["ok"] = result.Ok, ["error"] = result.ErrorCode },
                result.Ok ? Persistence.Audit.AuditOutcome.Success : Persistence.Audit.AuditOutcome.Failure)
            .ConfigureAwait(false);
        return TypedResults.Ok(result);
    }

    private static SsoOptions Merge(SsoOptions current, SsoSettingsRequest request)
    {
        var value = new SsoOptions
        {
            Enabled = request.Enabled ?? current.Enabled,
            DisplayName = request.DisplayName?.Trim() ?? current.DisplayName,
            Issuer = request.Issuer?.Trim() ?? current.Issuer,
            ClientId = request.ClientId?.Trim() ?? current.ClientId,
            Scopes = request.Scopes?.Trim() ?? current.Scopes,
            UserNameClaim = request.UserNameClaim?.Trim() ?? current.UserNameClaim,
            DisplayNameClaim = request.DisplayNameClaim?.Trim() ?? current.DisplayNameClaim,
            GroupsClaim = request.GroupsClaim?.Trim() ?? current.GroupsClaim,
            RoleMappings = request.RoleMappings is { } mappings ? [.. mappings.Select(m => new SsoRoleMapping(m.Group?.Trim() ?? "", m.Role))] : [.. current.RoleMappings],
            RoleSource = request.RoleSource ?? current.RoleSource,
            DefaultRole = request.ClearDefaultRole == true ? null : request.DefaultRole ?? current.DefaultRole,
            CreateUsers = request.CreateUsers ?? current.CreateUsers,
            PasswordSignIn = request.PasswordSignIn ?? current.PasswordSignIn,
        };
        return value;
    }

    private static void ValidateSecrets(HttpContext context, SsoSettingsRequest request)
    {
        var errors = new List<(string Field, string Code)>();
        foreach (var (field, secret) in request.Secrets ?? new Dictionary<string, string>())
        {
            if (!_secretFields.Contains(field, StringComparer.Ordinal))
            {
                errors.Add(("secrets." + field, ValidationCodes.InvalidFormat));
            }
            else if (secret.Length > 4096 || secret.Any(char.IsControl))
            {
                errors.Add(("secrets." + field, ValidationCodes.InvalidFormat));
            }
        }

        if (errors.Count > 0)
        {
            throw new ApiException(StatusCodes.Status400BadRequest, ApiCodes.ValidationFailed, errors);
        }

        ExternalSecretBinding.Validate(context, request.SecretReferences, _secretFields, request.Secrets);
    }

    private static void ApplySecrets(ISecretStore secrets, SsoSettingsRequest request)
    {
        if (request.Secrets?.TryGetValue(ClientSecretField, out var secret) == true)
        {
            if (secret.Length == 0)
            {
                secrets.Delete(SsoOptions.ClientSecretName);
            }
            else
            {
                secrets.SetString(SsoOptions.ClientSecretName, secret);
            }
        }

        ExternalSecretBinding.Apply(secrets, request.SecretReferences, _ => SsoOptions.ClientSecretName);
    }

    private static IEnumerable<string> ChangedSecrets(SsoSettingsRequest request)
        => (request.Secrets?.Keys ?? []).Concat(request.SecretReferences?.Keys ?? []).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal);

    private static SsoSettingsDto Dto(HttpRequest request, SsoOptions value, long version, ISecretStore secrets)
        => new(
            value.Enabled,
            value.DisplayName,
            value.Issuer,
            value.ClientId,
            value.Scopes,
            value.UserNameClaim,
            value.DisplayNameClaim,
            value.GroupsClaim,
            [.. value.RoleMappings.Select(m => new SsoRoleMappingDto(m.Group, m.Role))],
            value.RoleSource,
            value.CreateUsers,
            value.PasswordSignIn,
            [ExternalSecretBinding.State(secrets, ClientSecretField, SsoOptions.ClientSecretName)],
            SsoService.RedirectUri(request),
            request.Scheme + Uri.SchemeDelimiter + request.Host.Value + request.PathBase.Value + SsoService.SignInPage,
            version)
        {
            DefaultRole = value.DefaultRole,
        };
}
