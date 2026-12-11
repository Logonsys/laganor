using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Laganor.Persistence.Audit;
using Laganor.Core.Configuration;
using Laganor.Core.Identity;
using Laganor.Core.Secrets;
using Laganor.Persistence;
using Laganor.Persistence.Identity;
using IdentityErrors = Laganor.Persistence.Identity.IdentityErrors;
using Microsoft.Extensions.Options;

namespace Laganor.Server.Identity;

public sealed partial class SsoService
{
    public const string CallbackPath = "/api/v1/auth/sso/callback";
    public const string SignInPage = "/sign-in";
    public const string ErrorParameter = "sso-error";

    private readonly IOptionsMonitor<LaganorOptions> _settings;
    private readonly SsoProviderClient _provider;
    private readonly SsoPendingSignIns _pending;
    private readonly IUserStore _users;
    private readonly ISecretStore _secrets;
    private readonly SignInService _signIn;
    private readonly AuditWriter _audit;
    private readonly ILogger<SsoService> _logger;

    public SsoService(
        IOptionsMonitor<LaganorOptions> settings,
        SsoProviderClient provider,
        SsoPendingSignIns pending,
        IUserStore users,
        ISecretStore secrets,
        SignInService signIn,
        AuditWriter audit,
        ILogger<SsoService> logger)
    {
        _settings = settings;
        _provider = provider;
        _pending = pending;
        _users = users;
        _secrets = secrets;
        _signIn = signIn;
        _audit = audit;
        _logger = logger;
    }

    public static string RedirectUri(HttpRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        return request.Scheme + Uri.SchemeDelimiter + request.Host.Value + request.PathBase.Value + CallbackPath;
    }

    public static string SafeReturnTo(string? value)
    {
        if (string.IsNullOrEmpty(value) || value.Length > 1024 || value[0] != '/' || value.Length > 1 && (value[1] == '/' || value[1] == '\\')
            || value.Any(char.IsControl) || value.StartsWith("/api/", StringComparison.OrdinalIgnoreCase)
            || value.StartsWith(SignInPage, StringComparison.OrdinalIgnoreCase))
        {
            return "/";
        }

        return value;
    }

    public static string ErrorRedirect(string code) => SignInPage + "?" + ErrorParameter + "=" + Uri.EscapeDataString(code);

    public async Task<string> StartAsync(HttpContext context, string? returnTo)
    {
        ArgumentNullException.ThrowIfNull(context);
        var sso = _settings.CurrentValue.Sso;
        if (!sso.Enabled)
        {
            return ErrorRedirect(SsoErrors.NotEnabled);
        }

        SsoProviderMetadata metadata;
        try
        {
            metadata = await _provider.DiscoverAsync(sso.Issuer, refresh: false, context.RequestAborted).ConfigureAwait(false);
        }
        catch (SsoException ex)
        {
            LogStartFailed(ex.Code);
            await AuditFailureAsync(context, ex.Code).ConfigureAwait(false);
            return ErrorRedirect(ex.Code);
        }

        var nonce = SecureTokens.NewToken();
        var verifier = SecureTokens.NewToken() + SecureTokens.NewToken();
        var challenge = Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
        var redirectUri = RedirectUri(context.Request);
        var (state, binding) = _pending.Add(metadata.Issuer, sso.ClientId, redirectUri, nonce, verifier, SafeReturnTo(returnTo));
        context.Response.Cookies.Append(SsoPendingSignIns.BindingCookie, binding, SsoPendingSignIns.BindingOptions());
        var query = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            ["response_type"] = "code",
            ["client_id"] = sso.ClientId,
            ["redirect_uri"] = redirectUri,
            ["scope"] = string.Join(' ', sso.Scopes.Split(' ', StringSplitOptions.RemoveEmptyEntries).Distinct(StringComparer.Ordinal)),
            ["state"] = state,
            ["nonce"] = nonce,
            ["code_challenge"] = challenge,
            ["code_challenge_method"] = "S256",
        };
        return Microsoft.AspNetCore.WebUtilities.QueryHelpers.AddQueryString(metadata.AuthorizationEndpoint, query);
    }

    public async Task<string> CompleteAsync(HttpContext context, string? code, string? state, string? error)
    {
        ArgumentNullException.ThrowIfNull(context);
        var binding = context.Request.Cookies.TryGetValue(SsoPendingSignIns.BindingCookie, out var value) ? value : null;
        context.Response.Cookies.Delete(SsoPendingSignIns.BindingCookie, SsoPendingSignIns.BindingOptions());
        var pending = _pending.Take(state, binding);
        try
        {
            if (pending is null)
            {
                throw new SsoException(SsoErrors.StateInvalid, "The sign-in was not started in this browser, was already used or has expired.");
            }

            if (error is not null)
            {
                throw new SsoException(SsoErrors.ProviderError, "The identity provider refused the sign-in.");
            }

            var sso = _settings.CurrentValue.Sso;
            if (!sso.Enabled)
            {
                throw new SsoException(SsoErrors.NotEnabled, "Single sign-on is switched off.");
            }

            if (string.IsNullOrEmpty(code) || code.Length > 4096)
            {
                throw new SsoException(SsoErrors.ProviderError, "The identity provider returned no code.");
            }

            if (!string.Equals(SsoProviderClient.NormalizeIssuer(pending.Issuer), SsoProviderClient.NormalizeIssuer(sso.Issuer), StringComparison.Ordinal)
                || !string.Equals(pending.ClientId, sso.ClientId, StringComparison.Ordinal))
            {
                throw new SsoException(SsoErrors.StateInvalid, "The single sign-on settings changed during the sign-in.");
            }

            var metadata = await _provider.DiscoverAsync(sso.Issuer, refresh: false, context.RequestAborted).ConfigureAwait(false);
            var secret = ClientSecret();
            var idToken = await _provider.RedeemCodeAsync(metadata, sso.ClientId, secret, code, pending.RedirectUri, pending.CodeVerifier, context.RequestAborted)
                .ConfigureAwait(false);
            SsoIdentity identity;
            try
            {
                identity = await _provider.ValidateAsync(metadata, idToken, sso.ClientId, pending.Nonce, context.RequestAborted).ConfigureAwait(false);
            }
            catch (SsoException ex) when (ex.Code == SsoErrors.TokenInvalid)
            {
                var refreshed = await _provider.DiscoverAsync(sso.Issuer, refresh: true, context.RequestAborted).ConfigureAwait(false);
                if (refreshed.SigningKeys.Count == metadata.SigningKeys.Count && refreshed.SigningKeys.All(k => metadata.SigningKeys.Any(m => m.KeyId == k.KeyId)))
                {
                    throw;
                }

                identity = await _provider.ValidateAsync(refreshed, idToken, sso.ClientId, pending.Nonce, context.RequestAborted).ConfigureAwait(false);
            }

            var user = await ResolveUserAsync(context, sso, identity).ConfigureAwait(false);
            await _signIn.CompleteSingleSignOnAsync(context, user).ConfigureAwait(false);
            return pending.ReturnTo;
        }
        catch (SsoException ex)
        {
            LogCallbackFailed(ex.Code, ex.Message);
            await AuditFailureAsync(context, ex.Code).ConfigureAwait(false);
            return ErrorRedirect(ex.Code);
        }
    }

    public async Task<string?> ProviderSignOutUrlAsync(HttpContext context, StoredUser user)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(user);
        var sso = _settings.CurrentValue.Sso;
        if (!user.SignsInWithSso || !sso.Enabled)
        {
            return null;
        }

        try
        {
            var metadata = await _provider.DiscoverAsync(sso.Issuer, refresh: false, context.RequestAborted).ConfigureAwait(false);
            if (metadata.EndSessionEndpoint is null)
            {
                return null;
            }

            var request = context.Request;
            return Microsoft.AspNetCore.WebUtilities.QueryHelpers.AddQueryString(
                metadata.EndSessionEndpoint,
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["client_id"] = sso.ClientId,
                    ["post_logout_redirect_uri"] = request.Scheme + Uri.SchemeDelimiter + request.Host.Value + request.PathBase.Value + SignInPage,
                });
        }
        catch (SsoException)
        {
            return null;
        }
    }

    private async Task<StoredUser> ResolveUserAsync(HttpContext context, SsoOptions sso, SsoIdentity identity)
    {
        var ct = context.RequestAborted;
        var external = new ExternalIdentity(SsoProviderClient.NormalizeIssuer(identity.Issuer), identity.Subject);
        var groups = SsoProviderClient.Values(identity, sso.GroupsClaim);
        var displayName = SsoProviderClient.Text(identity, sso.DisplayNameClaim) ?? "";
        var mappedRole = sso.RoleFor(groups);
        var existing = await _users.FindByExternalAsync(external, ct).ConfigureAwait(false);
        if (existing is null)
        {
            if (!sso.CreateUsers)
            {
                throw new SsoException(SsoErrors.UserNotProvisioned, "No Laganor user is linked to this person and users are not created automatically.");
            }

            var userName = SsoProviderClient.Text(identity, sso.UserNameClaim);
            if (string.IsNullOrWhiteSpace(userName))
            {
                throw new SsoException(SsoErrors.UserNameMissing, "The identity token does not carry the user name claim.");
            }

            if (!UserNames.IsValid(userName))
            {
                throw new SsoException(SsoErrors.UserNameInvalid, "The user name from the identity provider is not a valid Laganor user name.");
            }

            var role = mappedRole ?? throw new SsoException(SsoErrors.NoRole, "None of the groups of this person grants a Laganor role.");
            try
            {
                var created = await _users.CreateExternalAsync(new NewUser(userName, displayName.Length == 0 ? null : displayName, role), external, ct).ConfigureAwait(false);
                await _audit.WriteAsync(
                        context,
                        AuditActions.UserCreated,
                        AuditOutcome.Success,
                        new AuditActor(null, LaganorClaims.SsoMethod),
                        AuditActions.UserTarget,
                        created.Id,
                        new JsonObject { ["role"] = role.Name(), ["signIn"] = LaganorClaims.SsoMethod })
                    .ConfigureAwait(false);
                return created;
            }
            catch (PersistenceException ex) when (ex.Code == IdentityErrors.UserNameTaken)
            {
                throw new SsoException(SsoErrors.UserNameTaken, "A Laganor user with this user name already exists and is not linked to this person.", ex);
            }
            catch (PersistenceValidationException ex)
            {
                throw new SsoException(SsoErrors.UserNameInvalid, "The user name from the identity provider is not a valid Laganor user name.", ex);
            }
        }

        if (!existing.Enabled)
        {
            throw new SsoException(SsoErrors.UserDisabled, "The Laganor user of this person is switched off.");
        }

        UserRole? newRole = null;
        if (sso.RoleSource == SsoRoleSources.Provider)
        {
            var role = mappedRole ?? throw new SsoException(SsoErrors.NoRole, "None of the groups of this person grants a Laganor role.");
            newRole = role == existing.Role ? null : role;
        }

        if (newRole is null && (displayName.Length == 0 || displayName == existing.DisplayName))
        {
            return existing;
        }

        try
        {
            var updated = await _users.UpdateFromProviderAsync(existing.Id, displayName, newRole, ct).ConfigureAwait(false);
            if (newRole is { } changed)
            {
                await _audit.WriteAsync(
                        context,
                        AuditActions.UserRoleChanged,
                        AuditOutcome.Success,
                        new AuditActor(null, LaganorClaims.SsoMethod),
                        AuditActions.UserTarget,
                        existing.Id,
                        new JsonObject { ["from"] = existing.Role.Name(), ["to"] = changed.Name() })
                    .ConfigureAwait(false);
            }

            return updated;
        }
        catch (PersistenceException ex) when (ex.Code == IdentityErrors.LastAdministrator)
        {
            throw new SsoException(SsoErrors.RoleChangeRefused, "The identity provider no longer grants this person the administrator role, but they are the last administrator.", ex);
        }
    }

    private string? ClientSecret()
    {
        try
        {
            return _secrets.Exists(SsoOptions.ClientSecretName) ? _secrets.GetString(SsoOptions.ClientSecretName) : null;
        }
        catch (SecretVaultException ex)
        {
            throw new SsoException(SsoErrors.ProviderUnreachable, "The client secret of single sign-on could not be read.", ex);
        }
    }

    private Task AuditFailureAsync(HttpContext context, string code)
        => _audit.WriteAsync(context, AuditActions.SignIn, AuditOutcome.Failure, AuditIdentity.Anonymous, detail: new JsonObject { ["method"] = LaganorClaims.SsoMethod, ["reason"] = code });

    private static string Base64Url(byte[] value) => Convert.ToBase64String(value).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    [LoggerMessage(Level = LogLevel.Warning, Message = "Single sign-on could not start: {Code}.")]
    private partial void LogStartFailed(string code);

    [LoggerMessage(Level = LogLevel.Warning, Message = "A single sign-on was refused: {Code}. {Reason}")]
    private partial void LogCallbackFailed(string code, string reason);
}
