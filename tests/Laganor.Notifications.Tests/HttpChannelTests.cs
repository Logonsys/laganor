using System.Net;
using System.Net.Sockets;
using System.Text.Json.Nodes;
using Laganor.Core.Notifications;
using Laganor.Storage.Contract;
using Xunit;

namespace Laganor.Notifications.Tests;

public sealed class HttpChannelTests : IAsyncLifetime
{
    private readonly FakeHttpReceiver _receiver = new();
    private readonly HttpDelivery _http = new();
    private readonly TestTimeProvider _time = new(Samples.Now);

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public async ValueTask DisposeAsync()
    {
        _http.Dispose();
        await _receiver.DisposeAsync();
    }

    private static NotificationChannel Webhook() => Samples.Channel(WebhookProvider.ProviderKind, settings: new JsonObject { [WebhookProvider.AllowHttpSetting] = true });

    [Fact]
    public async Task TheWebhookPostsTheDocumentedPayloadSignedAndWithTheBearerToken()
    {
        var provider = new WebhookProvider(_http, _time);
        var secrets = new MemorySecrets()
            .Set("ops", WebhookProvider.UrlSecret, _receiver.Address)
            .Set("ops", WebhookProvider.BearerSecret, "token-for-tests")
            .Set("ops", WebhookProvider.SigningSecret, "signing-secret-for-tests");

        await provider.SendAsync(Webhook(), Samples.Message(), secrets, Token);

        var request = Assert.Single(_receiver.Requests);
        Assert.Equal("POST", request.Method);
        Assert.Equal("/hooks/laganor?token=abc", request.Path);
        Assert.StartsWith("application/json", request.Headers["Content-Type"], StringComparison.Ordinal);
        Assert.Equal("Bearer token-for-tests", request.Headers["Authorization"]);
        Assert.Equal(NotificationEventKinds.BackupPartial, request.Headers[WebhookProvider.EventHeader]);
        Assert.StartsWith("Laganor/", request.Headers["User-Agent"], StringComparison.Ordinal);
        var timestamp = request.Headers[WebhookProvider.TimestampHeader];
        Assert.Equal(Samples.Now.ToUnixTimeSeconds().ToString(System.Globalization.CultureInfo.InvariantCulture), timestamp);
        Assert.Equal(WebhookProvider.Sign("signing-secret-for-tests", timestamp, request.Body), request.Headers[WebhookProvider.SignatureHeader]);

        var payload = request.Json;
        Assert.Equal(1, payload["version"]!.GetValue<int>());
        Assert.Equal("backup.completed-with-errors", payload["event"]!.GetValue<string>());
        Assert.Equal("warning", payload["severity"]!.GetValue<string>());
        Assert.Equal("2026-12-04T02:15:30.000Z", payload["occurredUtc"]!.GetValue<string>());
        Assert.Equal("backup-01", payload["server"]!.GetValue<string>());
        Assert.Equal("erp", payload["source"]!["id"]!.GetValue<string>());
        Assert.Equal(724, payload["durationSeconds"]!.GetValue<double>());
        Assert.Equal("Sales <archive>", payload["units"]![1]!["name"]!.GetValue<string>());
        Assert.Equal("storage.access-denied", payload["units"]![1]!["failureCode"]!.GetValue<string>());
        Assert.Equal("Backup completed with errors: ERP production", payload["subject"]!.GetValue<string>());
    }

    [Fact]
    public async Task WithoutASigningSecretOrTokenNoSuchHeaderIsSent()
    {
        var provider = new WebhookProvider(_http, _time);

        await provider.SendAsync(Webhook(), Samples.Message(), new MemorySecrets().Set("ops", WebhookProvider.UrlSecret, _receiver.Address), Token);

        var request = Assert.Single(_receiver.Requests);
        Assert.False(request.Headers.ContainsKey("Authorization"));
        Assert.False(request.Headers.ContainsKey(WebhookProvider.SignatureHeader));
    }

    [Theory]
    [InlineData(500, NotificationErrors.Rejected, true)]
    [InlineData(429, NotificationErrors.Rejected, true)]
    [InlineData(400, NotificationErrors.Rejected, false)]
    [InlineData(403, NotificationErrors.AuthenticationFailed, false)]
    [InlineData(302, NotificationErrors.Rejected, false)]
    public async Task AnAnswerThatIsNotASuccessIsAFailureAndOnlyServerTroubleIsWorthRetrying(int status, string code, bool transient)
    {
        _receiver.Statuses.Enqueue(status);
        var provider = new WebhookProvider(_http, _time);

        var failure = await Assert.ThrowsAsync<NotificationException>(() =>
            provider.SendAsync(Webhook(), Samples.Message(), new MemorySecrets().Set("ops", WebhookProvider.UrlSecret, _receiver.Address), Token));

        Assert.Equal(code, failure.Code);
        Assert.Equal(transient, failure.Transient);
        Assert.Equal("HTTP " + status.ToString(System.Globalization.CultureInfo.InvariantCulture), failure.Message);
        Assert.DoesNotContain("token=abc", failure.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task AReceiverThatDoesNotListenIsUnreachableAndWorthRetrying()
    {
        var closed = new TcpListener(IPAddress.Loopback, 0);
        closed.Start();
        var port = ((IPEndPoint)closed.LocalEndpoint).Port;
        closed.Stop();
        var provider = new WebhookProvider(_http, _time);
        var address = string.Create(System.Globalization.CultureInfo.InvariantCulture, $"http:{"/"}{"/"}127.0.0.1:{port}/hook");

        var failure = await Assert.ThrowsAsync<NotificationException>(() =>
            provider.SendAsync(Webhook(), Samples.Message(), new MemorySecrets().Set("ops", WebhookProvider.UrlSecret, address), Token));

        Assert.Equal(NotificationErrors.Unreachable, failure.Code);
        Assert.True(failure.Transient);
    }

    [Fact]
    public async Task AnUnencryptedAddressIsRefusedUnlessTheChannelAllowsIt()
    {
        var provider = new WebhookProvider(_http, _time);
        var channel = Samples.Channel(WebhookProvider.ProviderKind);

        Assert.Equal(NotificationErrors.InsecureAddress, provider.ValidateSecret(channel, WebhookProvider.UrlSecret, _receiver.Address)?.Code);
        Assert.Null(provider.ValidateSecret(Webhook(), WebhookProvider.UrlSecret, _receiver.Address));
        Assert.Null(provider.ValidateSecret(channel, WebhookProvider.UrlSecret, "https:" + "/" + "/hooks.example.com/x"));
        Assert.Equal(NotificationErrors.SettingInvalid, provider.ValidateSecret(channel, WebhookProvider.UrlSecret, "https:" + "/" + "/user:pw@hooks.example.com/x")?.Code);
        Assert.Equal(NotificationErrors.SettingInvalid, provider.ValidateSecret(channel, WebhookProvider.UrlSecret, "ftp:" + "/" + "/hooks.example.com/x")?.Code);
        var failure = await Assert.ThrowsAsync<NotificationException>(() =>
            provider.SendAsync(channel, Samples.Message(), new MemorySecrets().Set("ops", WebhookProvider.UrlSecret, _receiver.Address), Token));
        Assert.Equal(NotificationErrors.InsecureAddress, failure.Code);
        Assert.Empty(_receiver.Requests);
    }

    [Fact]
    public async Task AChannelWithoutAStoredAddressFailsWithoutSendingAnything()
    {
        var failure = await Assert.ThrowsAsync<NotificationException>(() =>
            new WebhookProvider(_http, _time).SendAsync(Webhook(), Samples.Message(), new MemorySecrets(), Token));

        Assert.Equal(NotificationErrors.SecretMissing, failure.Code);
        Assert.False(failure.Transient);
    }

    [Fact]
    public async Task TeamsReceivesAnAdaptiveCardWithTheFactsAndTheBackups()
    {
        _http.AllowLoopbackHttp = true;
        var provider = new TeamsProvider(_http);

        await provider.SendAsync(Samples.Channel(TeamsProvider.ProviderKind), Samples.Message(), new MemorySecrets().Set("ops", ChatWebhookProvider.UrlSecret, _receiver.Address), Token);

        var payload = Assert.Single(_receiver.Requests).Json;
        Assert.Equal("message", payload["type"]!.GetValue<string>());
        var attachment = payload["attachments"]![0]!;
        Assert.Equal("application/vnd.microsoft.card.adaptive", attachment["contentType"]!.GetValue<string>());
        var body = attachment["content"]!["body"]!.AsArray();
        Assert.Equal("Backup completed with errors: ERP production", body[0]!["text"]!.GetValue<string>());
        Assert.Equal("Source", body[2]!["facts"]![1]!["title"]!.GetValue<string>());
        Assert.Equal("Sales <archive>", body[4]!["facts"]![0]!["title"]!.GetValue<string>());
    }

    [Fact]
    public async Task SlackReceivesEscapedTextSoThatNamesCannotBecomeMarkup()
    {
        _http.AllowLoopbackHttp = true;
        var provider = new SlackProvider(_http);

        await provider.SendAsync(Samples.Channel(SlackProvider.ProviderKind), Samples.Message(), new MemorySecrets().Set("ops", ChatWebhookProvider.UrlSecret, _receiver.Address), Token);

        var payload = Assert.Single(_receiver.Requests).Json;
        Assert.Equal("Backup completed with errors: ERP production", payload["text"]!.GetValue<string>());
        var units = payload["blocks"]![2]!["text"]!["text"]!.GetValue<string>();
        Assert.Contains("Sales &lt;archive&gt;: full, failed", units, StringComparison.Ordinal);
        Assert.DoesNotContain("<archive>", units, StringComparison.Ordinal);
    }

    [Fact]
    public void ChatChannelsAcceptOnlyEncryptedAddresses()
    {
        var provider = new SlackProvider(_http);

        Assert.Equal(NotificationErrors.InsecureAddress, provider.ValidateSecret(Samples.Channel(SlackProvider.ProviderKind), ChatWebhookProvider.UrlSecret, _receiver.Address)?.Code);
        Assert.Null(provider.ValidateSecret(Samples.Channel(SlackProvider.ProviderKind), ChatWebhookProvider.UrlSecret, "https:" + "/" + "/hooks.slack.com/services/T/B/x"));
    }
}
