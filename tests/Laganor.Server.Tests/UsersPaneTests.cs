using System.Net;
using Laganor.Core.Identity;
using Laganor.Server.Identity;
using Microsoft.AspNetCore.Routing;
using Xunit;

namespace Laganor.Server.Tests;

public sealed class UsersPaneTests
{
    private const string Temporary = "temporary-password-for-rita-4";
    private const string Chosen = "rita-chose-this-password-5";

    [Fact]
    public async Task ATemporaryPasswordMustBeChangedBeforeAnythingElse()
    {
        await using var factory = new LaganorFactory();
        using var admin = await factory.CompleteSetupAsync();
        var id = await LaganorFactory.CreateUserAsync(admin, "rita", UserRole.Operator);
        using var current = await admin.GetAsync($"/api/v1/users/{id}");

        using var reset = await admin.PostAsync($"/api/v1/users/{id}/reset-password", new { newPassword = Temporary, changeRequired = true }, current.ETag());
        using var rita = await factory.SignInAsync("rita", Temporary);
        using var blocked = await rita.GetAsync("/api/v1/sources");
        var me = await rita.JsonAsync("/api/v1/auth/me");
        using var changed = await rita.PostAsync("/api/v1/auth/change-password", new { currentPassword = Temporary, newPassword = Chosen });
        rita.Csrf = (await changed.Body()).GetProperty("csrfToken").GetString();
        using var allowed = await rita.GetAsync("/api/v1/sources");

        Assert.Equal(HttpStatusCode.OK, reset.StatusCode);
        Assert.True((await reset.Body()).GetProperty("passwordChangeRequired").GetBoolean());
        Assert.Equal(HttpStatusCode.Forbidden, blocked.StatusCode);
        Assert.Equal("auth.password-change-required", await blocked.Code());
        Assert.Equal("password-change", me.GetProperty("restriction").GetString());
        Assert.Equal(HttpStatusCode.OK, changed.StatusCode);
        Assert.Equal(HttpStatusCode.OK, allowed.StatusCode);
        var audit = await factory.AuditAsync();
        Assert.Contains(audit, a => a.Action == "user.password-reset" && a.Detail!.Contains("\"changeRequired\":true", StringComparison.Ordinal));
        Assert.DoesNotContain(audit, a => (a.Detail ?? "").Contains(Temporary, StringComparison.Ordinal) || (a.Detail ?? "").Contains(Chosen, StringComparison.Ordinal));
        Assert.DoesNotContain(Temporary, factory.Logs.Everything(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ApiOnlyUsersCannotSignInAndGetTokensFromAnAdministratorWithinTheirRole()
    {
        await using var factory = new LaganorFactory();
        using var admin = await factory.CompleteSetupAsync();
        using var withPassword = await admin.PostAsync("/api/v1/users", new { userName = "svc-x", role = "viewer", consoleSignIn = false, password = TestPasswords.Other });
        using var created = await admin.PostAsync("/api/v1/users", new { userName = "svc-monitor", displayName = "Monitoring system", role = "viewer", consoleSignIn = false });
        var service = await created.Body();
        var serviceId = service.GetProperty("id").GetString()!;
        using var anonymous = factory.Anonymous();

        using var signIn = await anonymous.PostAsync("/api/v1/auth/sign-in", new { userName = "svc-monitor", password = TestPasswords.Other });
        using var tooHigh = await admin.PostAsync("/api/v1/tokens", new { name = "grafana", role = "operator", ownerId = serviceId });
        using var token = await admin.PostAsync("/api/v1/tokens", new { name = "Grafana metrics", ownerId = serviceId });
        var tokenBody = await token.Body();
        using var bearer = ApiSession.WithToken(factory.RawClient(), tokenBody.GetProperty("token").GetString()!);
        var me = await bearer.JsonAsync("/api/v1/auth/me");
        using var reset = await admin.PostAsync($"/api/v1/users/{serviceId}/reset-password", new { newPassword = TestPasswords.Other }, created.ETag());
        await LaganorFactory.CreateUserAsync(admin, "ayse", UserRole.Operator);
        using var ayse = await factory.SignInAsync("ayse", TestPasswords.Other);
        using var forOthers = await ayse.PostAsync("/api/v1/tokens", new { name = "sneaky", ownerId = serviceId });

        Assert.Equal([("password", "api.value-not-allowed")], await SourceAndTargetApiTests.Fields(withPassword));
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        Assert.False(service.GetProperty("consoleSignIn").GetBoolean());
        Assert.Equal(HttpStatusCode.Unauthorized, signIn.StatusCode);
        Assert.Equal([("role", "persistence.value-out-of-range")], await SourceAndTargetApiTests.Fields(tooHigh));
        Assert.Equal(HttpStatusCode.Created, token.StatusCode);
        Assert.Equal("svc-monitor", tokenBody.GetProperty("details").GetProperty("ownerName").GetString());
        Assert.Equal("svc-monitor", me.GetProperty("user").GetProperty("userName").GetString());
        Assert.Equal(HttpStatusCode.Conflict, reset.StatusCode);
        Assert.Equal("identity.console-sign-in-disabled", await reset.Code());
        Assert.Equal([("ownerId", "identity.token-owner-invalid")], await SourceAndTargetApiTests.Fields(forOthers));
        Assert.Equal("no-store", token.Headers.CacheControl?.ToString());
    }

    [Fact]
    public async Task AdministratorsSeeEverySessionAndTokenAndEndAUsersSessions()
    {
        await using var factory = new LaganorFactory();
        using var admin = await factory.CompleteSetupAsync();
        var id = await LaganorFactory.CreateUserAsync(admin, "ayse", UserRole.Operator);
        using var ayse = await factory.SignInAsync("ayse", TestPasswords.Other, remote: "10.20.4.31");
        _ = await AuthenticationTests.CreateTokenAsync(ayse, "restore test script");

        var sessions = await admin.JsonAsync("/api/v1/administration/sessions");
        var tokens = await admin.JsonAsync("/api/v1/administration/tokens");
        var users = await admin.JsonAsync("/api/v1/users");
        using var ended = await admin.DeleteAsync($"/api/v1/users/{id}/sessions");
        using var ayseAfter = await ayse.GetAsync("/api/v1/auth/me");

        var ayseSession = sessions.EnumerateArray().Single(s => s.GetProperty("userName").GetString() == "ayse");
        Assert.Equal("10.20.4.31", ayseSession.GetProperty("sourceAddress").GetString());
        Assert.False(ayseSession.GetProperty("current").GetBoolean());
        Assert.True(sessions.EnumerateArray().Single(s => s.GetProperty("userName").GetString() == "admin").GetProperty("current").GetBoolean());
        Assert.Equal("ayse", Assert.Single(tokens.EnumerateArray()).GetProperty("ownerName").GetString());
        var ayseUser = users.GetProperty("items").EnumerateArray().Single(u => u.GetProperty("userName").GetString() == "ayse");
        Assert.Equal(1, ayseUser.GetProperty("activeSessions").GetInt32());
        Assert.Equal("10.20.4.31", ayseUser.GetProperty("lastSignInAddress").GetString());
        Assert.Equal(HttpStatusCode.OK, ended.StatusCode);
        Assert.Equal(1, (await ended.Body()).GetProperty("ended").GetInt32());
        Assert.Equal(HttpStatusCode.Unauthorized, ayseAfter.StatusCode);
        var audit = await factory.AuditAsync();
        Assert.Contains(audit, a => a.Action == "user.sessions-ended" && a.TargetId == id && a.Actor.Name == "admin");
    }

    [Fact]
    public void TheBrowserIsDescribedFromTheUserAgent()
    {
        Assert.Equal(("Edge", "Windows"), Describe("Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36 Edg/131.0.0.0"));
        Assert.Equal(("Chrome", "Android"), Describe("Mozilla/5.0 (Linux; Android 14) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Mobile Safari/537.36"));
        Assert.Equal(("Safari", "iOS"), Describe("Mozilla/5.0 (iPhone; CPU iPhone OS 17_0 like Mac OS X) AppleWebKit/605.1.15 (KHTML, like Gecko) Version/17.0 Mobile/15E148 Safari/604.1"));
        Assert.Equal(("Firefox", "Linux"), Describe("Mozilla/5.0 (X11; Linux x86_64; rv:133.0) Gecko/20100101 Firefox/133.0"));
        Assert.Equal(("curl", null), Describe("curl/8.5.0"));
        Assert.Equal((null, null), Describe(null));
    }

    [Fact]
    public async Task TheRoleTableIsComputedFromThePoliciesOfEveryEndpoint()
    {
        await using var factory = new LaganorFactory();
        using var admin = await factory.CompleteSetupAsync();
        var named = RoleCapabilities.OperationRoles(factory.Service<EndpointDataSource>());
        var listed = RoleCapabilities.Rows.SelectMany(r => r.Operations).Concat(RoleCapabilities.NotShown).ToHashSet(StringComparer.Ordinal);

        Assert.Empty(named.Keys.Where(name => !listed.Contains(name)).Order(StringComparer.Ordinal));
        Assert.Empty(listed.Where(name => !named.ContainsKey(name)).Order(StringComparer.Ordinal));

        var roles = await admin.JsonAsync("/api/v1/administration/roles");
        string Answer(string id, string role) => roles.EnumerateArray().Single(r => r.GetProperty("id").GetString() == id).GetProperty(role).GetString()!;
        Assert.Equal("yes", Answer("see", "viewer"));
        Assert.Equal("no", Answer("run", "viewer"));
        Assert.Equal("yes", Answer("run", "operator"));
        Assert.Equal("yes", Answer("restore-new", "operator"));
        Assert.Equal("no", Answer("restore-replace", "operator"));
        Assert.Equal("no", Answer("keys", "operator"));
        Assert.Equal("own-actions", Answer("audit", "operator"));
        Assert.Equal("no", Answer("audit", "viewer"));
        Assert.Equal("yes", Answer("users", "administrator"));
        Assert.Equal("yes", Answer("own-account", "viewer"));
        Assert.All(roles.EnumerateArray(), r => Assert.Equal("yes", r.GetProperty("administrator").GetString()));
    }

    private static (string?, string?) Describe(string? agent) => (UserAgents.Browser(agent), UserAgents.Platform(agent));
}
