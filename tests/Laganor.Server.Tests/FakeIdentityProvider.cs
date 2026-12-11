using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using Xunit;

namespace Laganor.Server.Tests;

internal sealed class IssuedCode
{
    public required string Nonce { get; init; }

    public required string Challenge { get; init; }

    public required string RedirectUri { get; init; }

    public required Dictionary<string, object> Claims { get; init; }

    public Func<FakeIdentityProvider, Dictionary<string, object>, string>? Sign { get; init; }
}

internal sealed class FakeIdentityProvider : HttpMessageHandler
{
    public const string ClientId = "laganor-console";
    public const string ClientSecret = "fake-client-secret-0123456789";

    private readonly ConcurrentDictionary<string, IssuedCode> _codes = new(StringComparer.Ordinal);

    public FakeIdentityProvider(string issuer = "https:" + "/" + "/idp.test/realms/corp")
    {
        Issuer = issuer;
        Key = new RsaSecurityKey(RSA.Create(2048)) { KeyId = "key-1" };
    }

    public string Issuer { get; set; }

    public string? DiscoveryIssuer { get; set; }

    public RsaSecurityKey Key { get; set; }

    public bool Unreachable { get; set; }

    public int TokenRequests { get; private set; }

    public string? LastClientAuthorization { get; private set; }

    public string Authorize(string authorizeUrl, Dictionary<string, object> claims, Func<FakeIdentityProvider, Dictionary<string, object>, string>? sign = null)
    {
        var query = Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(new Uri(authorizeUrl).Query);
        Assert.Equal("code", query["response_type"].ToString());
        Assert.Equal(ClientId, query["client_id"].ToString());
        Assert.Equal("S256", query["code_challenge_method"].ToString());
        Assert.Contains("openid", query["scope"].ToString().Split(' '));
        var code = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
        _codes[code] = new IssuedCode
        {
            Nonce = query["nonce"].ToString(),
            Challenge = query["code_challenge"].ToString(),
            RedirectUri = query["redirect_uri"].ToString(),
            Claims = claims,
            Sign = sign,
        };
        return code;
    }

    public Dictionary<string, object> Claims(DateTimeOffset at, string subject, string userName, string name, params string[] groups)
    {
        var now = at.ToUnixTimeSeconds();
        return new Dictionary<string, object>(StringComparer.Ordinal)
        {
            ["iss"] = Issuer,
            ["sub"] = subject,
            ["aud"] = ClientId,
            ["exp"] = now + 300,
            ["iat"] = now,
            ["preferred_username"] = userName,
            ["name"] = name,
            ["groups"] = groups,
        };
    }

    public static string SignWith(SecurityKey key, string algorithm, Dictionary<string, object> claims)
        => new JsonWebTokenHandler().CreateToken(JsonSerializer.Serialize(claims), new SigningCredentials(key, algorithm));

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (Unreachable)
        {
            throw new HttpRequestException("The fake identity provider is switched off.");
        }

        var path = request.RequestUri!.GetLeftPart(UriPartial.Path);
        if (path == Issuer + "/.well-known/openid-configuration")
        {
            return Json(new JsonObject
            {
                ["issuer"] = DiscoveryIssuer ?? Issuer,
                ["authorization_endpoint"] = Issuer + "/protocol/openid-connect/auth",
                ["token_endpoint"] = Issuer + "/protocol/openid-connect/token",
                ["end_session_endpoint"] = Issuer + "/protocol/openid-connect/logout",
                ["jwks_uri"] = Issuer + "/protocol/openid-connect/certs",
                ["id_token_signing_alg_values_supported"] = new JsonArray("RS256"),
                ["response_types_supported"] = new JsonArray("code"),
                ["subject_types_supported"] = new JsonArray("public"),
            });
        }

        if (path == Issuer + "/protocol/openid-connect/certs")
        {
            var jwk = JsonWebKeyConverter.ConvertFromRSASecurityKey(new RsaSecurityKey(Key.Rsa.ExportParameters(false)) { KeyId = Key.KeyId });
            return Json(new JsonObject
            {
                ["keys"] = new JsonArray(new JsonObject { ["kty"] = "RSA", ["use"] = "sig", ["kid"] = jwk.Kid, ["alg"] = "RS256", ["n"] = jwk.N, ["e"] = jwk.E }),
            });
        }

        if (path == Issuer + "/protocol/openid-connect/token" && request.Method == HttpMethod.Post)
        {
            TokenRequests++;
            LastClientAuthorization = request.Headers.Authorization?.ToString();
            var form = Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(await request.Content!.ReadAsStringAsync(cancellationToken));
            if (!_codes.TryRemove(form["code"].ToString(), out var issued))
            {
                return Error("invalid_grant");
            }

            var verifier = form["code_verifier"].ToString();
            var challenge = Convert.ToBase64String(SHA256.HashData(Encoding.ASCII.GetBytes(verifier))).TrimEnd('=').Replace('+', '-').Replace('/', '_');
            if (challenge != issued.Challenge || form["redirect_uri"].ToString() != issued.RedirectUri)
            {
                return Error("invalid_grant");
            }

            var expected = "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes(ClientId + ":" + ClientSecret));
            if (LastClientAuthorization != expected)
            {
                return Error("invalid_client", HttpStatusCode.Unauthorized);
            }

            var claims = new Dictionary<string, object>(issued.Claims, StringComparer.Ordinal);
            claims.TryAdd("nonce", issued.Nonce);
            var token = issued.Sign is null ? SignWith(Key, SecurityAlgorithms.RsaSha256, claims) : issued.Sign(this, claims);
            return Json(new JsonObject { ["access_token"] = "opaque", ["token_type"] = "Bearer", ["id_token"] = token });
        }

        return new HttpResponseMessage(HttpStatusCode.NotFound);
    }

    private static HttpResponseMessage Json(JsonObject body)
        => new(HttpStatusCode.OK) { Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json") };

    private static HttpResponseMessage Error(string error, HttpStatusCode status = HttpStatusCode.BadRequest)
        => new(status) { Content = new StringContent(new JsonObject { ["error"] = error }.ToJsonString(), Encoding.UTF8, "application/json") };
}
