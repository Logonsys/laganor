using System.Net;
using System.Text.Json;
using Laganor.Core.Identity;
using Laganor.Core.Secrets;
using Laganor.Persistence.Audit;
using Laganor.Server.Identity;
using Xunit;

namespace Laganor.Server.Tests;

public sealed class SecondFactorTests
{
    internal static string CodeFor(string secret, DateTimeOffset now, int stepOffset = 0)
        => Totp.Code(Base32.Decode(secret)!, Totp.TimeStep(now) + stepOffset);

    internal static async Task<(string Secret, IReadOnlyList<string> Codes)> EnrolAsync(LaganorFactory factory, ApiSession session)
    {
        using var start = await session.PostAsync("/api/v1/auth/second-factor/enrolment");
        Assert.Equal(HttpStatusCode.OK, start.StatusCode);
        var secret = (await start.Body()).GetProperty("secret").GetString()!;
        using var confirm = await session.PostAsync("/api/v1/auth/second-factor/enrolment/confirm", new { code = CodeFor(secret, factory.Time.GetUtcNow()) });
        Assert.Equal(HttpStatusCode.OK, confirm.StatusCode);
        var codes = (await confirm.Body()).GetProperty("codes").EnumerateArray().Select(c => c.GetString()!).ToList();
        factory.Time.Advance(TimeSpan.FromSeconds(Totp.StepSeconds));
        return (secret, codes);
    }

    internal static async Task<string> ChallengeAsync(LaganorFactory factory, string userName, string password, string? remote = null)
    {
        using var client = factory.Anonymous();
        if (remote is not null)
        {
            client.Client.DefaultRequestHeaders.Add(TestNetworkFilter.RemoteHeader, remote);
        }

        using var response = await client.PostAsync("/api/v1/auth/sign-in", new { userName, password });
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        Assert.False(response.Headers.Contains("Set-Cookie"));
        return (await response.Body()).GetProperty("challenge").GetString()!;
    }

    internal static async Task<HttpResponseMessage> SecondStepAsync(LaganorFactory factory, object body, string? remote = null)
    {
        var client = factory.Anonymous();
        if (remote is not null)
        {
            client.Client.DefaultRequestHeaders.Add(TestNetworkFilter.RemoteHeader, remote);
        }

        return await client.PostAsync("/api/v1/auth/sign-in/second-factor", body);
    }

    [Fact]
    public async Task EnrolmentReturnsTheSecretOnceAndAValidCodeActivatesItWithTenRecoveryCodes()
    {
        await using var factory = new LaganorFactory();
        using var admin = await factory.CompleteSetupAsync();

        using var start = await admin.PostAsync("/api/v1/auth/second-factor/enrolment");
        var enrolment = await start.Body();
        var secret = enrolment.GetProperty("secret").GetString()!;
        var before = await admin.JsonAsync("/api/v1/auth/second-factor");
        using var wrong = await admin.PostAsync("/api/v1/auth/second-factor/enrolment/confirm", new { code = "000000" });
        using var confirm = await admin.PostAsync("/api/v1/auth/second-factor/enrolment/confirm", new { code = CodeFor(secret, factory.Time.GetUtcNow()) });
        var codes = (await confirm.Body()).GetProperty("codes").EnumerateArray().Select(c => c.GetString()!).ToList();
        var after = await admin.JsonAsync("/api/v1/auth/second-factor");
        using var again = await admin.PostAsync("/api/v1/auth/second-factor/enrolment");
        var me = await admin.JsonAsync("/api/v1/auth/me");

        Assert.Equal(32, secret.Length);
        Assert.Equal("Laganor", enrolment.GetProperty("issuer").GetString());
        Assert.StartsWith("admin@", enrolment.GetProperty("accountName").GetString(), StringComparison.Ordinal);
        Assert.Equal(6, enrolment.GetProperty("digits").GetInt32());
        Assert.Equal(30, enrolment.GetProperty("periodSeconds").GetInt32());
        Assert.Equal("no-store", start.Headers.CacheControl?.ToString());
        Assert.False(before.GetProperty("enabled").GetBoolean());
        Assert.Equal(HttpStatusCode.BadRequest, wrong.StatusCode);
        Assert.Equal("identity.second-factor-code-invalid", (await wrong.Body()).GetProperty("errors")[0].GetProperty("code").GetString());
        Assert.Equal(HttpStatusCode.OK, confirm.StatusCode);
        Assert.Equal(10, codes.Count);
        Assert.True(after.GetProperty("enabled").GetBoolean());
        Assert.Equal(10, after.GetProperty("recoveryCodesRemaining").GetInt32());
        Assert.Equal(HttpStatusCode.Conflict, again.StatusCode);
        Assert.Equal("auth.second-factor-already-enabled", await again.Code());
        Assert.True(me.GetProperty("user").GetProperty("secondFactorEnabled").GetBoolean());
        var id = me.GetProperty("user").GetProperty("id").GetString()!;
        var secrets = factory.Service<ISecretStore>();
        Assert.True(secrets.Exists(SecondFactorSecrets.Active(id)));
        Assert.False(secrets.Exists(SecondFactorSecrets.Pending(id)));
        var audit = await factory.AuditAsync();
        Assert.Single(audit, a => a.Action == "auth.second-factor-enrolled" && a.Outcome == AuditOutcome.Success);
        Assert.Single(audit, a => a.Action == "auth.second-factor-enrolled" && a.Outcome == AuditOutcome.Failure);
    }

    [Fact]
    public async Task SignInNeedsTheSecondStepAndAcceptedCodesCannotBeReplayed()
    {
        await using var factory = new LaganorFactory();
        using (var admin = await factory.CompleteSetupAsync())
        {
            await EnrolAsync(factory, admin);
        }

        var secret = factory.Service<ISecretStore>().GetBytes(SecondFactorSecrets.Active((await factory.AuditAsync()).First(a => a.Action == "setup.completed").TargetId!))!;
        var encoded = Base32.Encode(secret);
        var challenge = await ChallengeAsync(factory, "admin", TestPasswords.Admin);
        using var wrong = await SecondStepAsync(factory, new { challenge, code = "123456" });
        var code = CodeFor(encoded, factory.Time.GetUtcNow());
        using var right = await SecondStepAsync(factory, new { challenge, code });
        using var reusedChallenge = await SecondStepAsync(factory, new { challenge, code });
        var second = await ChallengeAsync(factory, "admin", TestPasswords.Admin);
        using var replay = await SecondStepAsync(factory, new { challenge = second, code });
        factory.Time.Advance(TimeSpan.FromSeconds(Totp.StepSeconds));
        using var next = await SecondStepAsync(factory, new { challenge = second, code = CodeFor(encoded, factory.Time.GetUtcNow()) });

        Assert.Equal(HttpStatusCode.Unauthorized, wrong.StatusCode);
        Assert.Equal("auth.invalid-credentials", await wrong.Code());
        Assert.Equal(HttpStatusCode.OK, right.StatusCode);
        Assert.False(string.IsNullOrEmpty((await right.Body()).GetProperty("csrfToken").GetString()));
        Assert.Contains(right.Headers.GetValues("Set-Cookie"), c => c.StartsWith(SessionCookie.Name + "=", StringComparison.Ordinal));
        Assert.Equal(HttpStatusCode.Unauthorized, reusedChallenge.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, replay.StatusCode);
        Assert.Equal(HttpStatusCode.OK, next.StatusCode);
        var audit = await factory.AuditAsync();
        Assert.Contains(audit, a => a.Action == "auth.sign-in" && a.Outcome == AuditOutcome.Success && (a.Detail ?? "").Contains("totp", StringComparison.Ordinal));
        Assert.Contains(audit, a => a.Action == "auth.second-factor-failed");
    }

    [Fact]
    public async Task TheChallengeIsBoundToTheClientAddressAndExpires()
    {
        await using var factory = new LaganorFactory();
        string secret;
        using (var admin = await factory.CompleteSetupAsync())
        {
            secret = (await EnrolAsync(factory, admin)).Secret;
        }

        var challenge = await ChallengeAsync(factory, "admin", TestPasswords.Admin, "10.0.0.1");
        using var elsewhere = await SecondStepAsync(factory, new { challenge, code = CodeFor(secret, factory.Time.GetUtcNow()) }, "10.0.0.2");
        factory.Time.Advance(SecondFactorChallenges.Lifetime + TimeSpan.FromSeconds(1));
        using var expired = await SecondStepAsync(factory, new { challenge, code = CodeFor(secret, factory.Time.GetUtcNow()) }, "10.0.0.1");

        Assert.Equal(HttpStatusCode.Unauthorized, elsewhere.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, expired.StatusCode);
    }

    [Fact]
    public async Task WrongCodesCountTowardsTheLockoutLikeWrongPasswords()
    {
        await using var factory = new LaganorFactory();
        string secret;
        using (var admin = await factory.CompleteSetupAsync())
        {
            secret = (await EnrolAsync(factory, admin)).Secret;
        }

        var challenge = await ChallengeAsync(factory, "admin", TestPasswords.Admin);
        for (var i = 0; i < 5; i++)
        {
            using var wrong = await SecondStepAsync(factory, new { challenge, code = "000000" });
            Assert.Equal(HttpStatusCode.Unauthorized, wrong.StatusCode);
        }

        using var anonymous = factory.Anonymous();
        using var locked = await anonymous.PostAsync("/api/v1/auth/sign-in", new { userName = "admin", password = TestPasswords.Admin });
        using var afterLock = await SecondStepAsync(factory, new { challenge, code = CodeFor(secret, factory.Time.GetUtcNow()) });

        Assert.Equal(HttpStatusCode.Unauthorized, locked.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, afterLock.StatusCode);
        var audit = await factory.AuditAsync();
        Assert.Single(audit, a => a.Action == "auth.lockout");
        Assert.Equal(5, audit.Count(a => a.Action == "auth.second-factor-failed" && a.TargetId is not null));
    }

    [Fact]
    public async Task RecoveryCodesWorkExactlyOnce()
    {
        await using var factory = new LaganorFactory();
        IReadOnlyList<string> codes;
        using (var admin = await factory.CompleteSetupAsync())
        {
            codes = (await EnrolAsync(factory, admin)).Codes;
        }

        var first = await ChallengeAsync(factory, "admin", TestPasswords.Admin);
        using var used = await SecondStepAsync(factory, new { challenge = first, recoveryCode = codes[0].ToUpperInvariant() });
        var second = await ChallengeAsync(factory, "admin", TestPasswords.Admin);
        using var reused = await SecondStepAsync(factory, new { challenge = second, recoveryCode = codes[0] });
        using var other = await SecondStepAsync(factory, new { challenge = second, recoveryCode = codes[1] });
        using var both = await SecondStepAsync(factory, new { challenge = second, code = "123456", recoveryCode = codes[2] });

        Assert.Equal(HttpStatusCode.OK, used.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, reused.StatusCode);
        Assert.Equal(HttpStatusCode.OK, other.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, both.StatusCode);
        using var session = await SignInWithRecoveryAsync(factory, codes[3]);
        Assert.Equal(7, (await session.JsonAsync("/api/v1/auth/second-factor")).GetProperty("recoveryCodesRemaining").GetInt32());
        Assert.Equal(3, (await factory.AuditAsync()).Count(a => a.Action == "auth.recovery-code-used"));
    }

    [Fact]
    public async Task DisablingNeedsThePasswordAndACodeAndAdministratorsCanReset()
    {
        await using var factory = new LaganorFactory();
        using var admin = await factory.CompleteSetupAsync();
        var operatorId = await LaganorFactory.CreateUserAsync(admin, "operator", UserRole.Operator);
        using var operatorSession = await factory.SignInAsync("operator", TestPasswords.Other);
        var (secret, codes) = await EnrolAsync(factory, operatorSession);

        using var wrongPassword = await operatorSession.PostAsync("/api/v1/auth/second-factor/disable", new { currentPassword = "nope-nope-nope", code = CodeFor(secret, factory.Time.GetUtcNow()) });
        using var wrongCode = await operatorSession.PostAsync("/api/v1/auth/second-factor/disable", new { currentPassword = TestPasswords.Other, code = "000000" });
        using var disabled = await operatorSession.PostAsync("/api/v1/auth/second-factor/disable", new { currentPassword = TestPasswords.Other, recoveryCode = codes[0] });
        using var notEnabled = await operatorSession.PostAsync("/api/v1/auth/second-factor/disable", new { currentPassword = TestPasswords.Other, code = "000000" });
        await EnrolAsync(factory, operatorSession);
        var user = await admin.JsonAsync("/api/v1/users/" + operatorId);
        using var noIfMatch = await admin.PostAsync($"/api/v1/users/{operatorId}/second-factor/reset");
        using var reset = await admin.PostAsync($"/api/v1/users/{operatorId}/second-factor/reset", null, "\"" + user.GetProperty("version").GetInt64() + "\"");
        using var plain = await factory.SignInAsync("operator", TestPasswords.Other);

        Assert.Equal(HttpStatusCode.BadRequest, wrongPassword.StatusCode);
        Assert.Equal("auth.current-password-invalid", await wrongPassword.Code());
        Assert.Equal(HttpStatusCode.BadRequest, wrongCode.StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, disabled.StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, notEnabled.StatusCode);
        Assert.Equal(HttpStatusCode.PreconditionRequired, noIfMatch.StatusCode);
        Assert.Equal(HttpStatusCode.OK, reset.StatusCode);
        Assert.False((await reset.Body()).GetProperty("secondFactorEnabled").GetBoolean());
        Assert.False(factory.Service<ISecretStore>().Exists(SecondFactorSecrets.Active(operatorId)));
        var audit = await factory.AuditAsync();
        Assert.Single(audit, a => a.Action == "auth.second-factor-disabled" && a.Outcome == AuditOutcome.Success);
        var resetRecord = Assert.Single(audit, a => a.Action == "auth.second-factor-reset");
        Assert.Equal("admin", resetRecord.Actor.Name);
        Assert.Equal(operatorId, resetRecord.TargetId);
    }

    [Fact]
    public async Task PasswordChangesKeepTheSecondStepAndApiTokensAreUnaffected()
    {
        await using var factory = new LaganorFactory();
        using var admin = await factory.CompleteSetupAsync();
        var token = await AuthenticationTests.CreateTokenAsync(admin, "automation");
        await EnrolAsync(factory, admin);

        using var change = await admin.PostAsync("/api/v1/auth/change-password", new { currentPassword = TestPasswords.Admin, newPassword = "changed-password-for-tests-9" });
        using var tokenClient = ApiSession.WithToken(factory.RawClient(), token);
        using var withToken = await tokenClient.GetAsync("/api/v1/system/info");

        Assert.Equal(HttpStatusCode.OK, change.StatusCode);
        Assert.True((await admin.JsonAsync("/api/v1/auth/second-factor")).GetProperty("enabled").GetBoolean());
        await ChallengeAsync(factory, "admin", "changed-password-for-tests-9");
        Assert.Equal(HttpStatusCode.OK, withToken.StatusCode);
    }

    [Fact]
    public async Task NoResponseLogOrAuditRecordContainsTheSecretOrTheRecoveryCodes()
    {
        await using var factory = new LaganorFactory();
        using var admin = await factory.CompleteSetupAsync();
        var (secret, codes) = await EnrolAsync(factory, admin);
        var bodies = new List<string>();
        var challenge = await ChallengeAsync(factory, "admin", TestPasswords.Admin);
        using (var step = await SecondStepAsync(factory, new { challenge, recoveryCode = codes[0] }))
        {
            bodies.Add(await step.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        }

        foreach (var path in new[] { "/api/v1/auth/me", "/api/v1/users", "/api/v1/auth/second-factor", "/api/v1/audit?limit=500", "/api/v1/system/info", "/api/v1/configuration/export" })
        {
            using var response = await admin.GetAsync(path);
            Assert.True(response.IsSuccessStatusCode, path);
            bodies.Add(await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        }

        byte[] database;
        await using (var file = new FileStream(Path.Combine(factory.Private, "laganor.db"), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        using (var copy = new MemoryStream())
        {
            await file.CopyToAsync(copy, TestContext.Current.CancellationToken);
            database = copy.ToArray();
        }
        var everything = string.Join("\n", bodies) + factory.Logs.Everything() + string.Join("\n", (await factory.AuditAsync()).Select(a => a.Detail))
                         + System.Text.Encoding.Latin1.GetString(database);
        Assert.DoesNotContain(secret, everything, StringComparison.Ordinal);
        Assert.DoesNotContain(System.Text.Encoding.Latin1.GetString(Base32.Decode(secret)!), everything, StringComparison.Ordinal);
        foreach (var code in codes)
        {
            Assert.DoesNotContain(code, everything, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(code.Replace("-", "", StringComparison.Ordinal), everything, StringComparison.OrdinalIgnoreCase);
        }
    }

    private static async Task<ApiSession> SignInWithRecoveryAsync(LaganorFactory factory, string recoveryCode)
    {
        var challenge = await ChallengeAsync(factory, "admin", TestPasswords.Admin);
        var session = factory.Anonymous();
        using var response = await session.PostAsync("/api/v1/auth/sign-in/second-factor", new { challenge, recoveryCode });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        session.Csrf = (await response.Body()).GetProperty("csrfToken").GetString();
        return session;
    }
}
