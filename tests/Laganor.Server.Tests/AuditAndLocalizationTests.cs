using System.Globalization;
using System.Net;
using System.Text.Json;
using Laganor.Core.Identity;
using Laganor.Persistence.Audit;
using Laganor.Server.Api;
using Xunit;

namespace Laganor.Server.Tests;

public sealed class AuditAndLocalizationTests
{
    [Fact]
    public async Task EveryAuthenticationAndAdministrationEventIsAuditedWithoutSecrets()
    {
        await using var factory = new LaganorFactory();
        var setupToken = factory.SetupToken;
        using (var anonymous = factory.Anonymous())
        {
            (await anonymous.PostAsync("/api/v1/setup", new { token = "lgs_" + new string('Q', 43), userName = "admin", password = TestPasswords.Admin })).Dispose();
        }

        using var admin = await factory.CompleteSetupAsync();
        const string userPassword = "user-password-for-audit-1";
        const string resetPassword = "reset-password-for-audit-2";
        const string changedPassword = "changed-password-for-audit-3";
        var id = await LaganorFactory.CreateUserAsync(admin, "audrey", UserRole.Viewer, userPassword);
        using (var failed = factory.Anonymous())
        {
            failed.Client.DefaultRequestHeaders.Add(TestNetworkFilter.RemoteHeader, "203.0.113.9");
            (await failed.PostAsync("/api/v1/auth/sign-in", new { userName = "audrey", password = "wrong-password-typed" })).Dispose();
            (await failed.PostAsync("/api/v1/auth/sign-in", new { userName = "unknown-person", password = "wrong-password-typed" })).Dispose();
        }

        var etag = (await admin.GetAsync($"/api/v1/users/{id}")).ETag();
        etag = (await admin.PatchAsync($"/api/v1/users/{id}", new { displayName = "Audrey" }, etag)).ETag();
        etag = (await admin.PutAsync($"/api/v1/users/{id}/role", new { role = "operator" }, etag)).ETag();
        etag = (await admin.PostAsync($"/api/v1/users/{id}/disable", null, etag)).ETag();
        etag = (await admin.PostAsync($"/api/v1/users/{id}/enable", null, etag)).ETag();
        etag = (await admin.PostAsync($"/api/v1/users/{id}/reset-password", new { newPassword = resetPassword }, etag)).ETag();
        etag = (await admin.PostAsync($"/api/v1/users/{id}/unlock", null, etag)).ETag();
        using var audrey = await factory.SignInAsync("audrey", resetPassword);
        var tokenSecret = await AuthenticationTests.CreateTokenAsync(audrey, "audit-token");
        var tokenId = (await audrey.JsonAsync("/api/v1/tokens"))[0].GetProperty("id").GetString();
        (await audrey.DeleteAsync($"/api/v1/tokens/{tokenId}")).Dispose();
        using var changed = await audrey.PostAsync("/api/v1/auth/change-password", new { currentPassword = resetPassword, newPassword = changedPassword });
        audrey.Csrf = (await changed.Body()).GetProperty("csrfToken").GetString();
        using var second = await factory.SignInAsync("audrey", changedPassword);
        var sessionId = (await audrey.JsonAsync("/api/v1/sessions")).EnumerateArray().First(s => !s.GetProperty("current").GetBoolean()).GetProperty("id").GetString();
        (await audrey.DeleteAsync($"/api/v1/sessions/{sessionId}")).Dispose();
        (await audrey.PostAsync("/api/v1/auth/sign-out")).Dispose();
        (await admin.DeleteAsync($"/api/v1/users/{id}", (await admin.GetAsync($"/api/v1/users/{id}")).ETag())).Dispose();

        var audit = await factory.AuditAsync();
        var actions = audit.Select(a => a.Action).ToHashSet();
        foreach (var expected in new[]
        {
            "setup.rejected", "setup.completed", "auth.sign-in", "auth.sign-out", "auth.password-changed", "user.created", "user.updated",
            "user.role-changed", "user.disabled", "user.enabled", "user.password-reset", "user.unlocked", "user.deleted",
            "token.created", "token.revoked", "session.revoked",
        })
        {
            Assert.Contains(expected, actions);
        }

        Assert.Contains(audit, a => a.Action == "auth.sign-in" && a.Outcome == AuditOutcome.Failure && a.SourceAddress == "203.0.113.9" && a.TargetId == id);
        Assert.Contains(audit, a => a.Action == "auth.sign-in" && a.Outcome == AuditOutcome.Failure && a.TargetId is null && a.Detail!.Contains("unknown-user", StringComparison.Ordinal));
        Assert.Contains(audit, a => a.Action == "auth.sign-in" && a.Outcome == AuditOutcome.Success && a.Actor.Name == "audrey");
        Assert.Contains(audit, a => a.Action == "user.role-changed" && a.Detail!.Contains("\"to\":\"operator\"", StringComparison.Ordinal) && a.Actor.Name == "admin");
        Assert.All(audit.Where(a => a.Action != "server.network-exposed"), a => Assert.False(string.IsNullOrEmpty(a.SourceAddress), a.Action));

        var everything = JsonSerializer.Serialize(audit);
        foreach (var secret in new[] { TestPasswords.Admin, userPassword, resetPassword, changedPassword, tokenSecret, setupToken, "wrong-password-typed", "unknown-person" })
        {
            Assert.DoesNotContain(secret, everything, StringComparison.Ordinal);
        }

        Assert.True((await factory.Service<IAuditLog>().VerifyAsync(TestContext.Current.CancellationToken)).IsIntact);
    }

    [Fact]
    public async Task ProblemTitlesFollowAcceptLanguageWhileCodesStayStable()
    {
        await using var factory = new LaganorFactory();
        (await factory.CompleteSetupAsync()).Dispose();
        using var english = factory.Anonymous("en-US");
        using var turkish = factory.Anonymous("tr-TR,tr;q=0.9");

        using var en = await english.PostAsync("/api/v1/auth/sign-in", new { userName = "admin", password = "wrong-password-value" });
        using var tr = await turkish.PostAsync("/api/v1/auth/sign-in", new { userName = "admin", password = "wrong-password-value" });
        using var trValidation = await turkish.PostAsync("/api/v1/auth/sign-in", new { userName = "admin" });

        var enBody = await en.Body();
        var trBody = await tr.Body();
        Assert.Equal("auth.invalid-credentials", enBody.GetProperty("code").GetString());
        Assert.Equal("auth.invalid-credentials", trBody.GetProperty("code").GetString());
        Assert.Equal("The user name or password is wrong, or the account cannot sign in right now.", enBody.GetProperty("title").GetString());
        Assert.Equal("Kullan\u0131c\u0131 ad\u0131 veya parola yanl\u0131\u015f ya da hesap \u015fu anda oturum a\u00e7am\u0131yor.", trBody.GetProperty("title").GetString());
        Assert.Equal("application/problem+json", en.Content.Headers.ContentType?.MediaType);
        var field = (await trValidation.Body()).GetProperty("errors")[0];
        Assert.Equal("password", field.GetProperty("field").GetString());
        Assert.Equal("persistence.value-required", field.GetProperty("code").GetString());
        Assert.Equal("Bir de\u011fer gereklidir.", field.GetProperty("message").GetString());
    }

    [Fact]
    public void EveryApiCodeHasAnEnglishAndATurkishText()
    {
        var english = CultureInfo.GetCultureInfo("en");
        var turkish = CultureInfo.GetCultureInfo("tr");
        foreach (var code in ApiCodes.ProblemCodes.Concat(ApiCodes.FieldCodes).Concat(OverviewCodes.All))
        {
            var en = ApiText.Get(code, english);
            var tr = ApiText.Get(code, turkish);
            Assert.True(ApiText.Has(code, turkish), $"{code} has no Turkish text.");
            Assert.NotEqual(code, en);
            Assert.NotEqual(en, tr);
            Assert.True(en.All(char.IsAscii), $"{code} has non-ASCII English text.");
        }
    }

    [Theory]
    [InlineData("")]
    [InlineData("tr")]
    public void AFixIsShownWithoutArgumentsAndHoldsNoPlaceholder(string culture)
    {
        var manager = new System.Resources.ResourceManager("Laganor.Server.Resources.ApiText", typeof(ApiText).Assembly);
        var fixes = manager.GetResourceSet(CultureInfo.GetCultureInfo(culture), createIfNotExists: true, tryParents: false)!
            .Cast<System.Collections.DictionaryEntry>()
            .Where(e => ((string)e.Key).EndsWith(DiagnosticText.FixSuffix, StringComparison.Ordinal))
            .ToList();

        Assert.NotEmpty(fixes);
        Assert.DoesNotContain(fixes, e => ((string)e.Value!).Contains('{', StringComparison.Ordinal));
    }

    [Fact]
    public void TheEnglishAndTurkishApiTextsHaveTheSameKeys()
    {
        var manager = new System.Resources.ResourceManager("Laganor.Server.Resources.ApiText", typeof(ApiText).Assembly);
        var english = Keys(manager.GetResourceSet(CultureInfo.InvariantCulture, createIfNotExists: true, tryParents: false)!);
        var turkish = Keys(manager.GetResourceSet(CultureInfo.GetCultureInfo("tr"), createIfNotExists: true, tryParents: false)!);

        Assert.Equal(english, turkish);
        Assert.True(english.Count > 200);
    }

    [Fact]
    public void EveryCorePreflightFindingAndStorageCodeHasAMessageAndProblemsHaveAFix()
    {
        var turkish = CultureInfo.GetCultureInfo("tr");
        var codes = Constants(typeof(Laganor.Core.Preflight.PreflightFindings)).Concat(Constants(typeof(Laganor.Core.Storage.StorageErrorCodes))).ToList();

        Assert.True(codes.Count > 50, string.Join(",", codes));
        foreach (var code in codes)
        {
            Assert.True(ApiText.Find(code, CultureInfo.InvariantCulture) is not null, $"{code} has no English text.");
            Assert.True(ApiText.Has(code, turkish), $"{code} has no Turkish text.");
        }

        Assert.NotNull(DiagnosticText.Fix("core.connection-failed"));
        Assert.Null(DiagnosticText.Fix("core.connected"));
        Assert.Equal(ApiText.Get(ApiCodes.DiagnosticUnknown, CultureInfo.InvariantCulture), DiagnosticText.Message("azure-blob.something-new", culture: CultureInfo.InvariantCulture));
        Assert.Equal(
            Laganor.Engines.PostgreSql.PostgreSqlText.Describe("postgresql.tls-not-used", turkish),
            DiagnosticText.Message("postgresql.tls-not-used", culture: turkish));
    }

    private static SortedSet<string> Keys(System.Resources.ResourceSet set)
    {
        var keys = new SortedSet<string>(StringComparer.Ordinal);
        foreach (System.Collections.DictionaryEntry entry in set)
        {
            keys.Add((string)entry.Key);
        }

        return keys;
    }

    private static IEnumerable<string> Constants(Type type)
        => type.GetFields(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static)
            .Where(f => f.IsLiteral && f.FieldType == typeof(string))
            .Select(f => (string)f.GetRawConstantValue()!);

    [Fact]
    public async Task NetworkExposureIsWarnedAboutAndAudited()
    {
        await using var factory = new LaganorFactory()
            .With("Server:Listen:0", "0.0.0.0:9443")
            .With("Server:Tls:Mode", "self-signed");
        (await factory.CompleteSetupAsync()).Dispose();

        var audit = await factory.AuditAsync();
        var exposed = Assert.Single(audit, a => a.Action == "server.network-exposed");
        Assert.Contains("0.0.0.0:9443", exposed.Detail!, StringComparison.Ordinal);
        Assert.Contains(factory.Logs.Events, e => e.MessageTemplate.Text.Contains("reachable from the network", StringComparison.Ordinal));
    }

    [Fact]
    public async Task LoopbackOnlyServersAreNotReportedAsExposed()
    {
        await using var factory = new LaganorFactory();
        (await factory.CompleteSetupAsync()).Dispose();

        Assert.DoesNotContain(await factory.AuditAsync(), a => a.Action == "server.network-exposed");
    }
}
