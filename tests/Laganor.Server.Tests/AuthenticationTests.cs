using System.Net;
using Laganor.Core.Configuration;
using Laganor.Core.Identity;
using Laganor.Persistence.Identity;
using Laganor.Persistence.Settings;
using Laganor.Server.Identity;
using Xunit;

namespace Laganor.Server.Tests;

public sealed class AuthenticationTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task SignInSetsAStrictHostOnlySessionCookieAndReturnsACsrfToken()
    {
        await using var factory = new LaganorFactory();
        (await factory.CompleteSetupAsync()).Dispose();
        using var client = factory.RawClient();

        using var response = await client.PostJsonAsync("/api/v1/auth/sign-in", new { userName = "admin", password = TestPasswords.Admin }, Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var cookie = Assert.Single(response.Headers.GetValues("Set-Cookie"));
        Assert.StartsWith(SessionCookie.Name + "=", cookie, StringComparison.Ordinal);
        var attributes = cookie.Split(';').Skip(1).Select(a => a.Trim().ToLowerInvariant()).ToList();
        Assert.Contains("httponly", attributes);
        Assert.Contains("secure", attributes);
        Assert.Contains("samesite=strict", attributes);
        Assert.Contains("path=/", attributes);
        Assert.DoesNotContain(attributes, a => a.StartsWith("domain", StringComparison.Ordinal) || a.StartsWith("expires", StringComparison.Ordinal));
        var body = await response.Body();
        Assert.False(string.IsNullOrEmpty(body.GetProperty("csrfToken").GetString()));
        Assert.Equal("admin", body.GetProperty("user").GetProperty("userName").GetString());
        Assert.False(body.GetProperty("user").TryGetProperty("passwordHash", out _));
    }

    [Fact]
    public async Task WrongPasswordsAndUnknownUsersGetTheSameGenericAnswer()
    {
        await using var factory = new LaganorFactory();
        (await factory.CompleteSetupAsync()).Dispose();
        using var client = factory.Anonymous();

        using var wrong = await client.PostAsync("/api/v1/auth/sign-in", new { userName = "admin", password = "not-the-password-at-all" });
        using var unknown = await client.PostAsync("/api/v1/auth/sign-in", new { userName = "nobody", password = "not-the-password-at-all" });

        Assert.Equal(HttpStatusCode.Unauthorized, wrong.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, unknown.StatusCode);
        Assert.Equal(await wrong.Code(), await unknown.Code());
        Assert.Equal("auth.invalid-credentials", await unknown.Code());
    }

    [Fact]
    public async Task AnUnknownUserStillRunsTheKeyDerivation()
    {
        await using var factory = new LaganorFactory();
        (await factory.CompleteSetupAsync()).Dispose();
        using var client = factory.Anonymous();
        var before = factory.Hasher.DummyVerifications;

        using var response = await client.PostAsync("/api/v1/auth/sign-in", new { userName = "ghost", password = "some-password-value" });

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal(before + 1, factory.Hasher.DummyVerifications);
    }

    [Fact]
    public async Task MeSignOutAndTheCookieStopsWorking()
    {
        await using var factory = new LaganorFactory();
        using var admin = await factory.CompleteSetupAsync();

        var me = await admin.JsonAsync("/api/v1/auth/me");
        using var signOut = await admin.PostAsync("/api/v1/auth/sign-out");
        using var after = await admin.GetAsync("/api/v1/auth/me");

        Assert.Equal("session", me.GetProperty("authenticationMethod").GetString());
        Assert.Equal("administrator", me.GetProperty("effectiveRole").GetString());
        Assert.Equal(admin.Csrf, me.GetProperty("csrfToken").GetString());
        Assert.Equal(HttpStatusCode.OK, signOut.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, after.StatusCode);
        Assert.Equal("auth.authentication-required", await after.Code());
    }

    [Fact]
    public async Task SigningInAgainRotatesTheSessionAndInvalidatesThePreviousCookie()
    {
        await using var factory = new LaganorFactory();
        using var admin = await factory.CompleteSetupAsync();
        var oldCookie = Cookie(factory, admin);

        using var again = await admin.PostAsync("/api/v1/auth/sign-in", new { userName = "admin", password = TestPasswords.Admin });
        var newCookie = Cookie(factory, admin);
        using var withOld = factory.RawClient();
        withOld.DefaultRequestHeaders.Add("Cookie", $"{SessionCookie.Name}={oldCookie}");
        using var oldResponse = await withOld.GetAsync(new Uri("/api/v1/auth/me", UriKind.Relative), Ct);
        using var newResponse = await admin.GetAsync("/api/v1/auth/me");

        Assert.Equal(HttpStatusCode.OK, again.StatusCode);
        Assert.NotEqual(oldCookie, newCookie);
        Assert.Equal(HttpStatusCode.Unauthorized, oldResponse.StatusCode);
        Assert.Equal(HttpStatusCode.OK, newResponse.StatusCode);
    }

    [Fact]
    public async Task SessionsExpireAfterTheIdleTimeout()
    {
        await using var factory = new LaganorFactory();
        using var admin = await factory.CompleteSetupAsync();
        var idle = TimeSpan.FromMinutes(SecurityOptions.DefaultSessionIdleTimeoutMinutes);

        factory.Time.Advance(idle - TimeSpan.FromMinutes(2));
        using var stillValid = await admin.GetAsync("/api/v1/auth/me");
        factory.Time.Advance(idle - TimeSpan.FromMinutes(2));
        using var touchedAgain = await admin.GetAsync("/api/v1/auth/me");
        factory.Time.Advance(idle + TimeSpan.FromMinutes(1));
        using var expired = await admin.GetAsync("/api/v1/auth/me");

        Assert.Equal(HttpStatusCode.OK, stillValid.StatusCode);
        Assert.Equal(HttpStatusCode.OK, touchedAgain.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, expired.StatusCode);
        Assert.Empty((await factory.Service<ISessionStore>().ListAsync(0, 10, Ct)).Items);
    }

    [Fact]
    public async Task SessionsExpireAfterTheAbsoluteTimeoutEvenWhenActive()
    {
        await using var factory = new LaganorFactory();
        using var admin = await factory.CompleteSetupAsync();
        var settings = factory.Service<ISettingsRepository>();
        var current = await settings.GetAsync(SettingsSections.Security, Ct);
        await settings.UpdateAsync(SettingsSections.Security, new SecurityOptions { SessionIdleTimeoutMinutes = 20, SessionAbsoluteTimeoutMinutes = 60 }, current.Version, Ct);

        var statuses = new List<HttpStatusCode>();
        for (var i = 0; i < 4; i++)
        {
            factory.Time.Advance(TimeSpan.FromMinutes(14));
            using var response = await admin.GetAsync("/api/v1/auth/me");
            statuses.Add(response.StatusCode);
        }

        factory.Time.Advance(TimeSpan.FromMinutes(5));
        using var expired = await admin.GetAsync("/api/v1/auth/me");

        Assert.All(statuses, s => Assert.Equal(HttpStatusCode.OK, s));
        Assert.Equal(HttpStatusCode.Unauthorized, expired.StatusCode);
    }

    [Fact]
    public async Task ASessionCanBeListedAndRevoked()
    {
        await using var factory = new LaganorFactory();
        using var first = await factory.CompleteSetupAsync();
        using var second = await factory.SignInAsync("admin", TestPasswords.Admin);

        var sessions = await first.JsonAsync("/api/v1/sessions");
        var other = sessions.EnumerateArray().Single(s => !s.GetProperty("current").GetBoolean()).GetProperty("id").GetString();
        using var revoke = await first.DeleteAsync($"/api/v1/sessions/{other}");
        using var secondAfter = await second.GetAsync("/api/v1/auth/me");
        using var firstAfter = await first.GetAsync("/api/v1/auth/me");

        Assert.Equal(2, sessions.GetArrayLength());
        Assert.Equal(HttpStatusCode.NoContent, revoke.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, secondAfter.StatusCode);
        Assert.Equal(HttpStatusCode.OK, firstAfter.StatusCode);
    }

    [Fact]
    public async Task ChangingThePasswordSignsOutEverywhereAndIssuesAFreshSession()
    {
        await using var factory = new LaganorFactory();
        using var first = await factory.CompleteSetupAsync();
        using var second = await factory.SignInAsync("admin", TestPasswords.Admin);
        var firstCookie = Cookie(factory, first);

        using var wrongCurrent = await first.PostAsync("/api/v1/auth/change-password", new { currentPassword = "wrong-password-here", newPassword = TestPasswords.Other });
        using var weak = await first.PostAsync("/api/v1/auth/change-password", new { currentPassword = TestPasswords.Admin, newPassword = "admin" });
        using var changed = await first.PostAsync("/api/v1/auth/change-password", new { currentPassword = TestPasswords.Admin, newPassword = TestPasswords.Other });
        first.Csrf = (await changed.Body()).GetProperty("csrfToken").GetString();
        using var secondAfter = await second.GetAsync("/api/v1/auth/me");
        using var firstAfter = await first.GetAsync("/api/v1/auth/me");
        using var oldPassword = await factory.Anonymous().PostAsync("/api/v1/auth/sign-in", new { userName = "admin", password = TestPasswords.Admin });

        Assert.Equal(HttpStatusCode.BadRequest, wrongCurrent.StatusCode);
        Assert.Equal("auth.current-password-invalid", await wrongCurrent.Code());
        Assert.Equal(HttpStatusCode.BadRequest, weak.StatusCode);
        Assert.Equal(HttpStatusCode.OK, changed.StatusCode);
        Assert.NotEqual(firstCookie, Cookie(factory, first));
        Assert.Equal(HttpStatusCode.Unauthorized, secondAfter.StatusCode);
        Assert.Equal(HttpStatusCode.OK, firstAfter.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, oldPassword.StatusCode);
        (await factory.SignInAsync("admin", TestPasswords.Other)).Dispose();
    }

    [Fact]
    public async Task UnsafeCookieRequestsNeedTheCsrfTokenButBearerRequestsDoNot()
    {
        await using var factory = new LaganorFactory();
        using var admin = await factory.CompleteSetupAsync();
        var token = await CreateTokenAsync(admin, "automation");
        using var bearer = ApiSession.WithToken(factory.RawClient(), token);

        using var missing = await admin.SendAsync(HttpMethod.Post, "/api/v1/users", new { userName = "x1", role = "viewer", password = TestPasswords.Other }, null, includeCsrf: false);
        var saved = admin.Csrf;
        admin.Csrf = "not-the-token";
        using var wrong = await admin.PostAsync("/api/v1/users", new { userName = "x2", role = "viewer", password = TestPasswords.Other });
        admin.Csrf = saved;
        using var right = await admin.PostAsync("/api/v1/users", new { userName = "x3", role = "viewer", password = TestPasswords.Other });
        using var viaToken = await bearer.PostAsync("/api/v1/users", new { userName = "x4", role = "viewer", password = TestPasswords.Other });
        using var get = await admin.SendAsync(HttpMethod.Get, "/api/v1/users", null, null, includeCsrf: false);

        Assert.Equal(HttpStatusCode.Forbidden, missing.StatusCode);
        Assert.Equal("auth.csrf-token-invalid", await missing.Code());
        Assert.Equal(HttpStatusCode.Forbidden, wrong.StatusCode);
        Assert.Equal(HttpStatusCode.Created, right.StatusCode);
        Assert.Equal(HttpStatusCode.Created, viaToken.StatusCode);
        Assert.Equal(HttpStatusCode.OK, get.StatusCode);
    }

    [Fact]
    public async Task CrossSiteRequestsAndNonJsonBodiesAreRejected()
    {
        await using var factory = new LaganorFactory();
        (await factory.CompleteSetupAsync()).Dispose();
        using var client = factory.RawClient();

        using var crossSite = new HttpRequestMessage(HttpMethod.Post, "/api/v1/auth/sign-in") { Content = TestJson.Content(new { userName = "admin", password = TestPasswords.Admin }) };
        crossSite.Headers.Add("Sec-Fetch-Site", "cross-site");
        using var crossSiteResponse = await client.SendAsync(crossSite, Ct);
        using var form = await client.PostAsync(
            new Uri("/api/v1/auth/sign-in", UriKind.Relative),
            new FormUrlEncodedContent([new("userName", "admin"), new("password", TestPasswords.Admin)]),
            Ct);

        Assert.Equal(HttpStatusCode.Forbidden, crossSiteResponse.StatusCode);
        Assert.Equal("auth.cross-site-request", await crossSiteResponse.Code());
        Assert.Equal(HttpStatusCode.UnsupportedMediaType, form.StatusCode);
        Assert.Equal("api.unsupported-media-type", await form.Code());
        Assert.False(form.Headers.Contains("Set-Cookie"));
    }

    [Fact]
    public async Task AWeakerStoredHashIsUpgradedOnSuccessfulSignIn()
    {
        await using var factory = new LaganorFactory();
        using var admin = await factory.CompleteSetupAsync();
        var users = factory.Service<IUserStore>();
        var id = (await users.FindCredentialByNameAsync("admin", Ct))!.User.Id;
        await users.SetPasswordAsync(id, new Pbkdf2PasswordHasher(500).Hash(TestPasswords.Admin), null, Ct);

        (await factory.SignInAsync("admin", TestPasswords.Admin)).Dispose();

        var stored = (await users.GetCredentialAsync(id, Ct))!.PasswordHash;
        Assert.True(Pbkdf2PasswordHasher.TryParse(stored, out var iterations, out _, out _));
        Assert.Equal(factory.Hasher.Iterations, iterations);
        Assert.StartsWith("pbkdf2-sha512$1$", stored, StringComparison.Ordinal);
    }

    [Fact]
    public async Task DisabledUsersCannotSignInAndLoseTheirSessions()
    {
        await using var factory = new LaganorFactory();
        using var admin = await factory.CompleteSetupAsync();
        var id = await LaganorFactory.CreateUserAsync(admin, "olivia", UserRole.Operator);
        using var olivia = await factory.SignInAsync("olivia", TestPasswords.Other);
        using var current = await admin.GetAsync($"/api/v1/users/{id}");

        using var disable = await admin.PostAsync($"/api/v1/users/{id}/disable", null, current.ETag());
        using var after = await olivia.GetAsync("/api/v1/auth/me");
        using var signIn = await factory.Anonymous().PostAsync("/api/v1/auth/sign-in", new { userName = "olivia", password = TestPasswords.Other });

        Assert.Equal(HttpStatusCode.OK, disable.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, after.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, signIn.StatusCode);
    }

    [Fact]
    public async Task RepeatedFailuresLockTheAccountProgressivelyAndTheLockExpires()
    {
        await using var factory = new LaganorFactory();
        using var admin = await factory.CompleteSetupAsync();
        await LaganorFactory.CreateUserAsync(admin, "victor", UserRole.Viewer);
        var settings = factory.Service<ISettingsRepository>();
        var current = await settings.GetAsync(SettingsSections.Security, Ct);
        await settings.UpdateAsync(SettingsSections.Security, new SecurityOptions { LockoutThreshold = 3, LockoutBaseSeconds = 60, LockoutMaxSeconds = 600 }, current.Version, Ct);
        using var client = factory.Anonymous();

        async Task<HttpStatusCode> Attempt(string password)
        {
            using var response = await client.PostAsync("/api/v1/auth/sign-in", new { userName = "victor", password });
            return response.StatusCode;
        }

        for (var i = 0; i < 3; i++)
        {
            Assert.Equal(HttpStatusCode.Unauthorized, await Attempt("wrong-password-attempt"));
        }

        var lockedFirst = await Attempt(TestPasswords.Other);
        factory.Time.Advance(TimeSpan.FromSeconds(61));
        for (var i = 0; i < 3; i++)
        {
            Assert.Equal(HttpStatusCode.Unauthorized, await Attempt("wrong-password-attempt"));
        }

        factory.Time.Advance(TimeSpan.FromSeconds(61));
        var stillLocked = await Attempt(TestPasswords.Other);
        factory.Time.Advance(TimeSpan.FromSeconds(60));
        var unlocked = await Attempt(TestPasswords.Other);

        Assert.Equal(HttpStatusCode.Unauthorized, lockedFirst);
        Assert.Equal(HttpStatusCode.Unauthorized, stillLocked);
        Assert.Equal(HttpStatusCode.OK, unlocked);
        var audit = await factory.AuditAsync();
        Assert.Equal(2, audit.Count(a => a.Action == "auth.lockout"));
        Assert.Contains(audit, a => a.Action == "auth.sign-in" && a.Outcome == Persistence.Audit.AuditOutcome.Denied && a.Detail!.Contains("locked-out", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AnAdministratorCanUnlockALockedAccount()
    {
        await using var factory = new LaganorFactory();
        using var admin = await factory.CompleteSetupAsync();
        var id = await LaganorFactory.CreateUserAsync(admin, "lena", UserRole.Viewer);
        using var client = factory.Anonymous();
        for (var i = 0; i < SecurityOptions.DefaultLockoutThreshold; i++)
        {
            (await client.PostAsync("/api/v1/auth/sign-in", new { userName = "lena", password = "wrong-password-value" })).Dispose();
        }

        using var locked = await client.PostAsync("/api/v1/auth/sign-in", new { userName = "lena", password = TestPasswords.Other });
        using var user = await admin.GetAsync($"/api/v1/users/{id}");
        var lockedUntil = (await user.Body()).GetProperty("lockedOutUntilUtc").GetDateTimeOffset();
        using var unlock = await admin.PostAsync($"/api/v1/users/{id}/unlock", null, user.ETag());
        using var after = await client.PostAsync("/api/v1/auth/sign-in", new { userName = "lena", password = TestPasswords.Other });

        Assert.Equal(HttpStatusCode.Unauthorized, locked.StatusCode);
        Assert.True(lockedUntil > factory.Time.GetUtcNow());
        Assert.Equal(HttpStatusCode.OK, unlock.StatusCode);
        Assert.Equal(HttpStatusCode.OK, after.StatusCode);
    }

    [Fact]
    public async Task SignInIsRateLimitedPerClientAddress()
    {
        await using var factory = new LaganorFactory();
        factory.RateLimits.PermitLimit = 5;
        (await factory.CompleteSetupAsync()).Dispose();
        using var first = factory.Anonymous();
        first.Client.DefaultRequestHeaders.Add(TestNetworkFilter.RemoteHeader, "192.0.2.10");
        using var second = factory.Anonymous();
        second.Client.DefaultRequestHeaders.Add(TestNetworkFilter.RemoteHeader, "192.0.2.11");

        var statuses = new List<HttpStatusCode>();
        for (var i = 0; i < 6; i++)
        {
            using var response = await first.PostAsync("/api/v1/auth/sign-in", new { userName = "nobody", password = "wrong-password-value" });
            statuses.Add(response.StatusCode);
        }

        using var limited = await first.PostAsync("/api/v1/auth/sign-in", new { userName = "admin", password = TestPasswords.Admin });
        using var otherAddress = await second.PostAsync("/api/v1/auth/sign-in", new { userName = "admin", password = TestPasswords.Admin });
        using var setup = await first.PostAsync("/api/v1/setup", new { token = "lgs_x", userName = "a", password = "b" });

        Assert.Equal(5, statuses.Count(s => s == HttpStatusCode.Unauthorized));
        Assert.Equal(HttpStatusCode.TooManyRequests, statuses[^1]);
        Assert.Equal(HttpStatusCode.TooManyRequests, limited.StatusCode);
        Assert.Equal("api.rate-limited", await limited.Code());
        Assert.True(limited.Headers.Contains("Retry-After"));
        Assert.Equal(HttpStatusCode.OK, otherAddress.StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, setup.StatusCode);
    }

    internal static async Task<string> CreateTokenAsync(ApiSession session, string name, string? role = null, DateTimeOffset? expiresUtc = null)
    {
        using var response = await session.PostAsync("/api/v1/tokens", new { name, role, expiresUtc });
        var body = await response.Body();
        Assert.True(response.StatusCode == HttpStatusCode.Created, body.ToString());
        return body.GetProperty("token").GetString()!;
    }

    private static string Cookie(LaganorFactory factory, ApiSession session)
    {
        Assert.NotNull(factory);
        return session.Cookie ?? throw new InvalidOperationException("The session has no cookie.");
    }
}
