using System.Net;
using System.Text.Json;
using Laganor.Core.Configuration;
using Laganor.Core.Secrets;
using Laganor.Persistence.Audit;
using Laganor.Server.Identity;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.Tokens;
using Xunit;

namespace Laganor.Server.Tests;

public sealed class SsoTests : IAsyncLifetime
{
    private readonly FakeIdentityProvider _idp = new();
    private LaganorFactory _factory = null!;
    private ApiSession _admin = null!;

    public async ValueTask InitializeAsync()
    {
        _factory = new LaganorFactory().WithServices(services => services
            .AddHttpClient(SsoProviderClient.HttpClientName)
            .ConfigurePrimaryHttpMessageHandler(() => _idp)
            .SetHandlerLifetime(Timeout.InfiniteTimeSpan));
        _admin = await _factory.CompleteSetupAsync();
        await ConfigureAsync(new
        {
            enabled = true,
            displayName = "Contoso",
            issuer = _idp.Issuer,
            clientId = FakeIdentityProvider.ClientId,
            roleMappings = new object[] { new { group = "backup-admins", role = "administrator" }, new { group = "backup-operators", role = "operator" }, new { group = "auditors", role = "viewer" } },
            secrets = new Dictionary<string, string> { ["client-secret"] = FakeIdentityProvider.ClientSecret },
        });
    }

    public async ValueTask DisposeAsync()
    {
        _admin.Dispose();
        await _factory.DisposeAsync();
        _idp.Dispose();
    }

    [Fact]
    public async Task APersonOfAMappedGroupIsCreatedSignedInAndSentBackWhereTheyStarted()
    {
        var (location, session) = await SignInAsync(Claims("s-1", "ayse", "Ayse Demir", "backup-operators"), returnTo: "/sources/erp");

        Assert.Equal("/sources/erp", location);
        var me = await session.JsonAsync("/api/v1/auth/me");
        Assert.Equal("ayse", me.GetProperty("user").GetProperty("userName").GetString());
        Assert.Equal("Ayse Demir", me.GetProperty("user").GetProperty("displayName").GetString());
        Assert.Equal("operator", me.GetProperty("effectiveRole").GetString());
        Assert.Equal("sso", me.GetProperty("user").GetProperty("signIn").GetString());
        Assert.Equal("session", me.GetProperty("authenticationMethod").GetString());
        Assert.Equal("Basic", _idp.LastClientAuthorization?.Split(' ')[0]);

        var audit = await _factory.AuditAsync();
        Assert.Contains(audit, r => r.Action == AuditActions.UserCreated && r.Actor.Name == "sso" && r.Detail!.Contains("\"signIn\":\"sso\"", StringComparison.Ordinal));
        var signedIn = Assert.Single(audit, r => r.Action == AuditActions.SignIn && r.Outcome == AuditOutcome.Success && r.Actor.Name == "ayse");
        Assert.Contains("\"method\":\"sso\"", signedIn.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheRoleFollowsTheGroupsOnEverySignInAndPasswordsDoNotApplyToSsoUsers()
    {
        await SignInAsync(Claims("s-2", "mehmet", "Mehmet", "auditors"));
        var (_, session) = await SignInAsync(Claims("s-2", "mehmet-renamed", "Mehmet Aydin", "auditors", "backup-operators"));

        var me = await session.JsonAsync("/api/v1/auth/me");
        session.Csrf = me.GetProperty("csrfToken").GetString();
        Assert.Equal("operator", me.GetProperty("effectiveRole").GetString());
        Assert.Equal("mehmet", me.GetProperty("user").GetProperty("userName").GetString());
        Assert.Equal("Mehmet Aydin", me.GetProperty("user").GetProperty("displayName").GetString());
        Assert.Contains(await _factory.AuditAsync(), r => r.Action == AuditActions.UserRoleChanged && r.Actor.Name == "sso" && r.Detail!.Contains("\"to\":\"operator\"", StringComparison.Ordinal));

        using var anonymous = _factory.Anonymous();
        using var password = await anonymous.PostAsync("/api/v1/auth/sign-in", new { userName = "mehmet", password = "" });
        Assert.NotEqual(HttpStatusCode.OK, password.StatusCode);
        var id = me.GetProperty("user").GetProperty("id").GetString()!;
        var user = await _admin.GetAsync($"/api/v1/users/{id}");
        using var reset = await _admin.PostAsync($"/api/v1/users/{id}/reset-password", new { newPassword = "A-Long-New-Password-42" }, user.Headers.ETag?.ToString());
        Assert.Equal("identity.user-signs-in-with-sso", await reset.Code());
        using var enrol = await session.PostAsync("/api/v1/auth/second-factor/enrolment");
        Assert.Equal("identity.user-signs-in-with-sso", await enrol.Code());
    }

    [Fact]
    public async Task EveryFlawInTheReplyOrTheTokenRefusesTheSignInWithItsReason()
    {
        var foreign = new RsaSecurityKey(System.Security.Cryptography.RSA.Create(2048)) { KeyId = "key-1" };
        var cases = new (string Code, Dictionary<string, object> Claims, Func<FakeIdentityProvider, Dictionary<string, object>, string>? Sign)[]
        {
            ("sso.token-invalid", With(Claims("x", "x", "x", "auditors"), "nonce", "another-nonce"), null),
            ("sso.token-invalid", With(Claims("x", "x", "x", "auditors"), "aud", "another-client"), null),
            ("sso.token-invalid", With(Claims("x", "x", "x", "auditors"), "iss", "https:" + "/" + "/evil.test"), null),
            ("sso.token-invalid", With(Claims("x", "x", "x", "auditors"), "exp", _factory.Time.GetUtcNow().AddMinutes(-3).ToUnixTimeSeconds()), null),
            ("sso.token-invalid", With(With(Claims("x", "x", "x", "auditors"), "aud", new[] { FakeIdentityProvider.ClientId, "other" }), "azp", "other"), null),
            ("sso.token-invalid", Claims("x", "x", "x", "auditors"), (_, c) => FakeIdentityProvider.SignWith(foreign, SecurityAlgorithms.RsaSha256, c)),
            ("sso.token-invalid", Claims("x", "x", "x", "auditors"), (_, c) => FakeIdentityProvider.SignWith(new SymmetricSecurityKey(new byte[32]), SecurityAlgorithms.HmacSha256, c)),
            ("sso.token-invalid", Claims("x", "x", "x", "auditors"), (_, c) => Unsigned(c)),
            ("sso.no-role", Claims("s-9", "nobody", "No Body", "marketing"), null),
            ("sso.user-name-missing", Without(Claims("s-10", "x", "x", "auditors"), "preferred_username"), null),
            ("sso.user-name-invalid", Claims("s-11", "has space", "x", "auditors"), null),
            ("sso.user-name-taken", Claims("s-12", "admin", "Impostor", "backup-admins"), null),
        };

        foreach (var (code, claims, sign) in cases)
        {
            var (location, session) = await SignInAsync(claims, sign: sign);
            Assert.True(location == "/sign-in?sso-error=" + code, code + " -> " + location);
            Assert.Null(session.Cookie);
        }

        Assert.DoesNotContain(await _factory.AuditAsync(), r => r.Action == AuditActions.SignIn && r.Outcome == AuditOutcome.Success && r.Actor.Name != "admin");
    }

    [Fact]
    public async Task AStateThatIsForeignReusedOrExpiredIsRefused()
    {
        using var anonymous = _factory.Anonymous();
        var (authorize, binding) = await StartAsync(anonymous, "/");
        var state = Query(authorize, "state");
        var code = _idp.Authorize(authorize, Claims("s-20", "zeynep", "Zeynep", "auditors"));

        Assert.Equal("/sign-in?sso-error=sso.state-invalid", await CallbackAsync(anonymous, code, state, binding: "someone-elses-browser"));
        Assert.Equal("/sign-in?sso-error=sso.state-invalid", await CallbackAsync(anonymous, code, state, binding));

        var (again, againBinding) = await StartAsync(anonymous, "/");
        var againCode = _idp.Authorize(again, Claims("s-20", "zeynep", "Zeynep", "auditors"));
        _factory.Time.Advance(SsoPendingSignIns.Lifetime + TimeSpan.FromSeconds(1));
        Assert.Equal("/sign-in?sso-error=sso.state-invalid", await CallbackAsync(anonymous, againCode, Query(again, "state"), againBinding));

        var (refused, refusedBinding) = await StartAsync(anonymous, "/");
        Assert.Equal("/sign-in?sso-error=sso.provider-error", await CallbackAsync(anonymous, null, Query(refused, "state"), refusedBinding, error: "access_denied"));
        Assert.Equal(0, _idp.TokenRequests);
    }

    [Theory]
    [InlineData("/sources/erp", "/sources/erp")]
    [InlineData("/" + "/evil.test/x", "/")]
    [InlineData("/\\evil.test", "/")]
    [InlineData("https:" + "/" + "/evil.test", "/")]
    [InlineData("/api/v1/auth/me", "/")]
    [InlineData("/sign-in?x=1", "/")]
    public void OnlyAPathOfTheConsoleIsAcceptedAsTheReturnAddress(string requested, string expected)
        => Assert.Equal(expected, SsoService.SafeReturnTo(requested));

    [Fact]
    public async Task PasswordSignInCanBeLimitedToAdministratorsAndUsersNeedNotBeCreated()
    {
        using (var operatorUser = await _admin.PostAsync("/api/v1/users", new { userName = "oper", role = "operator", password = TestPasswords.Other }))
        {
            Assert.Equal(HttpStatusCode.Created, operatorUser.StatusCode);
        }

        await ConfigureAsync(new { passwordSignIn = "administrators", createUsers = false });

        using var anonymous = _factory.Anonymous();
        using (var refused = await anonymous.PostAsync("/api/v1/auth/sign-in", new { userName = "oper", password = TestPasswords.Other }))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, refused.StatusCode);
        }

        using var stillAdmin = await _factory.SignInAsync("admin", TestPasswords.Admin);
        var options = await anonymous.JsonAsync("/api/v1/auth/sign-in-options");
        Assert.Equal("administrators", options.GetProperty("passwordSignIn").GetString());
        Assert.Equal("Contoso", options.GetProperty("sso").GetProperty("displayName").GetString());

        var (location, _) = await SignInAsync(Claims("s-30", "newcomer", "New Comer", "backup-operators"));
        Assert.Equal("/sign-in?sso-error=sso.user-not-provisioned", location);

        await ConfigureAsync(new { passwordSignIn = "nobody" });
        using (var adminRefused = await anonymous.PostAsync("/api/v1/auth/sign-in", new { userName = "admin", password = TestPasswords.Admin }))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, adminRefused.StatusCode);
        }

        Assert.Equal("nobody", (await anonymous.JsonAsync("/api/v1/auth/sign-in-options")).GetProperty("passwordSignIn").GetString());
    }

    [Fact]
    public async Task TheLastAdministratorIsNotDemotedByTheProvider()
    {
        await SignInAsync(Claims("s-40", "boss", "Boss", "backup-admins"));
        var users = await _admin.JsonAsync("/api/v1/users");
        foreach (var user in users.GetProperty("items").EnumerateArray().Where(u => u.GetProperty("userName").GetString() == "admin"))
        {
            using var disabled = await _admin.PostAsync($"/api/v1/users/{user.GetProperty("id").GetString()}/disable", null, "\"" + user.GetProperty("version").GetInt64() + "\"");
            Assert.Equal(HttpStatusCode.OK, disabled.StatusCode);
        }

        var (location, _) = await SignInAsync(Claims("s-40", "boss", "Boss", "auditors"));
        Assert.Equal("/sign-in?sso-error=sso.role-change-refused", location);
    }

    [Fact]
    public async Task TheSettingsKeepTheClientSecretInTheVaultAndShowTheAddressesToRegister()
    {
        using var response = await _admin.GetAsync("/api/v1/settings/sso");
        var text = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        var settings = JsonElement.Parse(text);

        Assert.DoesNotContain(FakeIdentityProvider.ClientSecret, text, StringComparison.Ordinal);
        Assert.True(settings.GetProperty("secrets")[0].GetProperty("set").GetBoolean());
        Assert.Equal("https:" + "/" + "/localhost/api/v1/auth/sso/callback", settings.GetProperty("redirectUri").GetString());
        Assert.Equal("https:" + "/" + "/localhost/sign-in", settings.GetProperty("signOutRedirectUri").GetString());
        Assert.Equal(FakeIdentityProvider.ClientSecret, _factory.Service<ISecretStore>().GetString(SsoOptions.ClientSecretName));
        await using (var database = new FileStream(Path.Combine(_factory.Private, "laganor.db"), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        using (var reader = new StreamReader(database))
        {
            Assert.DoesNotContain(FakeIdentityProvider.ClientSecret, await reader.ReadToEndAsync(TestContext.Current.CancellationToken), StringComparison.Ordinal);
        }

        var etag = response.Headers.ETag!.ToString();
        using var insecure = await _admin.PutAsync("/api/v1/settings/sso", new { issuer = "http:" + "/" + "/idp.example.com", scopes = "profile" }, etag);
        var errors = Errors(await insecure.Body());
        Assert.Contains(("sso.issuer", "sso.issuer-insecure"), errors);
        Assert.Contains(("sso.scopes", "sso.openid-scope-missing"), errors);
        using var noMapping = await _admin.PutAsync("/api/v1/settings/sso", new { roleMappings = Array.Empty<object>() }, etag);
        Assert.Contains(("sso.roleMappings", "sso.role-mapping-required"), Errors(await noMapping.Body()));

        var exported = await _admin.JsonAsync("/api/v1/configuration/export");
        Assert.Contains(exported.GetProperty("secretNames").EnumerateArray(), n => n.GetString() == SsoOptions.ClientSecretName);
    }

    [Fact]
    public async Task TheTestReadsTheProviderAndNamesWhatIsWrong()
    {
        using var ok = await _admin.PostAsync("/api/v1/settings/sso/test", new { });
        var result = await ok.Body();
        Assert.True(result.GetProperty("ok").GetBoolean());
        Assert.Equal(1, result.GetProperty("signingKeys").GetInt32());
        Assert.EndsWith("/protocol/openid-connect/logout", result.GetProperty("endSessionEndpoint").GetString(), StringComparison.Ordinal);

        _idp.DiscoveryIssuer = "https:" + "/" + "/someone-else.test";
        using var mismatch = await _admin.PostAsync("/api/v1/settings/sso/test", new { });
        var refused = await mismatch.Body();
        Assert.False(refused.GetProperty("ok").GetBoolean());
        Assert.Equal("sso.issuer-mismatch", refused.GetProperty("errorCode").GetString());
        Assert.False(string.IsNullOrEmpty(refused.GetProperty("errorFix").GetString()));

        _idp.DiscoveryIssuer = null;
        _idp.Unreachable = true;
        using var down = await _admin.PostAsync("/api/v1/settings/sso/test", new { });
        Assert.Equal("sso.provider-unreachable", (await down.Body()).GetProperty("errorCode").GetString());
    }

    [Fact]
    public async Task SigningOutOfAnSsoSessionNamesTheProviderSignOutAddress()
    {
        var (_, session) = await SignInAsync(Claims("s-50", "leyla", "Leyla", "auditors"));
        var me = await session.JsonAsync("/api/v1/auth/me");
        session.Csrf = me.GetProperty("csrfToken").GetString();

        using var signedOut = await session.PostAsync("/api/v1/auth/sign-out");
        var url = (await signedOut.Body()).GetProperty("providerSignOutUrl").GetString()!;
        Assert.StartsWith(_idp.Issuer + "/protocol/openid-connect/logout?", url, StringComparison.Ordinal);
        Assert.Equal(FakeIdentityProvider.ClientId, Query(url, "client_id"));
        Assert.Equal("https:" + "/" + "/localhost/sign-in", Query(url, "post_logout_redirect_uri"));

        using var adminOut = await _admin.PostAsync("/api/v1/auth/sign-out");
        Assert.False((await adminOut.Body()).TryGetProperty("providerSignOutUrl", out _));
    }

    private Dictionary<string, object> Claims(string subject, string userName, string name, params string[] groups)
        => _idp.Claims(_factory.Time.GetUtcNow(), subject, userName, name, groups);

    private static Dictionary<string, object> With(Dictionary<string, object> claims, string name, object value)
    {
        claims[name] = value;
        return claims;
    }

    private static Dictionary<string, object> Without(Dictionary<string, object> claims, string name)
    {
        claims.Remove(name);
        return claims;
    }

    private static string Unsigned(Dictionary<string, object> claims)
        => Base64UrlEncoder.Encode("{\"alg\":\"none\",\"typ\":\"JWT\"}") + "." + Base64UrlEncoder.Encode(JsonSerializer.Serialize(claims)) + ".";

    private async Task ConfigureAsync(object change)
    {
        using var current = await _admin.GetAsync("/api/v1/settings/sso");
        using var updated = await _admin.PutAsync("/api/v1/settings/sso", change, current.Headers.ETag!.ToString());
        Assert.True(updated.StatusCode == HttpStatusCode.OK, await updated.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
    }

    private async Task<(string Location, ApiSession Session)> SignInAsync(
        Dictionary<string, object> claims,
        string returnTo = "/",
        Func<FakeIdentityProvider, Dictionary<string, object>, string>? sign = null)
    {
        var session = _factory.Anonymous();
        var (authorize, binding) = await StartAsync(session, returnTo);
        var code = _idp.Authorize(authorize, claims, sign);
        var location = await CallbackAsync(session, code, Query(authorize, "state"), binding);
        return (location, session);
    }

    private static async Task<(string Authorize, string Binding)> StartAsync(ApiSession session, string returnTo)
    {
        using var start = await session.GetAsync("/api/v1/auth/sso/start?returnTo=" + Uri.EscapeDataString(returnTo));
        Assert.Equal(HttpStatusCode.Redirect, start.StatusCode);
        var cookie = start.Headers.GetValues("Set-Cookie").Single(c => c.StartsWith(SsoPendingSignIns.BindingCookie + "=", StringComparison.Ordinal));
        Assert.Contains("samesite=lax", cookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("httponly", cookie, StringComparison.OrdinalIgnoreCase);
        return (start.Headers.Location!.ToString(), cookie[(SsoPendingSignIns.BindingCookie.Length + 1)..].Split(';')[0]);
    }

    private static async Task<string> CallbackAsync(ApiSession session, string? code, string state, string binding, string? error = null)
    {
        var query = "state=" + Uri.EscapeDataString(state) + (code is null ? "" : "&code=" + Uri.EscapeDataString(code)) + (error is null ? "" : "&error=" + error);
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/v1/auth/sso/callback?" + query);
        request.Headers.Add("Cookie", SsoPendingSignIns.BindingCookie + "=" + binding);
        using var response = await session.Client.SendAsync(request, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        if (response.Headers.TryGetValues("Set-Cookie", out var cookies)
            && cookies.FirstOrDefault(c => c.StartsWith(SessionCookie.Name + "=", StringComparison.Ordinal)) is { } sessionCookie)
        {
            session.Cookie = sessionCookie[(SessionCookie.Name.Length + 1)..].Split(';')[0];
        }

        return response.Headers.Location!.ToString();
    }

    private static List<(string?, string?)> Errors(JsonElement body)
        => [.. body.GetProperty("errors").EnumerateArray().Select(e => (e.GetProperty("field").GetString(), e.GetProperty("code").GetString()))];

    private static string Query(string url, string name)
        => Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(new Uri(url).Query)[name].ToString();
}
