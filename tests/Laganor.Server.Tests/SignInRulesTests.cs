using System.Net;
using Laganor.Core.Identity;
using Laganor.Persistence.Audit;
using Xunit;

namespace Laganor.Server.Tests;

public sealed class SignInRulesTests
{
    [Fact]
    public async Task TheSecondStepRuleLeadsUsersWithoutAnAuthenticatorToEnrolBeforeAnythingElse()
    {
        await using var factory = new LaganorFactory();
        using var admin = await factory.CompleteSetupAsync();
        await SecondFactorTests.EnrolAsync(factory, admin);
        await LaganorFactory.CreateUserAsync(admin, "ayse", UserRole.Operator);
        using var before = await factory.SignInAsync("ayse", TestPasswords.Other);

        await UpdateSecurityAsync(admin, Rules(requireSecondFactor: true));

        using var blocked = await before.GetAsync("/api/v1/sources");
        var me = await before.JsonAsync("/api/v1/auth/me");
        using var fresh = await factory.SignInAsync("ayse", TestPasswords.Other);
        using var freshBlocked = await fresh.GetAsync("/api/v1/overview");
        var (secret, _) = await SecondFactorTests.EnrolAsync(factory, fresh);
        using var allowed = await fresh.GetAsync("/api/v1/sources");
        var meAfter = await fresh.JsonAsync("/api/v1/auth/me");

        Assert.Equal(HttpStatusCode.Forbidden, blocked.StatusCode);
        Assert.Equal("auth.second-factor-enrolment-required", await blocked.Code());
        Assert.Equal("second-factor-enrolment", me.GetProperty("restriction").GetString());
        Assert.Equal("auth.second-factor-enrolment-required", await freshBlocked.Code());
        Assert.Equal(HttpStatusCode.OK, allowed.StatusCode);
        Assert.False(meAfter.TryGetProperty("restriction", out _));
        var challenge = await SecondFactorTests.ChallengeAsync(factory, "ayse", TestPasswords.Other);
        Assert.False(string.IsNullOrEmpty(challenge));
        Assert.False(string.IsNullOrEmpty(secret));
        var audit = await factory.AuditAsync();
        Assert.Contains(audit, a => a.Action == "auth.sign-in" && a.Outcome == AuditOutcome.Success && a.Detail!.Contains("second-factor-enrolment", StringComparison.Ordinal));
    }

    [Fact]
    public async Task TheLockoutRuleLocksAfterTheThresholdForTheBaseDuration()
    {
        await using var factory = new LaganorFactory();
        using var admin = await factory.CompleteSetupAsync();
        await LaganorFactory.CreateUserAsync(admin, "mehmet", UserRole.Operator);
        await UpdateSecurityAsync(admin, Rules(lockoutThreshold: 3, lockoutBaseSeconds: 120, lockoutMaxSeconds: 600));
        using var anonymous = factory.Anonymous();

        for (var attempt = 0; attempt < 3; attempt++)
        {
            using var wrong = await anonymous.PostAsync("/api/v1/auth/sign-in", new { userName = "mehmet", password = "wrong-password-attempt-x" });
            Assert.Equal(HttpStatusCode.Unauthorized, wrong.StatusCode);
        }

        using var locked = await anonymous.PostAsync("/api/v1/auth/sign-in", new { userName = "mehmet", password = TestPasswords.Other });
        var users = await admin.JsonAsync("/api/v1/users");
        var mehmet = users.GetProperty("items").EnumerateArray().Single(u => u.GetProperty("userName").GetString() == "mehmet");
        var until = mehmet.GetProperty("lockedOutUntilUtc").GetDateTimeOffset();
        factory.Time.Advance(TimeSpan.FromSeconds(119));
        using var stillLocked = await anonymous.PostAsync("/api/v1/auth/sign-in", new { userName = "mehmet", password = TestPasswords.Other });
        factory.Time.Advance(TimeSpan.FromSeconds(2));
        using var open = await anonymous.PostAsync("/api/v1/auth/sign-in", new { userName = "mehmet", password = TestPasswords.Other });

        Assert.Equal(HttpStatusCode.Unauthorized, locked.StatusCode);
        Assert.Equal(TimeSpan.FromSeconds(120), until - (factory.Time.GetUtcNow() - TimeSpan.FromSeconds(121)));
        Assert.Equal(HttpStatusCode.Unauthorized, stillLocked.StatusCode);
        Assert.Equal(HttpStatusCode.OK, open.StatusCode);
    }

    [Fact]
    public async Task TheIdleRuleEndsSessionsWithoutRequestsAndTheImpactSaysHowMany()
    {
        await using var factory = new LaganorFactory();
        using var admin = await factory.CompleteSetupAsync();
        await LaganorFactory.CreateUserAsync(admin, "idle", UserRole.Viewer);
        using var idle = await factory.SignInAsync("idle", TestPasswords.Other);
        factory.Time.Advance(TimeSpan.FromMinutes(20));
        _ = await admin.JsonAsync("/api/v1/auth/me");

        using var impact = await admin.PostAsync("/api/v1/administration/sign-in-rules/impact", Rules(idleMinutes: 15, absoluteMinutes: 720));
        var body = await impact.Body();
        await UpdateSecurityAsync(admin, Rules(idleMinutes: 15, absoluteMinutes: 720));
        using var ended = await idle.GetAsync("/api/v1/auth/me");
        using var adminStill = await admin.GetAsync("/api/v1/auth/me");

        Assert.Equal(HttpStatusCode.OK, impact.StatusCode);
        Assert.Equal(1, body.GetProperty("sessionsEnding").GetInt32());
        Assert.Contains("sessionIdleTimeoutMinutes", body.GetProperty("changes").EnumerateArray().Select(c => c.GetString()));
        Assert.Equal(HttpStatusCode.Unauthorized, ended.StatusCode);
        Assert.Equal(HttpStatusCode.OK, adminStill.StatusCode);
        var audit = await factory.AuditAsync();
        var change = Assert.Single(audit, a => a.Action == "settings.updated" && a.TargetId == "security");
        Assert.Contains("\"sessionIdleTimeoutMinutes\":{\"from\":30,\"to\":15}", change.Detail!, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheAbsoluteRuleEndsSessionsThatStayActive()
    {
        await using var factory = new LaganorFactory();
        using var admin = await factory.CompleteSetupAsync();
        await UpdateSecurityAsync(admin, Rules(idleMinutes: 5, absoluteMinutes: 6));
        await LaganorFactory.CreateUserAsync(admin, "busy", UserRole.Viewer);
        using var busy = await factory.SignInAsync("busy", TestPasswords.Other);

        for (var minute = 0; minute < 5; minute++)
        {
            factory.Time.Advance(TimeSpan.FromMinutes(1));
            using var active = await busy.GetAsync("/api/v1/auth/me");
            Assert.Equal(HttpStatusCode.OK, active.StatusCode);
        }

        factory.Time.Advance(TimeSpan.FromMinutes(2));
        using var ended = await busy.GetAsync("/api/v1/auth/me");
        Assert.Equal(HttpStatusCode.Unauthorized, ended.StatusCode);
    }

    [Fact]
    public async Task TheShortestPasswordRuleAppliesToNewAndResetPasswords()
    {
        await using var factory = new LaganorFactory();
        using var admin = await factory.CompleteSetupAsync();
        await UpdateSecurityAsync(admin, Rules(minimumPasswordLength: 16));

        using var tooShort = await admin.PostAsync("/api/v1/users", new { userName = "short", role = "viewer", password = "thirteen-char" });
        using var check = await admin.PostAsync("/api/v1/users/password-check", new { userName = "long", password = "thirteen-char" });
        using var longEnough = await admin.PostAsync("/api/v1/users", new { userName = "long", role = "viewer", password = "sixteen-chars-ok" });
        var id = (await longEnough.Body()).GetProperty("id").GetString()!;
        using var reset = await admin.PostAsync($"/api/v1/users/{id}/reset-password", new { newPassword = "thirteen-char" }, longEnough.ETag());

        Assert.Equal(HttpStatusCode.BadRequest, tooShort.StatusCode);
        Assert.Equal([("password", "identity.password-too-short")], await SourceAndTargetApiTests.Fields(tooShort));
        var checkBody = await check.Body();
        Assert.Equal(16, checkBody.GetProperty("minLength").GetInt32());
        Assert.Equal("identity.password-too-short", checkBody.GetProperty("code").GetString());
        Assert.Equal(HttpStatusCode.Created, longEnough.StatusCode);
        Assert.Equal([("newPassword", "identity.password-too-short")], await SourceAndTargetApiTests.Fields(reset));
    }

    [Fact]
    public async Task TheLongestTokenLifeLimitsNewTokensAndEndsOlderOnes()
    {
        await using var factory = new LaganorFactory();
        (await factory.CompleteSetupAsync()).Dispose();
        using var setupAdmin = await factory.SignInAsync("admin", TestPasswords.Admin);
        var unlimited = await AuthenticationTests.CreateTokenAsync(setupAdmin, "old-script");
        factory.Time.Advance(TimeSpan.FromDays(40));
        using var admin = await factory.SignInAsync("admin", TestPasswords.Admin);

        using var impact = await admin.PostAsync("/api/v1/administration/sign-in-rules/impact", Rules(tokenDays: 30));
        await UpdateSecurityAsync(admin, Rules(tokenDays: 30));
        var now = factory.Time.GetUtcNow();
        using var noExpiry = await admin.PostAsync("/api/v1/tokens", new { name = "a" });
        using var tooLong = await admin.PostAsync("/api/v1/tokens", new { name = "b", expiresUtc = now.AddDays(31) });
        using var fits = await admin.PostAsync("/api/v1/tokens", new { name = "c", expiresUtc = now.AddDays(30) });
        using var bearer = ApiSession.WithToken(factory.RawClient(), unlimited);
        using var oldUse = await bearer.GetAsync("/api/v1/auth/me");
        var list = await admin.JsonAsync("/api/v1/administration/tokens");

        Assert.Equal(1, (await impact.Body()).GetProperty("tokensStopping").GetInt32());
        Assert.Equal([("expiresUtc", "identity.token-expiry-required")], await SourceAndTargetApiTests.Fields(noExpiry));
        Assert.Equal([("expiresUtc", "identity.token-lifetime-too-long")], await SourceAndTargetApiTests.Fields(tooLong));
        Assert.Equal(HttpStatusCode.Created, fits.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, oldUse.StatusCode);
        var old = list.EnumerateArray().Single(t => t.GetProperty("name").GetString() == "old-script");
        Assert.True(old.GetProperty("lifetimeEndUtc").GetDateTimeOffset() < now);
        Assert.Equal("admin", old.GetProperty("ownerName").GetString());
    }

    internal static object Rules(
        bool requireSecondFactor = false,
        int lockoutThreshold = 5,
        int lockoutBaseSeconds = 60,
        int lockoutMaxSeconds = 900,
        int idleMinutes = 30,
        int absoluteMinutes = 720,
        int minimumPasswordLength = 12,
        int? tokenDays = null)
        => new
        {
            sessionIdleTimeoutMinutes = idleMinutes,
            sessionAbsoluteTimeoutMinutes = absoluteMinutes,
            lockoutThreshold,
            lockoutBaseSeconds,
            lockoutMaxSeconds,
            requireSecondFactor,
            minimumPasswordLength,
            apiTokenMaxLifetimeDays = tokenDays,
        };

    internal static async Task UpdateSecurityAsync(ApiSession admin, object rules)
    {
        using var current = await admin.GetAsync("/api/v1/settings/security");
        using var updated = await admin.PutAsync("/api/v1/settings/security", rules, current.ETag());
        Assert.True(updated.StatusCode == HttpStatusCode.OK, await updated.Content.ReadAsStringAsync());
    }
}
