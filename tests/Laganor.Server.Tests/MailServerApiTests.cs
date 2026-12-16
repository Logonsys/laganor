using System.Net;
using System.Text.Json;
using Xunit;

namespace Laganor.Server.Tests;

public sealed class MailServerApiTests
{
    private static readonly string[] _recipients = ["ops@example.com"];

    private static object SystemChannel() => new
    {
        name = "Operations",
        kind = "email",
        events = new[] { "backup.failed" },
        settings = new { server = "system", to = _recipients },
    };

    private static string EmailServerDefault(JsonElement options)
        => options.GetProperty("kinds").EnumerateArray().Single(k => k.GetProperty("kind").GetString() == "email")
            .GetProperty("fields").EnumerateArray().Single(f => f.GetProperty("name").GetString() == "server")
            .GetProperty("default").GetString()!;

    [Fact]
    public async Task AChannelUsesTheMailServerOnlyOnceItIsSetUp()
    {
        await using var world = await ApiWorld.CreateAsync();

        var before = await world.Admin.JsonAsync("/api/v1/system/mail-server");
        var defaultBefore = EmailServerDefault(await world.Admin.JsonAsync("/api/v1/notification-options"));
        using var refused = await world.Admin.PostAsync("/api/v1/notification-channels", SystemChannel());
        using var notTested = await world.Admin.PostAsync("/api/v1/system/mail-server/test", new { to = "ops@example.com" });
        using (var settings = await world.Admin.GetAsync("/api/v1/settings/mailServer"))
        {
            using var saved = await world.Admin.PutAsync(
                "/api/v1/settings/mailServer",
                new { host = "localhost", port = 1, security = "starttls", user = "relay", from = "Backups <backups@example.com>" },
                settings.ETag());
            Assert.True(saved.StatusCode == HttpStatusCode.OK, (await saved.Body()).ToString());
        }

        using var stored = await world.Admin.PutAsync("/api/v1/system/mail-server/password", new { password = "relay-secret-for-tests" }, null);
        var after = await stored.Body();
        var defaultAfter = EmailServerDefault(await world.Admin.JsonAsync("/api/v1/notification-options"));
        using var created = await world.Admin.PostAsync("/api/v1/notification-channels", SystemChannel());
        using var tested = await world.Admin.PostAsync("/api/v1/system/mail-server/test", new { to = "ops@example.com" });
        var delivery = await tested.Body();
        using var cleared = await world.Admin.DeleteAsync("/api/v1/system/mail-server/password");

        Assert.False(before.GetProperty("configured").GetBoolean());
        Assert.False(before.GetProperty("passwordSet").GetBoolean());
        Assert.Equal("own", defaultBefore);
        Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        Assert.Contains("notify.mail-server-not-set", (await refused.Body()).ToString(), StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.Conflict, notTested.StatusCode);
        Assert.Equal("notify.mail-server-not-set", await notTested.Code());
        Assert.True(after.GetProperty("configured").GetBoolean());
        Assert.True(after.GetProperty("passwordSet").GetBoolean());
        Assert.Equal("system", defaultAfter);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        Assert.Equal(HttpStatusCode.OK, tested.StatusCode);
        Assert.Equal("failed", delivery.GetProperty("outcome").GetString());
        Assert.Equal("mail-server", delivery.GetProperty("channelId").GetString());
        Assert.False((await cleared.Body()).GetProperty("passwordSet").GetBoolean());
        var audit = await world.Factory.AuditAsync();
        Assert.Contains(audit, a => a.Action == "mail-server.password-set");
        Assert.Contains(audit, a => a.Action == "mail-server.password-cleared");
        Assert.Contains(audit, a => a.Action == "mail-server.tested");
        Assert.DoesNotContain(audit, a => (a.Detail ?? "").Contains("relay-secret-for-tests", StringComparison.Ordinal));
    }

    [Fact]
    public async Task TheMailServerSettingsAreCheckedBeforeTheyAreStored()
    {
        await using var world = await ApiWorld.CreateAsync();
        using var settings = await world.Admin.GetAsync("/api/v1/settings/mailServer");

        using var withoutSender = await world.Admin.PutAsync("/api/v1/settings/mailServer", new { host = "smtp.example.com", port = 587, security = "starttls" }, settings.ETag());
        using var badPort = await world.Admin.PutAsync("/api/v1/settings/mailServer", new { host = "smtp.example.com", port = 70000, security = "starttls", from = "backups@example.com" }, settings.ETag());
        using var plainSignIn = await world.Admin.PutAsync("/api/v1/settings/mailServer", new { host = "smtp.example.com", port = 25, security = "none", user = "relay", from = "backups@example.com" }, settings.ETag());
        using var emptyPassword = await world.Admin.PutAsync("/api/v1/system/mail-server/password", new { password = "" }, null);

        Assert.Equal(HttpStatusCode.BadRequest, withoutSender.StatusCode);
        Assert.Contains("mailServer.from", (await withoutSender.Body()).ToString(), StringComparison.Ordinal);
        Assert.Contains("mailServer.port", (await badPort.Body()).ToString(), StringComparison.Ordinal);
        Assert.Contains("mailServer.security", (await plainSignIn.Body()).ToString(), StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.BadRequest, emptyPassword.StatusCode);
    }
}
