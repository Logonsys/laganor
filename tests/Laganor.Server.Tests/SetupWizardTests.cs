using System.Net;
using Laganor.Persistence.Audit;
using Laganor.Server.Api;
using Laganor.Server.Hosting;
using Xunit;

namespace Laganor.Server.Tests;

public sealed class SetupWizardTests
{
    [Fact]
    public async Task TheTokenFileIsShownAsAnAbsolutePathOnlyToLoopbackClients()
    {
        await using var factory = new LaganorFactory();
        using var local = factory.Anonymous();
        using var remote = factory.Anonymous();
        remote.Client.DefaultRequestHeaders.Add(TestNetworkFilter.RemoteHeader, "203.0.113.9");

        var fromHere = await local.JsonAsync("/api/v1/setup");
        var fromElsewhere = await remote.JsonAsync("/api/v1/setup");

        Assert.Equal(Path.Combine(factory.Private, "setup-token"), fromHere.GetProperty("tokenFile").GetString());
        Assert.True(fromHere.GetProperty("tokenFileAbsolute").GetBoolean());
        Assert.Equal(Path.Combine("private", "setup-token"), fromElsewhere.GetProperty("tokenFile").GetString());
        Assert.False(fromElsewhere.GetProperty("tokenFileAbsolute").GetBoolean());
        Assert.DoesNotContain(factory.Home, fromElsewhere.ToString(), StringComparison.OrdinalIgnoreCase);
        Assert.Equal("laganor local setup-token", fromElsewhere.GetProperty("tokenCommand").GetString());
        Assert.False(fromHere.GetProperty("setupFinished").GetBoolean());
    }

    [Fact]
    public async Task TheTokenCanBeCheckedWithoutConsumingItAndFailuresAreAudited()
    {
        await using var factory = new LaganorFactory();
        using var client = factory.Anonymous();
        var token = factory.SetupToken;

        using var wrong = await client.PostAsync("/api/v1/setup/token-check", new { token = "lgs_" + new string('B', 43) });
        using var right = await client.PostAsync("/api/v1/setup/token-check", new { token });
        using var rightAgain = await client.PostAsync("/api/v1/setup/token-check", new { token });

        Assert.Equal(HttpStatusCode.Forbidden, wrong.StatusCode);
        Assert.Equal("setup.token-invalid", await wrong.Code());
        Assert.Equal(HttpStatusCode.NoContent, right.StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, rightAgain.StatusCode);
        Assert.True(File.Exists(Path.Combine(factory.Private, "setup-token")));
        Assert.True(factory.Service<ServerState>().SetupRequired);
        var rejected = Assert.Single(await factory.AuditAsync(), a => a.Action == "setup.rejected");
        Assert.Contains("token-check", rejected.Detail, StringComparison.Ordinal);
        Assert.DoesNotContain(token, factory.Logs.Everything(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ThePasswordCheckNeedsTheTokenReportsLeaksAndNeverLogsThePassword()
    {
        await using var factory = new LaganorFactory();
        using var client = factory.Anonymous();
        var token = factory.SetupToken;
        const string candidate = "an-unusual-candidate-password-77";

        using var noToken = await client.PostAsync("/api/v1/setup/password-check", new { userName = "admin", password = candidate });
        var leaked = await (await client.PostAsync("/api/v1/setup/password-check", new { token, userName = "admin", password = "Password1234" })).Body();
        var tooShort = await (await client.PostAsync("/api/v1/setup/password-check", new { token, userName = "admin", password = "short" })).Body();
        var fine = await (await client.PostAsync("/api/v1/setup/password-check", new { token, userName = "admin", password = candidate })).Body();

        Assert.Equal(HttpStatusCode.Forbidden, noToken.StatusCode);
        Assert.True(leaked.GetProperty("compromised").GetBoolean());
        Assert.Equal("identity.password-compromised", leaked.GetProperty("code").GetString());
        Assert.Equal(5, tooShort.GetProperty("length").GetInt32());
        Assert.Equal("identity.password-too-short", tooShort.GetProperty("code").GetString());
        Assert.Equal(12, fine.GetProperty("minLength").GetInt32());
        Assert.False(fine.GetProperty("compromised").GetBoolean());
        Assert.False(fine.TryGetProperty("code", out _));
        var audit = string.Join("\n", (await factory.AuditAsync()).Select(a => a.Detail));
        Assert.DoesNotContain(candidate, factory.Logs.Everything() + audit, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheSetupEndpointRefusesALeakedPassword()
    {
        await using var factory = new LaganorFactory();
        using var client = factory.Anonymous();

        using var response = await client.PostAsync("/api/v1/setup", new { token = factory.SetupToken, userName = "admin", password = "password1234" });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var error = (await response.Body()).GetProperty("errors")[0];
        Assert.Equal("password", error.GetProperty("field").GetString());
        Assert.Equal("identity.password-compromised", error.GetProperty("code").GetString());
    }

    [Fact]
    public async Task TheWizardStateComesFromTheServerAndFinishingNeedsEveryRequiredStep()
    {
        await using var factory = new LaganorFactory();
        using var anonymous = factory.Anonymous();
        using (var created = await anonymous.PostAsync("/api/v1/setup", new { token = factory.SetupToken, userName = "admin", displayName = "First administrator", password = TestPasswords.Admin, authenticatorRequested = true }))
        {
            Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        }

        using var admin = await factory.SignInAsync("admin", TestPasswords.Admin);
        using var progressResponse = await admin.GetAsync("/api/v1/setup/progress");
        var progress = await progressResponse.Body();
        Assert.Equal(["done", "done", "open", "not-started", "not-started", "not-started", "not-started"], progress.GetProperty("steps").EnumerateArray().Select(s => s.GetProperty("state").GetString()));
        Assert.True(progress.GetProperty("authenticatorRequested").GetBoolean());
        Assert.False(progress.GetProperty("canFinish").GetBoolean());
        Assert.Equal([3, 4, 5, 6], progress.GetProperty("openSteps").EnumerateArray().Select(s => s.GetInt32()));
        Assert.False((await anonymous.JsonAsync("/api/v1/setup")).GetProperty("setupFinished").GetBoolean());

        using var early = await admin.PostAsync("/api/v1/setup/finish", null, progressResponse.ETag());
        Assert.Equal(HttpStatusCode.Conflict, early.StatusCode);
        Assert.Equal("setup.steps-open", await early.Code());

        using (var schedule = await admin.PutAsync("/api/v1/settings/schedule", new { enabled = true, cron = "0 0 3 * * ?", timeZone = "Europe/Istanbul" }, "\"0\""))
        {
            Assert.Equal(HttpStatusCode.OK, schedule.StatusCode);
        }

        using (var key = await admin.PostAsync("/api/v1/keys/rotate"))
        {
            Assert.Equal(HttpStatusCode.Created, key.StatusCode);
        }

        progress = await admin.JsonAsync("/api/v1/setup/progress");
        Assert.Equal("new", progress.GetProperty("keyOrigin").GetString());
        Assert.Equal("Europe/Istanbul", progress.GetProperty("timeZone").GetString());
        Assert.Equal(["done", "done", "done", "done", "open", "not-started", "not-started"], progress.GetProperty("steps").EnumerateArray().Select(s => s.GetProperty("state").GetString()));

        using (var noVersion = await admin.PutAsync("/api/v1/setup/escrow-skip", new { skipped = true }, null))
        {
            Assert.Equal(HttpStatusCode.PreconditionRequired, noVersion.StatusCode);
        }

        using var skip = await admin.PutAsync("/api/v1/setup/escrow-skip", new { skipped = true }, "\"" + progress.GetProperty("version").GetInt64() + "\"");
        Assert.Equal(HttpStatusCode.OK, skip.StatusCode);
        var network = await admin.GetAsync("/api/v1/system/network");
        var networkBody = await network.Body();
        using (var confirm = await admin.PutAsync("/api/v1/system/network", new { reach = "local", address = "localhost", port = networkBody.GetProperty("port").GetInt32(), certificate = "self-signed" }, network.ETag()))
        {
            Assert.True(confirm.StatusCode == HttpStatusCode.OK, await confirm.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        }

        using var ready = await admin.GetAsync("/api/v1/setup/progress");
        var readyBody = await ready.Body();
        Assert.True(readyBody.GetProperty("canFinish").GetBoolean());
        Assert.Empty(readyBody.GetProperty("openSteps").EnumerateArray());
        Assert.True(readyBody.GetProperty("escrowSkipped").GetBoolean());
        Assert.True(readyBody.GetProperty("networkConfirmed").GetBoolean());

        using var finish = await admin.PostAsync("/api/v1/setup/finish", null, ready.ETag());
        using var twice = await admin.PostAsync("/api/v1/setup/finish", null, finish.ETag());

        Assert.Equal(HttpStatusCode.OK, finish.StatusCode);
        var finished = await finish.Body();
        Assert.True(finished.GetProperty("finished").GetBoolean());
        Assert.Equal("admin", finished.GetProperty("finishedBy").GetString());
        Assert.Equal(HttpStatusCode.Conflict, twice.StatusCode);
        Assert.Equal("setup.already-finished", await twice.Code());
        Assert.True((await anonymous.JsonAsync("/api/v1/setup")).GetProperty("setupFinished").GetBoolean());
        var audit = await factory.AuditAsync();
        Assert.Single(audit, a => a.Action == "setup.finished" && a.Outcome == AuditOutcome.Success && a.Actor.Name == "admin");
        Assert.Single(audit, a => a.Action == "setup.finished" && a.Outcome == AuditOutcome.Failure);
        Assert.Single(audit, a => a.Action == "setup.escrow-skipped");
    }

    [Fact]
    public async Task TheFinishedMarkerSurvivesARestart()
    {
        using var home = new TempHome();
        await using (var first = new LaganorFactory(home))
        {
            using var admin = await first.CompleteSetupAsync();
            await first.Service<Laganor.Persistence.Identity.ISetupStateStore>().FinishAsync("admin", null, TestContext.Current.CancellationToken);
        }

        await using var second = new LaganorFactory(home);
        using var client = second.Anonymous();

        Assert.True((await client.JsonAsync("/api/v1/setup")).GetProperty("setupFinished").GetBoolean());
    }

    [Theory]
    [InlineData(false, false, false, false, false, false, "open,not-started,not-started,not-started,not-started,not-started,not-started")]
    [InlineData(true, false, false, false, false, false, "done,done,open,not-started,not-started,not-started,not-started")]
    [InlineData(true, true, true, false, false, false, "done,done,done,done,open,not-started,not-started")]
    [InlineData(true, true, true, false, true, false, "done,done,done,done,done,open,not-started")]
    [InlineData(true, false, true, true, false, true, "done,done,open,done,done,done,not-started")]
    [InlineData(true, true, false, false, true, true, "done,done,done,open,not-started,done,not-started")]
    [InlineData(true, true, true, true, false, true, "done,done,done,done,done,done,open")]
    public void StepStatesAreDerivedFromTheFacts(bool admin, bool timeZone, bool key, bool confirmed, bool skipped, bool network, string expected)
    {
        var steps = SetupSteps.Derive(new SetupFacts(admin, timeZone, key, confirmed, skipped, network, false));

        Assert.Equal(expected, string.Join(',', steps.Select(s => s.State)));
        Assert.Equal(Enumerable.Range(1, 7), steps.Select(s => s.Number));
        Assert.Equal(SetupSteps.OpenRequired(steps).Count == 0, steps.Take(6).All(s => s.State == "done"));
    }

    [Fact]
    public async Task UsersChooseTheirOwnLanguage()
    {
        await using var factory = new LaganorFactory();
        using var admin = await factory.CompleteSetupAsync();

        using var turkish = await admin.PutAsync("/api/v1/auth/me/language", new { language = "tr" }, null);
        var me = await admin.JsonAsync("/api/v1/auth/me");
        using var invalid = await admin.PutAsync("/api/v1/auth/me/language", new { language = "de" }, null);
        using var browser = await admin.PutAsync("/api/v1/auth/me/language", new { language = (string?)null }, null);

        Assert.Equal(HttpStatusCode.OK, turkish.StatusCode);
        Assert.Equal("tr", me.GetProperty("user").GetProperty("language").GetString());
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        Assert.Equal(HttpStatusCode.OK, browser.StatusCode);
        Assert.False((await browser.Body()).TryGetProperty("language", out _));
        Assert.Equal(2, (await factory.AuditAsync()).Count(a => a.Action == "user.language-changed" && a.Outcome == AuditOutcome.Success));
    }

    [Fact]
    public async Task TheTimeZoneListHoldsTheMachineZoneAndCurrentOffsets()
    {
        await using var factory = new LaganorFactory();
        using var admin = await factory.CompleteSetupAsync();

        var zones = await admin.JsonAsync("/api/v1/system/time-zones");

        var machine = zones.GetProperty("machine").GetString();
        var list = zones.GetProperty("zones").EnumerateArray().ToList();
        Assert.Contains(list, z => z.GetProperty("id").GetString() == machine);
        Assert.Contains(list, z => z.GetProperty("id").GetString() == "UTC" && z.GetProperty("offsetMinutes").GetInt32() == 0);
        Assert.Contains(list, z => z.GetProperty("id").GetString() == "Europe/Istanbul" && z.GetProperty("offsetMinutes").GetInt32() == 180);
    }
}
