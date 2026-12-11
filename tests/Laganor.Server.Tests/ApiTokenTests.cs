using System.Net;
using System.Security.Cryptography;
using System.Text;
using Laganor.Core.Identity;
using Laganor.Persistence.Identity;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Laganor.Server.Tests;

public sealed class ApiTokenTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task ATokenIsShownOnceAndOnlyItsHashIsStored()
    {
        await using var factory = new LaganorFactory();
        using var admin = await factory.CompleteSetupAsync();

        using var created = await admin.PostAsync("/api/v1/tokens", new { name = "backup-bot" });
        var body = await created.Body();
        var secret = body.GetProperty("token").GetString()!;
        var list = await admin.JsonAsync("/api/v1/tokens");

        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        Assert.StartsWith(SecureTokens.ApiTokenPrefix, secret, StringComparison.Ordinal);
        Assert.Equal(secret[..SecureTokens.DisplayPrefixLength], body.GetProperty("details").GetProperty("prefix").GetString());
        Assert.Equal("administrator", body.GetProperty("details").GetProperty("role").GetString());
        var listed = Assert.Single(list.EnumerateArray());
        Assert.DoesNotContain(secret, listed.ToString(), StringComparison.Ordinal);
        Assert.False(listed.TryGetProperty("token", out _));
        Assert.NotNull(await factory.Service<IApiTokenStore>().FindByTokenHashAsync(SHA256.HashData(Encoding.UTF8.GetBytes(secret)), Ct));
        SqliteConnection.ClearAllPools();
        foreach (var file in Directory.GetFiles(factory.Private, "laganor.db*"))
        {
            var bytes = await ReadSharedAsync(file);
            Assert.False(Contains(bytes, Encoding.UTF8.GetBytes(secret)), $"{Path.GetFileName(file)} contains the token");
            Assert.False(Contains(bytes, Encoding.UTF8.GetBytes(secret[SecureTokens.DisplayPrefixLength..])), $"{Path.GetFileName(file)} contains the secret part");
        }
    }

    [Fact]
    public async Task ATokenAuthenticatesTracksUseAndCanBeRevoked()
    {
        await using var factory = new LaganorFactory();
        using var admin = await factory.CompleteSetupAsync();
        var secret = await AuthenticationTests.CreateTokenAsync(admin, "ci");
        using var bearer = ApiSession.WithToken(factory.RawClient(), secret);
        bearer.Client.DefaultRequestHeaders.Add(TestNetworkFilter.RemoteHeader, "198.51.100.20");

        var me = await bearer.JsonAsync("/api/v1/auth/me");
        var info = await bearer.JsonAsync("/api/v1/system/info");
        var listed = (await admin.JsonAsync("/api/v1/tokens"))[0];
        using var revoke = await admin.DeleteAsync($"/api/v1/tokens/{listed.GetProperty("id").GetString()}");
        using var after = await bearer.GetAsync("/api/v1/auth/me");
        using var garbage = ApiSession.WithToken(factory.RawClient(), "lgn_" + new string('x', 43));
        using var garbageResponse = await garbage.GetAsync("/api/v1/auth/me");

        Assert.Equal("token", me.GetProperty("authenticationMethod").GetString());
        Assert.False(me.TryGetProperty("csrfToken", out _));
        Assert.Equal("Laganor", info.GetProperty("product").GetString());
        Assert.Equal("198.51.100.20", listed.GetProperty("lastUsedAddress").GetString());
        Assert.True(listed.TryGetProperty("lastUsedUtc", out _));
        Assert.Equal(HttpStatusCode.NoContent, revoke.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, after.StatusCode);
        Assert.Equal("Bearer", after.Headers.WwwAuthenticate.ToString());
        Assert.Equal(HttpStatusCode.Unauthorized, garbageResponse.StatusCode);
    }

    [Fact]
    public async Task ATokenExpires()
    {
        await using var factory = new LaganorFactory();
        using var admin = await factory.CompleteSetupAsync();
        var secret = await AuthenticationTests.CreateTokenAsync(admin, "short-lived", expiresUtc: factory.Time.GetUtcNow().AddHours(1));
        using var bearer = ApiSession.WithToken(factory.RawClient(), secret);
        using var pastExpiry = await admin.PostAsync("/api/v1/tokens", new { name = "past", expiresUtc = factory.Time.GetUtcNow().AddMinutes(-1) });

        using var before = await bearer.GetAsync("/api/v1/auth/me");
        factory.Time.Advance(TimeSpan.FromMinutes(61));
        using var after = await bearer.GetAsync("/api/v1/auth/me");

        Assert.Equal(HttpStatusCode.BadRequest, pastExpiry.StatusCode);
        Assert.Equal(HttpStatusCode.OK, before.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, after.StatusCode);
    }

    [Fact]
    public async Task ATokenCanBeNarrowerThanItsUserButNeverWider()
    {
        await using var factory = new LaganorFactory();
        using var admin = await factory.CompleteSetupAsync();
        var operatorId = await LaganorFactory.CreateUserAsync(admin, "op", UserRole.Operator);
        using var op = await factory.SignInAsync("op", TestPasswords.Other);

        var narrow = await AuthenticationTests.CreateTokenAsync(admin, "read-only", role: "viewer");
        using var wider = await op.PostAsync("/api/v1/tokens", new { name = "escalate", role = "administrator" });
        var operatorToken = await AuthenticationTests.CreateTokenAsync(op, "op-token");
        using var narrowClient = ApiSession.WithToken(factory.RawClient(), narrow);
        using var narrowUsers = await narrowClient.GetAsync("/api/v1/users");
        var narrowMe = await narrowClient.JsonAsync("/api/v1/auth/me");
        using var current = await admin.GetAsync($"/api/v1/users/{operatorId}");
        using var demote = await admin.PutAsync($"/api/v1/users/{operatorId}/role", new { role = "viewer" }, current.ETag());
        using var operatorClient = ApiSession.WithToken(factory.RawClient(), operatorToken);
        var demotedMe = await operatorClient.JsonAsync("/api/v1/auth/me");
        using var tokenCreatesToken = await narrowClient.PostAsync("/api/v1/tokens", new { name = "chain" });

        Assert.Equal(HttpStatusCode.BadRequest, wider.StatusCode);
        Assert.Equal("persistence.value-out-of-range", (await wider.Body()).GetProperty("errors")[0].GetProperty("code").GetString());
        Assert.Equal(HttpStatusCode.Forbidden, narrowUsers.StatusCode);
        Assert.Equal("viewer", narrowMe.GetProperty("effectiveRole").GetString());
        Assert.Equal(HttpStatusCode.OK, demote.StatusCode);
        Assert.Equal("viewer", demotedMe.GetProperty("effectiveRole").GetString());
        Assert.Equal(HttpStatusCode.Forbidden, tokenCreatesToken.StatusCode);
    }

    [Fact]
    public async Task UsersSeeAndRevokeOnlyTheirOwnTokensWhileAdministratorsSeeAll()
    {
        await using var factory = new LaganorFactory();
        using var admin = await factory.CompleteSetupAsync();
        var viewerId = await LaganorFactory.CreateUserAsync(admin, "vera", UserRole.Viewer);
        using var vera = await factory.SignInAsync("vera", TestPasswords.Other);
        await AuthenticationTests.CreateTokenAsync(admin, "admin-token");
        await AuthenticationTests.CreateTokenAsync(vera, "vera-token");

        var adminTokenId = (await admin.JsonAsync("/api/v1/tokens"))[0].GetProperty("id").GetString();
        var veraTokens = await vera.JsonAsync("/api/v1/tokens");
        using var veraRevokesAdmin = await vera.DeleteAsync($"/api/v1/tokens/{adminTokenId}");
        var adminViewOfVera = await admin.JsonAsync($"/api/v1/users/{viewerId}/tokens");
        using var adminRevokesVera = await admin.DeleteAsync($"/api/v1/tokens/{adminViewOfVera[0].GetProperty("id").GetString()}");

        Assert.Equal("vera-token", Assert.Single(veraTokens.EnumerateArray()).GetProperty("name").GetString());
        Assert.Equal(HttpStatusCode.NotFound, veraRevokesAdmin.StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, adminRevokesVera.StatusCode);
    }

    private static async Task<byte[]> ReadSharedAsync(string path)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var memory = new MemoryStream();
        await stream.CopyToAsync(memory, Ct);
        return memory.ToArray();
    }

    private static bool Contains(byte[] haystack, byte[] needle) => haystack.AsSpan().IndexOf(needle) >= 0;
}
