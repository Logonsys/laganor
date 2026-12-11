using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Laganor.Core.Engines;
using Laganor.Core.Storage;
using Laganor.Core.Tests.Fakes;
using Laganor.Storage.Contract;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Laganor.Server.Tests;

internal sealed record ServerSentEvent(long Id, string Type, JsonElement Data);

internal sealed class ApiWorld : IAsyncDisposable
{
    public const string SourcePassword = "source-password-for-tests-7";
    public const string TargetSecret = "target-secret-for-tests-8";

    private ApiWorld(LaganorFactory factory, FakeEngine engine, InMemoryStorageProvider storage, ApiSession admin)
    {
        Factory = factory;
        Engine = engine;
        Storage = storage;
        Admin = admin;
    }

    public LaganorFactory Factory { get; }

    public FakeEngine Engine { get; }

    public InMemoryStorageProvider Storage { get; }

    public ApiSession Admin { get; }

    public static async Task<ApiWorld> CreateAsync(InMemoryStorageProvider? sharedStorage = null, Action<IServiceCollection>? configure = null)
    {
        var engine = FakeEngine.WithGlobals();
        engine.Databases.Add(FakeEngine.User("sales"));
        engine.Databases.Add(FakeEngine.User("hr"));
        var factory = new LaganorFactory().WithRealOrchestrator();
        var storage = sharedStorage ?? new InMemoryStorageProvider(factory.Time);
        factory.WithServices(services =>
        {
            services.AddSingleton<IDatabaseEngine>(engine);
            services.AddSingleton<IStorageProvider>(storage);
            configure?.Invoke(services);
        });
        var admin = await factory.CompleteSetupAsync();
        return new ApiWorld(factory, engine, storage, admin);
    }

    public async ValueTask DisposeAsync()
    {
        Admin.Dispose();
        await Factory.DisposeAsync();
    }

    public async Task<JsonElement> CreateTargetAsync(string id = "vault", object? secrets = null)
    {
        using var response = await Admin.PostAsync("/api/v1/storage-targets", new
        {
            id,
            name = "Target " + id,
            kind = InMemoryStorageProvider.ProviderKind,
            settings = new Dictionary<string, object> { [InMemoryStorageProvider.BucketSetting] = id },
            retry = new { maxAttempts = 1, initialDelaySeconds = 0, maxDelaySeconds = 0 },
            secrets,
        });
        var body = await response.Body();
        Assert.True(response.StatusCode == HttpStatusCode.Created, body.ToString());
        return body;
    }

    public async Task<JsonElement> CreateSourceAsync(string id = "erp", string? password = SourcePassword)
    {
        using var response = await Admin.PostAsync("/api/v1/sources", new
        {
            id,
            name = "Source " + id,
            engine = FakeEngine.GlobalsId,
            connection = new { host = "db.example", port = 5000, userName = "backup" },
            password,
        });
        var body = await response.Body();
        Assert.True(response.StatusCode == HttpStatusCode.Created, body.ToString());
        return body;
    }

    public async Task<string> CreateKeyAsync()
    {
        using var response = await Admin.PostAsync("/api/v1/keys/rotate");
        var body = await response.Body();
        Assert.True(response.StatusCode == HttpStatusCode.Created, body.ToString());
        return body.GetProperty("id").GetString()!;
    }

    public async Task<JsonElement> StartRunAsync(string sourceId, ApiSession? session = null, object? body = null)
    {
        using var response = await (session ?? Admin).PostAsync($"/api/v1/sources/{sourceId}/runs", body ?? new { });
        var json = await response.Body();
        Assert.True(response.StatusCode == HttpStatusCode.Accepted, json.ToString());
        Assert.Equal("/api/v1/operations/" + json.GetProperty("id").GetString(), response.Headers.Location?.OriginalString);
        return json;
    }

    public async Task<JsonElement> WaitForOperationAsync(string operationId, ApiSession? session = null)
    {
        JsonElement result = default;
        await LaganorFactory.WaitForAsync(async () =>
        {
            result = await (session ?? Admin).JsonAsync("/api/v1/operations/" + operationId);
            return result.GetProperty("state").GetString() != "running";
        });
        return result;
    }

    public async Task<JsonElement> BackupAsync(string sourceId)
    {
        var started = await StartRunAsync(sourceId);
        var finished = await WaitForOperationAsync(started.GetProperty("id").GetString()!);
        Assert.True(finished.GetProperty("state").GetString() == "succeeded", finished.ToString());
        return finished;
    }

    public async Task<IReadOnlyList<ServerSentEvent>> ReadEventsAsync(string operationId, long? lastEventId = null, ApiSession? session = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, $"/api/v1/operations/{operationId}/events");
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
        if (lastEventId is { } last)
        {
            request.Headers.Add("Last-Event-ID", last.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }

        var client = (session ?? Admin).Client;
        var cookie = (session ?? Admin).Cookie;
        if (cookie is not null)
        {
            request.Headers.Add("Cookie", $"{Laganor.Server.Identity.SessionCookie.Name}={cookie}");
        }

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("text/event-stream", response.Content.Headers.ContentType?.MediaType);
        using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(timeout.Token));
        var events = new List<ServerSentEvent>();
        long id = 0;
        var type = "";
        while (await reader.ReadLineAsync(timeout.Token) is { } line)
        {
            if (line.StartsWith("id: ", StringComparison.Ordinal))
            {
                id = long.Parse(line[4..], System.Globalization.CultureInfo.InvariantCulture);
            }
            else if (line.StartsWith("event: ", StringComparison.Ordinal))
            {
                type = line[7..];
            }
            else if (line.StartsWith("data: ", StringComparison.Ordinal))
            {
                events.Add(new ServerSentEvent(id, type, JsonElement.Parse(line[6..])));
            }
        }

        return events;
    }
}
