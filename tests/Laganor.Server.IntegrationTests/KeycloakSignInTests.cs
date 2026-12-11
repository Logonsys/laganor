using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Configurations;
using DotNet.Testcontainers.Containers;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Xunit;

namespace Laganor.Server.IntegrationTests;

[Trait("Category", "Integration")]
public sealed partial class KeycloakSignInTests : IAsyncLifetime
{
    private const string Image = "quay.io/keycloak/keycloak:26.8.2";
    private const string Realm = "corp";
    private const string ClientId = "laganor-console";
    private const string AdminPassword = "admin-password-for-integration-1";
    private const string AysePassword = "Ayse-Keycloak-Pass-1";
    private const string InternPassword = "Intern-Keycloak-Pass-1";

    private readonly string _runId = Guid.NewGuid().ToString("N")[..12];
    private readonly string _root;
    private readonly string _clientSecret = "it-secret-" + Guid.NewGuid().ToString("N");
    private IContainer? _keycloak;

    public KeycloakSignInTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "laganor-sso-it-" + _runId);
    }

    private string Issuer => "http:" + "/" + "/localhost:" + _keycloak!.GetMappedPublicPort(8080) + "/realms/" + Realm;

    public async ValueTask InitializeAsync()
    {
        Directory.CreateDirectory(_root);
        TestcontainersSettings.ResourceReaperEnabled = false;
        _keycloak = new ContainerBuilder(Image)
            .WithName("laganor-sso-it-" + _runId)
            .WithLabel("laganor.tests", "server-sso")
            .WithEnvironment("KC_BOOTSTRAP_ADMIN_USERNAME", "kc-admin")
            .WithEnvironment("KC_BOOTSTRAP_ADMIN_PASSWORD", "kc-admin-" + _runId)
            .WithResourceMapping(Encoding.UTF8.GetBytes(RealmDocument()), FilePath.Of("/opt/keycloak/data/import/corp-realm.json"))
            .WithCommand("start-dev", "--import-realm")
            .WithPortBinding(8080, true)
            .WithWaitStrategy(Wait.ForUnixContainer().UntilHttpRequestIsSucceeded(r => r.ForPort(8080).ForPath("/realms/" + Realm + "/.well-known/openid-configuration")))
            .Build();
        await _keycloak.StartAsync(TestContext.Current.CancellationToken);
    }

    public async ValueTask DisposeAsync()
    {
        if (_keycloak is not null)
        {
            await _keycloak.DisposeAsync();
        }

        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        for (var attempt = 0; attempt < 5 && Directory.Exists(_root); attempt++)
        {
            try
            {
                Directory.Delete(_root, recursive: true);
            }
            catch (IOException)
            {
                await Task.Delay(300);
            }
            catch (UnauthorizedAccessException)
            {
                await Task.Delay(300);
            }
        }
    }

    [Fact]
    public async Task APersonSignsInThroughKeycloakAndGetsTheRoleOfTheirGroup()
    {
        await using var factory = new Factory(Path.Combine(_root, "home"));
        using var laganor = factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new UriBuilder(Uri.UriSchemeHttps, "localhost").Uri, HandleCookies = false, AllowAutoRedirect = false });
        var admin = await SetUpAsync(laganor);

        var test = await SendAsync(laganor, HttpMethod.Post, "/api/v1/settings/sso/test", admin, new { }, _adminCsrf);
        Assert.True(test.GetProperty("ok").GetBoolean(), test.ToString());
        Assert.Equal(Issuer, test.GetProperty("issuer").GetString());

        var ayse = await SignInThroughKeycloakAsync(laganor, "ayse", AysePassword, "/sources");
        Assert.Equal("/sources", ayse.Location);
        var me = await SendAsync(laganor, HttpMethod.Get, "/api/v1/auth/me", ayse.Cookie, null);
        Assert.Equal("ayse", me.GetProperty("user").GetProperty("userName").GetString());
        Assert.Equal("Ayse Demir", me.GetProperty("user").GetProperty("displayName").GetString());
        Assert.Equal("operator", me.GetProperty("effectiveRole").GetString());
        Assert.Equal("sso", me.GetProperty("user").GetProperty("signIn").GetString());

        var signOut = await SendAsync(laganor, HttpMethod.Post, "/api/v1/auth/sign-out", ayse.Cookie, null, me.GetProperty("csrfToken").GetString());
        Assert.StartsWith(Issuer + "/protocol/openid-connect/logout?", signOut.GetProperty("providerSignOutUrl").GetString(), StringComparison.Ordinal);

        var intern = await SignInThroughKeycloakAsync(laganor, "intern", InternPassword, "/");
        Assert.Equal("/sign-in?sso-error=sso.no-role", intern.Location);
        Assert.Null(intern.Cookie);

        var again = await SignInThroughKeycloakAsync(laganor, "ayse", AysePassword, "/");
        var sameUser = await SendAsync(laganor, HttpMethod.Get, "/api/v1/auth/me", again.Cookie, null);
        Assert.Equal(me.GetProperty("user").GetProperty("id").GetString(), sameUser.GetProperty("user").GetProperty("id").GetString());
    }

    private async Task<string> SetUpAsync(HttpClient laganor)
    {
        var home = Path.Combine(_root, "home");
        var token = (await File.ReadAllTextAsync(Path.Combine(home, "private", "setup-token"), TestContext.Current.CancellationToken)).Trim();
        using (var setup = await laganor.PostAsync("/api/v1/setup", Json(new { token, userName = "admin", password = AdminPassword }), TestContext.Current.CancellationToken))
        {
            Assert.Equal(HttpStatusCode.Created, setup.StatusCode);
        }

        using var signIn = await laganor.PostAsync("/api/v1/auth/sign-in", Json(new { userName = "admin", password = AdminPassword }), TestContext.Current.CancellationToken);
        var cookie = SessionCookie(signIn) ?? throw new InvalidOperationException("No session.");
        var csrf = JsonElement.Parse(await signIn.Content.ReadAsStringAsync(TestContext.Current.CancellationToken)).GetProperty("csrfToken").GetString();
        using var current = new HttpRequestMessage(HttpMethod.Get, "/api/v1/settings/sso");
        current.Headers.Add("Cookie", "__Host-laganor-session=" + cookie);
        using var currentResponse = await laganor.SendAsync(current, TestContext.Current.CancellationToken);
        using var update = new HttpRequestMessage(HttpMethod.Put, "/api/v1/settings/sso")
        {
            Content = Json(new
            {
                enabled = true,
                displayName = "Corporate Keycloak",
                issuer = Issuer,
                clientId = ClientId,
                roleMappings = new object[] { new { group = "backup-operators", role = "operator" } },
                secrets = new Dictionary<string, string> { ["client-secret"] = _clientSecret },
            }),
        };
        update.Headers.Add("Cookie", "__Host-laganor-session=" + cookie);
        update.Headers.Add("X-CSRF-Token", csrf);
        update.Headers.TryAddWithoutValidation("If-Match", currentResponse.Headers.ETag!.ToString());
        using var updated = await laganor.SendAsync(update, TestContext.Current.CancellationToken);
        Assert.True(updated.StatusCode == HttpStatusCode.OK, await updated.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        _adminCsrf = csrf;
        return cookie;
    }

    private string? _adminCsrf;

    private static async Task<(string Location, string? Cookie)> SignInThroughKeycloakAsync(HttpClient laganor, string userName, string password, string returnTo)
    {
        using var start = await laganor.GetAsync("/api/v1/auth/sso/start?returnTo=" + Uri.EscapeDataString(returnTo), TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Redirect, start.StatusCode);
        var binding = start.Headers.GetValues("Set-Cookie").Single(c => c.StartsWith("__Host-laganor-sso=", StringComparison.Ordinal)).Split(';')[0];

        using var browser = new HttpClient(new HttpClientHandler { UseCookies = false, AllowAutoRedirect = false });
        using var form = await browser.GetAsync(start.Headers.Location, TestContext.Current.CancellationToken);
        var keycloakCookies = string.Join("; ", form.Headers.TryGetValues("Set-Cookie", out var set) ? set.Select(c => c.Split(';')[0]) : []);
        var html = await form.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        var action = WebUtility.HtmlDecode(FormAction().Match(html).Groups[1].Value);
        Assert.False(string.IsNullOrEmpty(action), html[..Math.Min(html.Length, 400)]);
        using var post = new HttpRequestMessage(HttpMethod.Post, action)
        {
            Content = new FormUrlEncodedContent(new Dictionary<string, string> { ["username"] = userName, ["password"] = password, ["credentialId"] = "" }),
        };
        post.Headers.Add("Cookie", keycloakCookies);
        using var login = await browser.SendAsync(post, TestContext.Current.CancellationToken);
        if (login.StatusCode != HttpStatusCode.Found)
        {
            var page = await login.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
            var message = Regex.Match(page, "kc-feedback-text[^>]*>([^<]+)<|<title>([^<]+)</title>|instruction[^>]*>([^<]+)<");
            Assert.Fail("Keycloak did not accept the sign-in: " + (int)login.StatusCode + " " + message.Value + " cookies=" + string.Join(",", form.Headers.TryGetValues("Set-Cookie", out var c) ? c.Select(x => x.Split(';')[0].Split('=')[0] + (x.Contains("Secure", StringComparison.OrdinalIgnoreCase) ? "(secure)" : "")) : []));
        }
        var callback = login.Headers.Location!;
        Assert.Equal("/api/v1/auth/sso/callback", callback.AbsolutePath);

        using var request = new HttpRequestMessage(HttpMethod.Get, callback.PathAndQuery);
        request.Headers.Add("Cookie", binding);
        using var done = await laganor.SendAsync(request, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Redirect, done.StatusCode);
        return (done.Headers.Location!.ToString(), SessionCookie(done));
    }

    private static async Task<JsonElement> SendAsync(HttpClient laganor, HttpMethod method, string path, string? cookie, object? body, string? csrf = null)
    {
        using var request = new HttpRequestMessage(method, path);
        if (body is not null)
        {
            request.Content = Json(body);
        }

        if (cookie is not null)
        {
            request.Headers.Add("Cookie", "__Host-laganor-session=" + cookie);
        }

        if (csrf is not null)
        {
            request.Headers.Add("X-CSRF-Token", csrf);
        }

        using var response = await laganor.SendAsync(request, TestContext.Current.CancellationToken);
        var text = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        Assert.True(response.IsSuccessStatusCode, path + ": " + (int)response.StatusCode + " " + text);
        return text.Length == 0 ? default : JsonElement.Parse(text);
    }

    private static string? SessionCookie(HttpResponseMessage response)
        => response.Headers.TryGetValues("Set-Cookie", out var cookies)
            ? cookies.Where(c => c.StartsWith("__Host-laganor-session=", StringComparison.Ordinal)).Select(c => c.Split(';')[0]["__Host-laganor-session=".Length..]).FirstOrDefault(v => v.Length > 0)
            : null;

    private static StringContent Json(object body) => new(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");

    private string RealmDocument()
    {
        var callback = "https:" + "/" + "/localhost/api/v1/auth/sso/callback";
        var signOut = "https:" + "/" + "/localhost/sign-in";
        JsonObject User(string name, string first, string last, string password, params string[] groups) => new()
        {
            ["username"] = name,
            ["enabled"] = true,
            ["emailVerified"] = true,
            ["email"] = name + "@corp.example",
            ["firstName"] = first,
            ["lastName"] = last,
            ["credentials"] = new JsonArray(new JsonObject { ["type"] = "password", ["value"] = password, ["temporary"] = false }),
            ["groups"] = new JsonArray([.. groups.Select(g => JsonValue.Create("/" + g))]),
        };
        return new JsonObject
        {
            ["realm"] = Realm,
            ["enabled"] = true,
            ["groups"] = new JsonArray(new JsonObject { ["name"] = "backup-operators" }, new JsonObject { ["name"] = "interns" }),
            ["users"] = new JsonArray(User("ayse", "Ayse", "Demir", AysePassword, "backup-operators"), User("intern", "Ian", "Tern", InternPassword, "interns")),
            ["clients"] = new JsonArray(new JsonObject
            {
                ["clientId"] = ClientId,
                ["enabled"] = true,
                ["publicClient"] = false,
                ["secret"] = _clientSecret,
                ["standardFlowEnabled"] = true,
                ["directAccessGrantsEnabled"] = false,
                ["redirectUris"] = new JsonArray(callback),
                ["attributes"] = new JsonObject { ["pkce.code.challenge.method"] = "S256", ["post.logout.redirect.uris"] = signOut },
                ["protocolMappers"] = new JsonArray(new JsonObject
                {
                    ["name"] = "groups",
                    ["protocol"] = "openid-connect",
                    ["protocolMapper"] = "oidc-group-membership-mapper",
                    ["config"] = new JsonObject { ["claim.name"] = "groups", ["full.path"] = "false", ["id.token.claim"] = "true", ["access.token.claim"] = "true", ["userinfo.token.claim"] = "true" },
                }),
            }),
        }.ToJsonString();
    }

    [GeneratedRegex("<form[^>]*id=\"kc-form-login\"[^>]*action=\"([^\"]+)\"", RegexOptions.IgnoreCase)]
    private static partial Regex FormAction();

    private sealed class Factory(string home) : WebApplicationFactory<Program>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseSetting("Home", home);
            builder.UseSetting("Secrets:Protector", "keyfile");
            builder.UseSetting("Server:Tls:Mode", "none");
            builder.UseSetting("Logging:Console:Format", "off");
        }
    }
}
