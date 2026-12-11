using System.Net;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Laganor.Core.Configuration;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Protocols;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;

namespace Laganor.Server.Identity;

public static class SsoErrors
{
    public const string NotEnabled = "sso.not-enabled";
    public const string StateInvalid = "sso.state-invalid";
    public const string ProviderError = "sso.provider-error";
    public const string ProviderUnreachable = "sso.provider-unreachable";
    public const string DiscoveryInvalid = "sso.discovery-invalid";
    public const string IssuerMismatch = "sso.issuer-mismatch";
    public const string TokenRejected = "sso.token-rejected";
    public const string TokenInvalid = "sso.token-invalid";
    public const string UserNameMissing = "sso.user-name-missing";
    public const string UserNameInvalid = "sso.user-name-invalid";
    public const string UserNameTaken = "sso.user-name-taken";
    public const string UserNotProvisioned = "sso.user-not-provisioned";
    public const string NoRole = "sso.no-role";
    public const string UserDisabled = "sso.user-disabled";
    public const string RoleChangeRefused = "sso.role-change-refused";

    public static IReadOnlyList<string> SignInCodes { get; } =
    [
        NotEnabled, StateInvalid, ProviderError, ProviderUnreachable, DiscoveryInvalid, IssuerMismatch, TokenRejected, TokenInvalid,
        UserNameMissing, UserNameInvalid, UserNameTaken, UserNotProvisioned, NoRole, UserDisabled, RoleChangeRefused,
    ];
}

public sealed class SsoException : Exception
{
    public SsoException()
    {
    }

    public SsoException(string message)
        : base(message)
    {
    }

    public SsoException(string message, Exception innerException)
        : base(message, innerException)
    {
    }

    public SsoException(string code, string message, Exception? innerException = null)
        : base(message, innerException)
    {
        Code = code;
    }

    public string Code { get; } = SsoErrors.TokenInvalid;
}

public sealed record SsoProviderMetadata(
    string Issuer,
    string AuthorizationEndpoint,
    string TokenEndpoint,
    string? EndSessionEndpoint,
    IReadOnlyList<SecurityKey> SigningKeys,
    IReadOnlyList<string> SigningAlgorithms);

public sealed record SsoIdentity(string Issuer, string Subject, IReadOnlyDictionary<string, JsonElement> Claims);

public sealed class SsoProviderClient
{
    public const string HttpClientName = "laganor-sso";
    public const string DiscoveryPath = "/.well-known/openid-configuration";
    public static readonly TimeSpan ClockSkew = TimeSpan.FromMinutes(2);

    private static readonly string[] _allowedAlgorithms =
    [
        SecurityAlgorithms.RsaSha256, SecurityAlgorithms.RsaSha384, SecurityAlgorithms.RsaSha512,
        SecurityAlgorithms.RsaSsaPssSha256, SecurityAlgorithms.RsaSsaPssSha384, SecurityAlgorithms.RsaSsaPssSha512,
        SecurityAlgorithms.EcdsaSha256, SecurityAlgorithms.EcdsaSha384, SecurityAlgorithms.EcdsaSha512,
    ];

    private readonly IHttpClientFactory _clients;
    private readonly TimeProvider _time;
    private readonly Lock _gate = new();
    private (string Issuer, ConfigurationManager<OpenIdConnectConfiguration> Manager)? _cached;

    public SsoProviderClient(IHttpClientFactory clients, TimeProvider time)
    {
        _clients = clients;
        _time = time;
    }

    public static string NormalizeIssuer(string issuer) => issuer.Trim().TrimEnd('/');

    public Task<SsoProviderMetadata> DiscoverFreshAsync(string issuer, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            _cached = null;
        }

        var normalized = NormalizeIssuer(issuer);
        var retriever = Retriever(normalized);
        return DiscoverAsync(issuer, ct => OpenIdConnectConfigurationRetriever.GetAsync(normalized + DiscoveryPath, retriever, ct), cancellationToken);
    }

    public Task<SsoProviderMetadata> DiscoverAsync(string issuer, bool refresh, CancellationToken cancellationToken)
    {
        var manager = Manager(issuer);
        if (refresh)
        {
            manager.RequestRefresh();
        }

        return DiscoverAsync(issuer, manager.GetConfigurationAsync, cancellationToken);
    }

    private static async Task<SsoProviderMetadata> DiscoverAsync(string issuer, Func<CancellationToken, Task<OpenIdConnectConfiguration>> read, CancellationToken cancellationToken)
    {
        OpenIdConnectConfiguration configuration;
        try
        {
            configuration = await read(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (IsUnreachable(ex))
        {
            throw new SsoException(SsoErrors.ProviderUnreachable, "The identity provider could not be reached.", ex);
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException or JsonException or HttpRequestException)
        {
            throw new SsoException(SsoErrors.DiscoveryInvalid, "The discovery document of the identity provider could not be read.", ex);
        }

        if (!string.Equals(NormalizeIssuer(configuration.Issuer ?? ""), NormalizeIssuer(issuer), StringComparison.Ordinal))
        {
            throw new SsoException(SsoErrors.IssuerMismatch, "The identity provider names a different issuer than the one configured.");
        }

        if (string.IsNullOrEmpty(configuration.AuthorizationEndpoint) || string.IsNullOrEmpty(configuration.TokenEndpoint) || configuration.SigningKeys.Count == 0)
        {
            throw new SsoException(SsoErrors.DiscoveryInvalid, "The discovery document lacks an endpoint or signing keys.");
        }

        if (!EndpointAllowed(configuration.AuthorizationEndpoint, issuer) || !EndpointAllowed(configuration.TokenEndpoint, issuer)
            || (configuration.EndSessionEndpoint is { Length: > 0 } end && !EndpointAllowed(end, issuer)))
        {
            throw new SsoException(SsoErrors.DiscoveryInvalid, "The discovery document names an endpoint that is not https.");
        }

        return new SsoProviderMetadata(
            configuration.Issuer!,
            configuration.AuthorizationEndpoint,
            configuration.TokenEndpoint,
            string.IsNullOrEmpty(configuration.EndSessionEndpoint) ? null : configuration.EndSessionEndpoint,
            [.. configuration.SigningKeys],
            [.. configuration.IdTokenSigningAlgValuesSupported]);
    }

    public async Task<string> RedeemCodeAsync(SsoProviderMetadata metadata, string clientId, string? clientSecret, string code, string redirectUri, string codeVerifier, CancellationToken cancellationToken)
    {
        var form = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["grant_type"] = "authorization_code",
            ["code"] = code,
            ["redirect_uri"] = redirectUri,
            ["code_verifier"] = codeVerifier,
        };
        using var request = new HttpRequestMessage(HttpMethod.Post, metadata.TokenEndpoint);
        if (clientSecret is { Length: > 0 })
        {
            request.Headers.Authorization = new AuthenticationHeaderValue(
                "Basic",
                Convert.ToBase64String(Encoding.UTF8.GetBytes(Uri.EscapeDataString(clientId) + ":" + Uri.EscapeDataString(clientSecret))));
        }
        else
        {
            form["client_id"] = clientId;
        }

        request.Content = new FormUrlEncodedContent(form);
        request.Headers.Accept.ParseAdd("application/json");
        HttpResponseMessage response;
        try
        {
            response = await _clients.CreateClient(HttpClientName).SendAsync(request, cancellationToken).ConfigureAwait(false);
        }
        catch (HttpRequestException ex)
        {
            throw new SsoException(SsoErrors.ProviderUnreachable, "The token endpoint of the identity provider could not be reached.", ex);
        }

        using (response)
        {
            var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            JsonObject? json;
            try
            {
                json = JsonNode.Parse(body) as JsonObject;
            }
            catch (JsonException ex)
            {
                throw new SsoException(SsoErrors.TokenRejected, $"The token endpoint answered {(int)response.StatusCode} without JSON.", ex);
            }

            if (response.StatusCode != HttpStatusCode.OK || json?["id_token"] is not JsonValue idToken)
            {
                var error = json?["error"] is JsonValue e && e.TryGetValue<string>(out var text) ? text : ((int)response.StatusCode).ToString(System.Globalization.CultureInfo.InvariantCulture);
                throw new SsoException(SsoErrors.TokenRejected, $"The token endpoint refused the code ({SafeErrorText(error)}).");
            }

            return idToken.GetValue<string>();
        }
    }

    public async Task<SsoIdentity> ValidateAsync(SsoProviderMetadata metadata, string idToken, string clientId, string nonce, CancellationToken cancellationToken)
    {
        var handler = new JsonWebTokenHandler { MapInboundClaims = false };
        var parameters = new TokenValidationParameters
        {
            ValidIssuer = metadata.Issuer,
            ValidAudience = clientId,
            IssuerSigningKeys = metadata.SigningKeys,
            ValidAlgorithms = _allowedAlgorithms,
            RequireSignedTokens = true,
            RequireExpirationTime = true,
            ValidateIssuer = true,
            ValidateAudience = true,
            ValidateLifetime = false,
            ValidateIssuerSigningKey = true,
            ClockSkew = ClockSkew,
        };
        var result = await handler.ValidateTokenAsync(idToken, parameters).ConfigureAwait(false);
        if (!result.IsValid || result.SecurityToken is not JsonWebToken token)
        {
            throw new SsoException(SsoErrors.TokenInvalid, $"The identity token failed validation ({result.Exception?.GetType().Name ?? "invalid"}).", result.Exception);
        }

        cancellationToken.ThrowIfCancellationRequested();
        var now = _time.GetUtcNow();
        if (!token.TryGetPayloadValue<long>("exp", out var expires) || DateTimeOffset.FromUnixTimeSeconds(expires) + ClockSkew <= now)
        {
            throw new SsoException(SsoErrors.TokenInvalid, "The identity token has expired.");
        }

        if (token.TryGetPayloadValue<long>("nbf", out var notBefore) && DateTimeOffset.FromUnixTimeSeconds(notBefore) - ClockSkew > now)
        {
            throw new SsoException(SsoErrors.TokenInvalid, "The identity token is not valid yet.");
        }

        if (token.TryGetPayloadValue<long>("iat", out var issued) && DateTimeOffset.FromUnixTimeSeconds(issued) - ClockSkew > now)
        {
            throw new SsoException(SsoErrors.TokenInvalid, "The identity token was issued in the future.");
        }

        if (!token.TryGetPayloadValue<string>("nonce", out var tokenNonce) || !string.Equals(tokenNonce, nonce, StringComparison.Ordinal))
        {
            throw new SsoException(SsoErrors.TokenInvalid, "The identity token does not carry the nonce of this sign-in.");
        }

        var audiences = token.Audiences.ToList();
        token.TryGetPayloadValue<string>("azp", out var authorizedParty);
        if ((audiences.Count > 1 || authorizedParty is not null) && !string.Equals(authorizedParty, clientId, StringComparison.Ordinal))
        {
            throw new SsoException(SsoErrors.TokenInvalid, "The identity token was issued to another client.");
        }

        if (string.IsNullOrEmpty(token.Subject) || token.Subject.Length > 255)
        {
            throw new SsoException(SsoErrors.TokenInvalid, "The identity token has no usable subject.");
        }

        using var payload = JsonDocument.Parse(Base64UrlEncoder.Decode(token.EncodedPayload));
        var claims = payload.RootElement.EnumerateObject().ToDictionary(p => p.Name, p => p.Value.Clone(), StringComparer.Ordinal);
        return new SsoIdentity(metadata.Issuer, token.Subject, claims);
    }

    public static string? Text(SsoIdentity identity, string claim)
    {
        ArgumentNullException.ThrowIfNull(identity);
        return identity.Claims.TryGetValue(claim, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    }

    public static IReadOnlyList<string> Values(SsoIdentity identity, string claim)
    {
        ArgumentNullException.ThrowIfNull(identity);
        if (!identity.Claims.TryGetValue(claim, out var value))
        {
            return [];
        }

        return value.ValueKind switch
        {
            JsonValueKind.Array => [.. value.EnumerateArray().Where(v => v.ValueKind == JsonValueKind.String).Select(v => v.GetString()!)],
            JsonValueKind.String => [value.GetString()!],
            _ => [],
        };
    }

    private static bool IsUnreachable(Exception exception)
    {
        for (var current = exception; current is not null; current = current.InnerException)
        {
            if (current is HttpRequestException or IOException or TaskCanceledException or System.Net.Sockets.SocketException)
            {
                return true;
            }
        }

        return false;
    }

    private static bool EndpointAllowed(string endpoint, string issuer)
        => Uri.TryCreate(endpoint, UriKind.Absolute, out var uri)
           && (uri.Scheme == Uri.UriSchemeHttps || (uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback && Uri.TryCreate(issuer, UriKind.Absolute, out var configured) && configured.IsLoopback));

    private static string SafeErrorText(string error)
        => new([.. error.Where(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '.').Take(64)]);

    private HttpDocumentRetriever Retriever(string normalizedIssuer)
        => new(_clients.CreateClient(HttpClientName)) { RequireHttps = normalizedIssuer.StartsWith(Uri.UriSchemeHttps + Uri.SchemeDelimiter, StringComparison.OrdinalIgnoreCase) };

    private ConfigurationManager<OpenIdConnectConfiguration> Manager(string issuer)
    {
        var normalized = NormalizeIssuer(issuer);
        lock (_gate)
        {
            if (_cached is { } cached && cached.Issuer == normalized)
            {
                return cached.Manager;
            }

            var manager = new ConfigurationManager<OpenIdConnectConfiguration>(
                normalized + DiscoveryPath,
                new OpenIdConnectConfigurationRetriever(),
                Retriever(normalized))
            {
                AutomaticRefreshInterval = TimeSpan.FromHours(12),
                RefreshInterval = TimeSpan.FromMinutes(1),
            };
            _cached = (normalized, manager);
            return manager;
        }
    }
}
