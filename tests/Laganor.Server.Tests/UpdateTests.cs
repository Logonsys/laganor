using System.Net;
using Laganor.Server.Updates;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Xunit;

namespace Laganor.Server.Tests;

public sealed class UpdateTests
{
    private static string Http(string rest) => "http" + Uri.SchemeDelimiter + rest;

    private static string Https(string rest) => "https" + Uri.SchemeDelimiter + rest;

    [Fact]
    public async Task TheCheckReportsEveryStateAndTheOverviewNamesANewVersion()
    {
        await using var factory = new LaganorFactory();
        using var admin = await factory.CompleteSetupAsync();

        var before = await admin.JsonAsync("/api/v1/system/updates");
        var current = await PostJsonAsync(admin, "/api/v1/system/updates/check");
        var calls = factory.Releases.Calls;
        var cached = await PostJsonAsync(admin, "/api/v1/system/updates/check");
        var callsAfterCached = factory.Releases.Calls;

        factory.Releases.Announce("1.4.0");
        factory.Time.Advance(UpdateService.CacheDuration + TimeSpan.FromSeconds(1));
        var available = await PostJsonAsync(admin, "/api/v1/system/updates/check");
        var shown = await admin.JsonAsync("/api/v1/system/updates");
        var overview = await admin.JsonAsync("/api/v1/overview");

        factory.Releases.Announce("1.4.1", security: true);
        factory.Time.Advance(UpdateService.CacheDuration + TimeSpan.FromSeconds(1));
        var security = await PostJsonAsync(admin, "/api/v1/system/updates/check");
        var securityOverview = await admin.JsonAsync("/api/v1/overview");

        Assert.Equal("unchecked", before.GetProperty("state").GetString());
        Assert.Equal(FakeReleaseFeedClient.InstalledVersion, before.GetProperty("currentVersion").GetString());
        Assert.Equal("current", current.GetProperty("state").GetString());
        Assert.Equal("1.3.0", current.GetProperty("latestVersion").GetString());
        Assert.Equal(new Uri(Https("github.com/logonsys/laganor/releases/latest/download/release.json")), factory.Releases.LastFeed);
        Assert.Equal(1, calls);
        Assert.Equal("current", cached.GetProperty("state").GetString());
        Assert.Equal(calls, callsAfterCached);
        Assert.Equal("available", available.GetProperty("state").GetString());
        Assert.Equal("1.4.0", available.GetProperty("latestVersion").GetString());
        Assert.False(available.GetProperty("security").GetBoolean());
        Assert.Equal(Https("github.com/logonsys/laganor/releases/tag/v1.4.0"), available.GetProperty("notes").GetString());
        Assert.Equal("available", shown.GetProperty("state").GetString());
        var warning = Assert.Single(overview.GetProperty("warnings").EnumerateArray(), w => w.GetProperty("code").GetString() == "overview.update-available");
        Assert.Equal("information", warning.GetProperty("severity").GetString());
        Assert.Equal("1.4.0", warning.GetProperty("subject").GetString());
        Assert.True(security.GetProperty("security").GetBoolean());
        var securityWarning = Assert.Single(securityOverview.GetProperty("warnings").EnumerateArray(), w => w.GetProperty("code").GetString() == "overview.security-update-available");
        Assert.Equal("warning", securityWarning.GetProperty("severity").GetString());
        Assert.Contains("Laganor {Latest} is out", factory.Logs.Everything(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task AnAnnouncementChangedAfterSigningOrOutOfReachIsNeverTakenForANewVersion()
    {
        await using var factory = new LaganorFactory();
        using var admin = await factory.CompleteSetupAsync();

        factory.Releases.Tamper("9.9.9");
        var tampered = await PostJsonAsync(admin, "/api/v1/system/updates/check");
        var overview = await admin.JsonAsync("/api/v1/overview");

        factory.Releases.Announce("1.4.0");
        factory.Releases.Unreachable = true;
        factory.Time.Advance(UpdateService.CacheDuration + TimeSpan.FromSeconds(1));
        var unreachable = await PostJsonAsync(admin, "/api/v1/system/updates/check");

        Assert.Equal("invalid", tampered.GetProperty("state").GetString());
        Assert.Equal("updates.signature-invalid", tampered.GetProperty("error").GetString());
        Assert.False(tampered.TryGetProperty("latestVersion", out _));
        Assert.DoesNotContain(overview.GetProperty("warnings").EnumerateArray(), w => w.GetProperty("code").GetString()!.Contains("update", StringComparison.Ordinal));
        Assert.Equal("unreachable", unreachable.GetProperty("state").GetString());
        Assert.Equal("updates.unreachable", unreachable.GetProperty("error").GetString());
    }

    [Fact]
    public async Task TurnedOffTheCheckSendsNothingAndAFeedWithoutTlsIsRefused()
    {
        await using var factory = new LaganorFactory();
        using var admin = await factory.CompleteSetupAsync();

        var settings = await admin.GetAsync("/api/v1/settings/updates");
        var defaults = await admin.JsonAsync("/api/v1/settings/updates");
        using (var plain = await admin.PutAsync("/api/v1/settings/updates", new { enabled = true, feed = Http("mirror.example/release.json") }, settings.ETag()))
        {
            Assert.Equal(HttpStatusCode.BadRequest, plain.StatusCode);
        }

        using (var mirror = await admin.PutAsync("/api/v1/settings/updates", new { enabled = true, feed = Https("mirror.example/laganor/release.json") }, settings.ETag()))
        {
            Assert.Equal(HttpStatusCode.OK, mirror.StatusCode);
        }

        await PostJsonAsync(admin, "/api/v1/system/updates/check");
        var mirrored = factory.Releases.LastFeed;
        settings = await admin.GetAsync("/api/v1/settings/updates");
        using (var off = await admin.PutAsync("/api/v1/settings/updates", new { enabled = false, feed = Https("mirror.example/laganor/release.json") }, settings.ETag()))
        {
            Assert.Equal(HttpStatusCode.OK, off.StatusCode);
        }

        var calls = factory.Releases.Calls;
        factory.Time.Advance(UpdateService.CacheDuration + TimeSpan.FromSeconds(1));
        var disabled = await PostJsonAsync(admin, "/api/v1/system/updates/check");

        Assert.True(defaults.GetProperty("enabled").GetBoolean());
        Assert.Equal(Https("github.com/logonsys/laganor/releases/latest/download/release.json"), defaults.GetProperty("feed").GetString());
        Assert.Equal(new Uri(Https("mirror.example/laganor/release.json")), mirrored);
        Assert.Equal("disabled", disabled.GetProperty("state").GetString());
        Assert.Equal(calls, factory.Releases.Calls);
    }

    [Fact]
    public async Task ABuildWithoutAReleaseKeySendsNothingAndSaysWhy()
    {
        await using var factory = new LaganorFactory().WithServices(services =>
        {
            services.RemoveAll<UpdateCheckEnvironment>();
            services.AddSingleton(new UpdateCheckEnvironment(FakeReleaseFeedClient.InstalledVersion, []));
        });
        using var admin = await factory.CompleteSetupAsync();
        factory.Releases.Announce("9.0.0", security: true);

        var checkedNow = await PostJsonAsync(admin, "/api/v1/system/updates/check");
        var cached = await admin.JsonAsync("/api/v1/system/updates");
        var overview = await admin.JsonAsync("/api/v1/overview");

        Assert.Equal("disabled", checkedNow.GetProperty("state").GetString());
        Assert.Equal("updates.no-key", checkedNow.GetProperty("error").GetString());
        Assert.Equal("updates.no-key", cached.GetProperty("error").GetString());
        Assert.Equal(0, factory.Releases.Calls);
        Assert.DoesNotContain(overview.GetProperty("warnings").EnumerateArray(), w => w.GetProperty("code").GetString()!.Contains("update", StringComparison.Ordinal));
    }

    private static async Task<System.Text.Json.JsonElement> PostJsonAsync(ApiSession client, string path)
    {
        using var response = await client.PostAsync(path);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var document = System.Text.Json.JsonDocument.Parse(await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        return document.RootElement.Clone();
    }
}
