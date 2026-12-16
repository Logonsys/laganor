using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using Laganor.Notifications;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Laganor.Server.Tests;

internal sealed class HookReceiver : IAsyncDisposable
{
    private readonly WebApplication _app;
    private int _beats;

    private HookReceiver(WebApplication app)
    {
        _app = app;
    }

    public ConcurrentQueue<(JsonElement Body, string? Signature, string? Event)> Received { get; } = new();

    public int Status { get; set; } = 200;

    public int Beats => Volatile.Read(ref _beats);

    public string BeatAddress => Address.Replace("/hook/", "/beat/", StringComparison.Ordinal);

    public string Address => _app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First() + "/hook/receiver-secret-path";

    public IEnumerable<string> Events => Received.Select(r => r.Event ?? "");

    public static async Task<HookReceiver> StartAsync()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http:" + "/" + "/127.0.0.1:0");
        var app = builder.Build();
        var receiver = new HookReceiver(app);
        app.MapPost("/hook/{secret}", async (HttpContext context) =>
        {
            using var document = await JsonDocument.ParseAsync(context.Request.Body, cancellationToken: context.RequestAborted);
            receiver.Received.Enqueue((
                document.RootElement.Clone(),
                context.Request.Headers[WebhookProvider.SignatureHeader].FirstOrDefault(),
                context.Request.Headers[WebhookProvider.EventHeader].FirstOrDefault()));
            return Results.StatusCode(receiver.Status);
        });
        app.MapGet("/beat/{secret}", () =>
        {
            Interlocked.Increment(ref receiver._beats);
            return Results.StatusCode(receiver.Status);
        });
        await app.StartAsync(TestContext.Current.CancellationToken);
        return receiver;
    }

    public ValueTask DisposeAsync() => _app.DisposeAsync();
}

public sealed class NotificationApiTests
{
    private static readonly string[] _everything =
    [
        "backup.failed", "backup.completed-with-errors", "backup.missed", "backup.overdue", "backup.succeeded",
        "restore.failed", "restore.completed-with-errors", "restore.succeeded",
    ];

    private static readonly string[] _failedOnly = ["backup.failed"];
    private static readonly string[] _withUnknown = ["backup.failed", "backup.imagined"];
    private static readonly string[] _recipients = ["ops@example.com"];

    private static object Hook(HookReceiver receiver, string name = "Operations", string[]? events = null, string[]? sourceIds = null, string language = "en") => new
    {
        name,
        kind = "webhook",
        language,
        events = events ?? _everything,
        sourceIds,
        settings = new { allowHttp = true },
        secrets = new { url = receiver.Address, signingsecret = "signing-secret-for-tests" },
    };

    private static Task IdleAsync(ApiWorld world) => world.Factory.Service<NotificationDispatcher>().WhenIdleAsync();

    private static async Task<JsonElement> CreateAsync(ApiWorld world, object body)
    {
        using var response = await world.Admin.PostAsync("/api/v1/notification-channels", body);
        var json = await response.Body();
        Assert.True(response.StatusCode == HttpStatusCode.Created, json.ToString());
        return json;
    }

    [Fact]
    public async Task TheOptionsListEveryKindWithItsFieldsTheEventsAndTheLanguages()
    {
        await using var world = await ApiWorld.CreateAsync();

        var options = await world.Admin.JsonAsync("/api/v1/notification-options");

        var kinds = options.GetProperty("kinds").EnumerateArray().ToList();
        Assert.Equal(["email", "webhook", "teams", "slack"], kinds.Select(k => k.GetProperty("kind").GetString()));
        var email = kinds[0].GetProperty("fields").EnumerateArray().ToList();
        Assert.Equal(["server", "host", "port", "security", "user", "password", "from", "to"], email.Select(f => f.GetProperty("name").GetString()));
        Assert.Equal(["own", "system"], email[0].GetProperty("choices").EnumerateArray().Select(c => c.GetString()));
        Assert.Equal("server=own|", email.Single(f => f.GetProperty("name").GetString() == "host").GetProperty("visibleWhen").GetString());
        Assert.True(email.Single(f => f.GetProperty("name").GetString() == "password").GetProperty("secret").GetBoolean());
        Assert.Equal(["starttls", "tls", "none"], email.Single(f => f.GetProperty("name").GetString() == "security").GetProperty("choices").EnumerateArray().Select(c => c.GetString()));
        Assert.Equal(_everything, options.GetProperty("events").EnumerateArray().Select(e => e.GetString()));
        Assert.Equal(
            ["backup.failed", "backup.completed-with-errors", "backup.missed", "backup.overdue", "restore.failed", "restore.completed-with-errors"],
            options.GetProperty("defaultEvents").EnumerateArray().Select(e => e.GetString()));
        Assert.Equal(["en", "tr"], options.GetProperty("languages").EnumerateArray().Select(e => e.GetString()));
    }

    [Fact]
    public async Task AChannelIsCreatedChangedSwitchedOffAndDeletedWithoutEverReturningItsSecrets()
    {
        await using var world = await ApiWorld.CreateAsync();
        await using var receiver = await HookReceiver.StartAsync();

        using var created = await world.Admin.PostAsync("/api/v1/notification-channels", Hook(receiver));
        var channel = await created.Body();
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        Assert.Equal("operations", channel.GetProperty("id").GetString());
        Assert.Equal("/api/v1/notification-channels/operations", created.Headers.Location?.OriginalString);
        Assert.Equal(
            [("url", true), ("bearertoken", false), ("signingsecret", true)],
            channel.GetProperty("secrets").EnumerateArray().Select(s => (s.GetProperty("name").GetString()!, s.GetProperty("set").GetBoolean())));
        Assert.False(channel.TryGetProperty("lastDelivery", out _));
        Assert.DoesNotContain("receiver-secret-path", channel.ToString(), StringComparison.Ordinal);

        using var withoutVersion = await world.Admin.PutAsync("/api/v1/notification-channels/operations", new { name = "On call" }, null);
        Assert.Equal(HttpStatusCode.PreconditionRequired, withoutVersion.StatusCode);
        using var updated = await world.Admin.PutAsync("/api/v1/notification-channels/operations", new { name = "On call", language = "tr", events = _failedOnly }, created.ETag());
        var changed = await updated.Body();
        Assert.True(updated.IsSuccessStatusCode, changed.ToString());
        Assert.Equal(("On call", "tr", 2), (changed.GetProperty("name").GetString(), changed.GetProperty("language").GetString(), changed.GetProperty("version").GetInt32()));
        Assert.True(changed.GetProperty("secrets")[0].GetProperty("set").GetBoolean());
        using var stale = await world.Admin.PutAsync("/api/v1/notification-channels/operations", new { name = "Late" }, created.ETag());
        Assert.Equal(HttpStatusCode.PreconditionFailed, stale.StatusCode);
        using var otherKind = await world.Admin.PutAsync("/api/v1/notification-channels/operations", new { kind = "slack" }, updated.ETag());
        Assert.Equal(HttpStatusCode.BadRequest, otherKind.StatusCode);

        using var disabled = await world.Admin.PostAsync("/api/v1/notification-channels/operations/disable", null, updated.ETag());
        Assert.False((await disabled.Body()).GetProperty("enabled").GetBoolean());
        var list = await world.Admin.JsonAsync("/api/v1/notification-channels");
        Assert.Equal("On call", Assert.Single(list.EnumerateArray()).GetProperty("name").GetString());

        using var deleted = await world.Admin.DeleteAsync("/api/v1/notification-channels/operations", disabled.ETag());
        Assert.Equal(HttpStatusCode.NoContent, deleted.StatusCode);
        using var gone = await world.Admin.GetAsync("/api/v1/notification-channels/operations");
        Assert.Equal(HttpStatusCode.NotFound, gone.StatusCode);
        var audit = await world.Factory.AuditAsync();
        Assert.Equal(
            ["notification-channel.created", "notification-channel.updated", "notification-channel.disabled", "notification-channel.deleted"],
            audit.Where(a => a.Action.StartsWith("notification-channel.", StringComparison.Ordinal)).Select(a => a.Action).Reverse());
        Assert.All(audit, a => Assert.DoesNotContain("receiver-secret-path", a.Detail ?? "", StringComparison.Ordinal));
    }

    [Fact]
    public async Task InvalidChannelsAreRefusedWithFieldCodesAndTextInTheLanguageOfTheCaller()
    {
        await using var world = await ApiWorld.CreateAsync();
        await using var receiver = await HookReceiver.StartAsync();

        using var insecure = await world.Admin.PostAsync("/api/v1/notification-channels", new
        {
            name = "Plain",
            kind = "webhook",
            events = _withUnknown,
            secrets = new { url = receiver.Address },
        });
        using var unknownSource = await world.Admin.PostAsync("/api/v1/notification-channels", Hook(receiver, sourceIds: ["nowhere"]));
        using var mail = await world.Admin.PostAsync("/api/v1/notification-channels", new
        {
            name = "Mail",
            kind = "email",
            events = _failedOnly,
            settings = new { host = "smtp.example.com", port = 25, security = "none", user = "mailer", from = "laganor@example.com", to = _recipients },
            secrets = new { password = "mail-secret-for-tests" },
        });

        Assert.Equal(HttpStatusCode.BadRequest, insecure.StatusCode);
        var errors = (await insecure.Body()).GetProperty("errors").EnumerateArray().ToList();
        Assert.Equal(
            [("events", "notify.event-unknown"), ("secrets.url", "notify.insecure-address")],
            errors.Select(e => (e.GetProperty("field").GetString()!, e.GetProperty("code").GetString()!)));
        Assert.Equal("This would send data without encryption.", errors[1].GetProperty("message").GetString());
        Assert.Equal(("sourceIds", "notify.source-unknown"), await FirstErrorAsync(unknownSource));
        Assert.Equal(("settings.security", "notify.insecure-address"), await FirstErrorAsync(mail));
        Assert.Empty((await world.Admin.JsonAsync("/api/v1/notification-channels")).EnumerateArray());
    }

    private static async Task<(string Field, string Code)> FirstErrorAsync(HttpResponseMessage response)
    {
        var body = await response.Body();
        Assert.True(response.StatusCode == HttpStatusCode.BadRequest, body.ToString());
        var error = body.GetProperty("errors")[0];
        return (error.GetProperty("field").GetString()!, error.GetProperty("code").GetString()!);
    }

    [Fact]
    public async Task ATestMessageReportsWhatTheReceiverAnsweredAndIsAudited()
    {
        await using var world = await ApiWorld.CreateAsync();
        await using var receiver = await HookReceiver.StartAsync();
        await CreateAsync(world, Hook(receiver));

        using var delivered = await world.Admin.PostAsync("/api/v1/notification-channels/operations/test");
        receiver.Status = 500;
        using var failed = await world.Admin.PostAsync("/api/v1/notification-channels/operations/test");

        var ok = await delivered.Body();
        var bad = await failed.Body();
        Assert.True(delivered.IsSuccessStatusCode, ok.ToString());
        Assert.Equal("delivered", ok.GetProperty("outcome").GetString());
        Assert.Equal(("failed", "notify.rejected", "The receiver refused the message.", "HTTP 500", 1),
            (bad.GetProperty("outcome").GetString(), bad.GetProperty("errorCode").GetString(), bad.GetProperty("errorMessage").GetString(), bad.GetProperty("detail").GetString(), bad.GetProperty("attempts").GetInt32()));
        var (body, signature, kind) = receiver.Received.First();
        Assert.Equal("test", kind);
        Assert.StartsWith("sha256=", signature, StringComparison.Ordinal);
        Assert.Equal("test", body.GetProperty("event").GetString());

        var channel = await world.Admin.JsonAsync("/api/v1/notification-channels/operations");
        Assert.Equal("failed", channel.GetProperty("lastDelivery").GetProperty("outcome").GetString());
        Assert.True(channel.TryGetProperty("lastDeliveredUtc", out _));
        var log = await world.Admin.JsonAsync("/api/v1/notification-deliveries?channelId=operations");
        Assert.Equal(2, log.GetProperty("total").GetInt32());
        Assert.Equal("failed", log.GetProperty("items")[0].GetProperty("outcome").GetString());
        Assert.DoesNotContain("receiver-secret-path", log.ToString(), StringComparison.Ordinal);
        var tested = (await world.Factory.AuditAsync()).Where(a => a.Action == "notification-channel.tested").ToList();
        Assert.Equal(2, tested.Count);
        Assert.Contains("notify.rejected", tested[0].Detail!, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ABackupRunReachesTheChannelsThatCarryItsResultAndItsSource()
    {
        await using var world = await ApiWorld.CreateAsync();
        await using var all = await HookReceiver.StartAsync();
        await using var failures = await HookReceiver.StartAsync();
        await using var elsewhere = await HookReceiver.StartAsync();
        await world.CreateKeyAsync();
        await world.CreateTargetAsync("vault");
        await world.CreateSourceAsync("erp");
        await world.CreateSourceAsync("crm");
        await CreateAsync(world, Hook(all, "Everything", language: "tr"));
        await CreateAsync(world, Hook(failures, "Failures", ["backup.failed", "backup.completed-with-errors"]));
        await CreateAsync(world, Hook(elsewhere, "Other source", sourceIds: ["crm"]));

        await world.BackupAsync("erp");
        await IdleAsync(world);
        world.Engine.FailBackupFor.Add("sales");
        var started = await world.StartRunAsync("erp");
        await world.WaitForOperationAsync(started.GetProperty("id").GetString()!);
        await IdleAsync(world);

        Assert.Equal(["backup.succeeded", "backup.completed-with-errors"], all.Events);
        Assert.Equal(["backup.completed-with-errors"], failures.Events);
        Assert.Empty(elsewhere.Received);
        var success = all.Received.First().Body;
        Assert.Equal(("erp", "admin", "manual"), (success.GetProperty("source").GetProperty("id").GetString(), success.GetProperty("startedBy").GetString(), success.GetProperty("trigger").GetString()));
        Assert.StartsWith("Yedekleme ba\u015far\u0131l\u0131", success.GetProperty("subject").GetString(), StringComparison.Ordinal);
        var partial = failures.Received.Single().Body;
        var failedUnit = partial.GetProperty("units").EnumerateArray().Single(u => u.GetProperty("outcome").GetString() == "failed");
        Assert.Equal("sales", failedUnit.GetProperty("name").GetString());
        var log = await world.Admin.JsonAsync("/api/v1/notification-deliveries");
        Assert.Equal(3, log.GetProperty("total").GetInt32());
        Assert.All(log.GetProperty("items").EnumerateArray(), d => Assert.Equal(("delivered", "erp"), (d.GetProperty("outcome").GetString(), d.GetProperty("sourceId").GetString())));
    }

    [Fact]
    public async Task ARestoreIsReportedUnlessItWasCancelledOrTheCallerAskedForSilence()
    {
        await using var world = await CatalogAndRestoreApiTests.BackedUpWorldAsync();
        await using var receiver = await HookReceiver.StartAsync();
        await CreateAsync(world, Hook(receiver, events: ["restore.succeeded", "restore.completed-with-errors", "restore.failed"]));
        object Request(string name, bool? notify = null, bool drill = false)
            => new { database = "sales", point = new { kind = "latest" }, mode = "new-database", newName = name, check = drill, drill, notify };

        await RestoreAsync(world, Request("sales_one"));
        await RestoreAsync(world, Request("sales_quiet", notify: false));
        world.Engine.RestoreFake.CheckPasses = false;
        await RestoreAsync(world, Request("sales_drill", drill: true));
        await IdleAsync(world);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        world.Engine.RestoreFake.Gate = async token =>
        {
            entered.TrySetResult();
            await Task.Delay(Timeout.Infinite, token);
        };
        using var gated = await world.Admin.PostAsync("/api/v1/sources/erp/restores", Request("sales_cancelled"));
        var id = (await gated.Body()).GetProperty("id").GetString()!;
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(15), TestContext.Current.CancellationToken);
        (await world.Admin.PostAsync($"/api/v1/operations/{id}/cancel")).Dispose();
        await world.WaitForOperationAsync(id);
        await IdleAsync(world);

        Assert.Equal(["restore.succeeded", "restore.failed"], receiver.Events);
        var succeeded = receiver.Received.First().Body;
        Assert.Equal(("sales", "sales_one", "admin"), (succeeded.GetProperty("database").GetString(), succeeded.GetProperty("restoredTo").GetProperty("database").GetString(), succeeded.GetProperty("startedBy").GetString()));
        Assert.False(succeeded.GetProperty("restoredTo").TryGetProperty("source", out _));
        var failed = receiver.Received.Last().Body;
        Assert.Equal(("critical", Laganor.Core.Restore.RestoreCodes.CheckFailed), (failed.GetProperty("severity").GetString(), failed.GetProperty("failureCode").GetString()));
    }

    private static async Task RestoreAsync(ApiWorld world, object request)
    {
        using var started = await world.Admin.PostAsync("/api/v1/sources/erp/restores", request);
        var body = await started.Body();
        Assert.True(started.StatusCode == HttpStatusCode.Accepted, body.ToString());
        await world.WaitForOperationAsync(body.GetProperty("id").GetString()!);
    }
}
