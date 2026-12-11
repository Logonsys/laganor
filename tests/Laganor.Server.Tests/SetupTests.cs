using System.Net;
using Laganor.Core.Identity;
using Laganor.Persistence.Audit;
using Laganor.Server.Hosting;
using Xunit;

namespace Laganor.Server.Tests;

public sealed class SetupTests
{
    [Fact]
    public async Task WhileNoAdministratorExistsOnlyTheSetupEndpointsWork()
    {
        await using var factory = new LaganorFactory();
        using var client = factory.Anonymous();

        var status = await client.JsonAsync("/api/v1/setup");
        using var info = await client.GetAsync("/api/v1/system/info");
        using var signIn = await client.PostAsync("/api/v1/auth/sign-in", new { userName = "x", password = "y" });

        Assert.True(status.GetProperty("setupRequired").GetBoolean());
        Assert.Equal(HttpStatusCode.ServiceUnavailable, info.StatusCode);
        Assert.Equal("server.setup-required", await info.Code());
        Assert.Equal(HttpStatusCode.ServiceUnavailable, signIn.StatusCode);
        Assert.True(factory.Service<ServerState>().SetupRequired);
    }

    [Fact]
    public async Task TheTokenIsGeneratedPrintedAndStoredPrivately()
    {
        await using var factory = new LaganorFactory();
        _ = factory.Services;

        var token = factory.SetupToken;

        Assert.StartsWith(SecureTokens.SetupTokenPrefix, token, StringComparison.Ordinal);
        Assert.Contains(token, factory.SetupConsole.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(token, factory.Logs.Everything(), StringComparison.Ordinal);
        var hardening = factory.Service<Laganor.Core.Platform.IDataDirectoryHardening>();
        Assert.True(hardening.CheckPrivateFile(Path.Combine(factory.Private, "setup-token")).IsHardened);
    }

    [Fact]
    public async Task SetupNeedsTheRightTokenCreatesTheAdministratorAndBurnsTheToken()
    {
        await using var factory = new LaganorFactory();
        using var client = factory.Anonymous();
        var token = factory.SetupToken;

        using var missing = await client.PostAsync("/api/v1/setup", new { userName = "admin", password = TestPasswords.Admin });
        using var wrong = await client.PostAsync("/api/v1/setup", new { token = "lgs_" + new string('A', 43), userName = "admin", password = TestPasswords.Admin });
        using var weak = await client.PostAsync("/api/v1/setup", new { token, userName = "admin", password = TestPasswords.Weak });
        using var created = await client.PostAsync("/api/v1/setup", new { token, userName = "admin", displayName = "Admin", password = TestPasswords.Admin });
        using var again = await client.PostAsync("/api/v1/setup", new { token, userName = "second", password = TestPasswords.Admin });

        Assert.Equal(HttpStatusCode.Forbidden, missing.StatusCode);
        Assert.Equal("setup.token-invalid", await missing.Code());
        Assert.Equal(HttpStatusCode.Forbidden, wrong.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, weak.StatusCode);
        Assert.Equal("identity.password-too-short", (await weak.Body()).GetProperty("errors")[0].GetProperty("code").GetString());
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        Assert.Equal("administrator", (await created.Body()).GetProperty("role").GetString());
        Assert.Equal(HttpStatusCode.Conflict, again.StatusCode);
        Assert.Equal("identity.setup-already-completed", await again.Code());
        Assert.False(File.Exists(Path.Combine(factory.Private, "setup-token")));
        Assert.False(factory.Service<ServerState>().SetupRequired);

        var audit = await factory.AuditAsync();
        Assert.Equal(2, audit.Count(a => a.Action == "setup.rejected" && a.Outcome == AuditOutcome.Failure));
        var completed = Assert.Single(audit, a => a.Action == "setup.completed");
        Assert.Equal("admin", completed.Actor.Name);
        Assert.Equal("127.0.0.1", completed.SourceAddress);
    }

    [Fact]
    public async Task ARegeneratedTokenReplacesThePreviousOneImmediately()
    {
        await using var factory = new LaganorFactory();
        using var client = factory.Anonymous();
        var first = factory.SetupToken;

        var second = factory.Service<SetupTokenFile>().Regenerate();
        using var withFirst = await client.PostAsync("/api/v1/setup", new { token = first, userName = "admin", password = TestPasswords.Admin });
        using var withSecond = await client.PostAsync("/api/v1/setup", new { token = second, userName = "admin", password = TestPasswords.Admin });

        Assert.NotEqual(first, second);
        Assert.Equal(HttpStatusCode.Forbidden, withFirst.StatusCode);
        Assert.Equal(HttpStatusCode.Created, withSecond.StatusCode);
    }

    [Fact]
    public async Task AfterARestartWithAnAdministratorTheServerIsNotInSetupState()
    {
        using var home = new TempHome();
        await using (var first = new LaganorFactory(home))
        {
            using var admin = await first.CompleteSetupAsync();
        }

        await using var second = new LaganorFactory(home);
        using var client = second.Anonymous();
        var status = await client.JsonAsync("/api/v1/setup");

        Assert.False(status.GetProperty("setupRequired").GetBoolean());
        Assert.False(File.Exists(Path.Combine(home.Private, "setup-token")));
        Assert.Empty(second.SetupConsole.ToString());
    }
}
