using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Laganor.Core.Backup;
using Laganor.Core.Configuration;
using Laganor.Core.Identity;
using Laganor.Persistence.Audit;
using Laganor.Server.Hosting;
using Laganor.Server.Identity;
using Laganor.Server.Scheduling;
using Laganor.Server.Time;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Serilog.Core;
using Serilog.Events;
using Xunit;

namespace Laganor.Server.Tests;

internal static class SharedFile
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(15);

    public static async Task<byte[]> ReadAsync(string path, CancellationToken cancellationToken)
    {
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        while (true)
        {
            try
            {
                await using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var copy = new MemoryStream();
                await file.CopyToAsync(copy, cancellationToken);
                return copy.ToArray();
            }
            catch (IOException ex) when (ex is not FileNotFoundException && System.Diagnostics.Stopwatch.GetElapsedTime(started) < Patience)
            {
                await Task.Delay(20, cancellationToken);
            }
        }
    }
}

internal static class TestPasswords
{
    public const string Admin = "admin-password-for-tests-1";
    public const string Other = "another-good-password-2";
    public const string Weak = "short";
}

internal sealed class ManualTimeProvider(DateTimeOffset start) : TimeProvider
{
    private long _ticks = start.UtcTicks;

    public override DateTimeOffset GetUtcNow() => new(Interlocked.Read(ref _ticks), TimeSpan.Zero);

    public void Advance(TimeSpan delta) => Interlocked.Add(ref _ticks, delta.Ticks);
}

internal sealed class CountingHasher : IPasswordHasher
{
    private readonly Pbkdf2PasswordHasher _inner;
    private int _dummy;
    private int _verify;

    public CountingHasher(int iterations)
    {
        _inner = new Pbkdf2PasswordHasher(iterations);
    }

    public int DummyVerifications => Volatile.Read(ref _dummy);

    public int Verifications => Volatile.Read(ref _verify);

    public int Iterations => _inner.Iterations;

    public string Hash(string password) => _inner.Hash(password);

    public PasswordVerification Verify(string password, string storedHash)
    {
        Interlocked.Increment(ref _verify);
        return _inner.Verify(password, storedHash);
    }

    public void VerifyAgainstDummy(string password)
    {
        Interlocked.Increment(ref _dummy);
        _inner.VerifyAgainstDummy(password);
    }
}

internal sealed class MemorySink : ILogEventSink
{
    public ConcurrentQueue<LogEvent> Events { get; } = new();

    public void Emit(LogEvent logEvent) => Events.Enqueue(logEvent);

    public string Everything()
    {
        var builder = new StringBuilder();
        foreach (var e in Events)
        {
            builder.AppendLine(e.MessageTemplate.Text);
            builder.AppendLine(e.RenderMessage(System.Globalization.CultureInfo.InvariantCulture));
            foreach (var p in e.Properties)
            {
                builder.Append(p.Key).Append('=').AppendLine(p.Value.ToString());
            }

            if (e.Exception is not null)
            {
                builder.AppendLine(e.Exception.ToString());
            }
        }

        return builder.ToString();
    }
}

internal sealed class FakeOrchestrator : IBackupOrchestrator
{
    private int _running;
    private int _maxRunning;
    private int _runs;

    public TimeSpan? Hold { get; set; } = TimeSpan.Zero;

    public TaskCompletionSource Started { get; private set; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public bool ObservedCancellation { get; private set; }

    public int Runs => Volatile.Read(ref _runs);

    public int MaxConcurrent => Volatile.Read(ref _maxRunning);

    public ConcurrentQueue<(string ServerId, RunTrigger Trigger)> Calls { get; } = new();

    public Func<ServerProfile, BackupRunReport>? Produce { get; set; }

    public IReadOnlyList<BackupProgress> Emit { get; set; } = [];

    public string? LastStartedBy { get; private set; }

    public ConcurrentQueue<(string ServerId, string? JobId, RunTrigger Trigger)> JobCalls { get; } = new();

    public Task<BackupRunReport> RunAsync(
        ServerProfile server,
        IReadOnlyCollection<string>? onlyDatabases = null,
        IProgress<BackupProgress>? progress = null,
        RunTrigger trigger = RunTrigger.Manual,
        string? startedBy = null,
        CancellationToken cancellationToken = default)
        => RunAsync(new BackupRunRequest { Server = server, OnlyDatabases = onlyDatabases, Trigger = trigger, StartedBy = startedBy }, progress, cancellationToken);

    public async Task<BackupRunReport> RunAsync(BackupRunRequest request, IProgress<BackupProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        var server = request.Server;
        var trigger = request.Trigger;
        var startedBy = request.StartedBy;
        Calls.Enqueue((server.Id, trigger));
        JobCalls.Enqueue((server.Id, request.Job?.Id, trigger));
        LastStartedBy = startedBy;
        foreach (var item in Emit)
        {
            progress?.Report(item with { JobId = request.Job?.Id, JobName = request.Job?.DisplayName });
        }

        var running = Interlocked.Increment(ref _running);
        InterlockedMax(ref _maxRunning, running);
        Started.TrySetResult();
        var cancelled = false;
        try
        {
            if (Hold is { } hold)
            {
                await Task.Delay(hold, cancellationToken);
            }
            else
            {
                await Task.Delay(Timeout.Infinite, cancellationToken);
            }
        }
        catch (OperationCanceledException)
        {
            ObservedCancellation = true;
            cancelled = true;
        }
        finally
        {
            Interlocked.Decrement(ref _running);
            Interlocked.Increment(ref _runs);
        }

        if (!cancelled && Produce is { } produce)
        {
            return produce(server) with { StartedBy = startedBy, JobId = request.Job?.Id, JobName = request.Job?.DisplayName };
        }

        return new BackupRunReport(DateTimeOffset.UtcNow, [])
        {
            ServerId = server.Id,
            Cancelled = cancelled,
            Trigger = trigger,
            StartedBy = startedBy,
            JobId = request.Job?.Id,
            JobName = request.Job?.DisplayName,
        };
    }

    private static void InterlockedMax(ref int target, int value)
    {
        int current;
        while ((current = Volatile.Read(ref target)) < value && Interlocked.CompareExchange(ref target, value, current) != current)
        {
        }
    }
}

internal sealed class FakeSntpClient : ISntpClient
{
    private int _calls;

    public TimeSpan Offset { get; set; } = TimeSpan.FromMilliseconds(200);

    public bool Unreachable { get; set; }

    public int Calls => Volatile.Read(ref _calls);

    public string? LastHost { get; private set; }

    public int LastPort { get; private set; }

    public Task<TimeSpan> QueryOffsetAsync(string host, int port, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _calls);
        LastHost = host;
        LastPort = port;
        return Unreachable ? Task.FromException<TimeSpan>(new SntpException("unreachable for tests")) : Task.FromResult(Offset);
    }
}

internal sealed class TestNetworkFilter : IStartupFilter
{
    public const string RemoteHeader = "X-Test-Remote";
    public const string LocalHeader = "X-Test-Local";

    public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next)
        => app =>
        {
            app.Use((context, nextMiddleware) =>
            {
                context.Connection.RemoteIpAddress = IPAddress.Parse(context.Request.Headers[RemoteHeader].FirstOrDefault() ?? "127.0.0.1");
                if (context.Request.Headers[LocalHeader].FirstOrDefault() is { } local)
                {
                    context.Connection.LocalIpAddress = IPAddress.Parse(local);
                }

                return nextMiddleware(context);
            });
            next(app);
        };
}

internal sealed class TempHome : IDisposable
{
    public TempHome()
    {
        Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "laganor-tests", Guid.NewGuid().ToString("N"));
    }

    public string Path { get; }

    public string Private => System.IO.Path.Combine(Path, "private");

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        for (var attempt = 0; attempt < 5; attempt++)
        {
            try
            {
                if (Directory.Exists(Path))
                {
                    Directory.Delete(Path, recursive: true);
                }

                return;
            }
            catch (IOException)
            {
                Thread.Sleep(200);
            }
            catch (UnauthorizedAccessException)
            {
                Thread.Sleep(200);
            }
        }
    }
}

internal sealed class LaganorFactory : WebApplicationFactory<Program>
{
    private readonly TempHome _home;
    private readonly bool _ownsHome;
    private readonly Dictionary<string, string?> _settings = new(StringComparer.Ordinal)
    {
        ["Secrets:Protector"] = "keyfile",
        ["Server:Tls:Mode"] = "none",
        ["Logging:Console:Format"] = "off",
    };

    private readonly List<Action<IServiceCollection>> _services = [];
    private bool _realOrchestrator;

    public LaganorFactory(TempHome? home = null)
    {
        _home = home ?? new TempHome();
        _ownsHome = home is null;
        Time = new ManualTimeProvider(AwayFromTheDefaultSchedule(DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds())));
    }

    public static DateTimeOffset AwayFromTheDefaultSchedule(DateTimeOffset now)
    {
        var afterTheDefaultStart = new DateTimeOffset(now.Year, now.Month, now.Day, 3, 30, 0, TimeSpan.Zero);
        return now < afterTheDefaultStart ? afterTheDefaultStart : now;
    }

    public string Home => _home.Path;

    public string Private => _home.Private;

    public ManualTimeProvider Time { get; }

    public CountingHasher Hasher { get; } = new(2000);

    public MemorySink Logs { get; } = new();

    public StringWriter SetupConsole { get; } = new();

    public FakeOrchestrator Orchestrator { get; } = new();

    public FakeSntpClient Sntp { get; } = new();

    public FakeReleaseFeedClient Releases { get; } = new();

    public AuthRateLimitOptions RateLimits { get; } = new() { PermitLimit = 10_000 };

    public string SetupToken
    {
        get
        {
            _ = Services;
            return File.ReadAllText(System.IO.Path.Combine(Private, "setup-token")).Trim();
        }
    }

    public LaganorFactory With(string key, string? value)
    {
        _settings[key] = value;
        return this;
    }

    public LaganorFactory WithRealOrchestrator()
    {
        _realOrchestrator = true;
        return this;
    }

    public LaganorFactory WithServices(Action<IServiceCollection> configure)
    {
        _services.Add(configure);
        return this;
    }

    public T Service<T>()
        where T : notnull
        => Services.GetRequiredService<T>();

    public ApiSession Anonymous(string? acceptLanguage = null)
    {
        var client = CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new UriBuilder(Uri.UriSchemeHttps, "localhost").Uri,
            HandleCookies = false,
            AllowAutoRedirect = false,
        });
        if (acceptLanguage is not null)
        {
            client.DefaultRequestHeaders.AcceptLanguage.ParseAdd(acceptLanguage);
        }

        return new ApiSession(client);
    }

    public HttpClient RawClient(string scheme = "https")
        => CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new UriBuilder(scheme, "localhost").Uri, HandleCookies = false, AllowAutoRedirect = false });

    public async Task<ApiSession> CompleteSetupAsync(string userName = "admin", string password = TestPasswords.Admin)
    {
        using var anonymous = Anonymous();
        using var response = await anonymous.PostAsync("/api/v1/setup", new { token = SetupToken, userName, displayName = "Administrator", password });
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return await SignInAsync(userName, password);
    }

    public async Task<ApiSession> SignInAsync(string userName, string password, string? remote = null)
    {
        var session = Anonymous();
        if (remote is not null)
        {
            session.Client.DefaultRequestHeaders.Add(TestNetworkFilter.RemoteHeader, remote);
        }

        using var response = await session.PostAsync("/api/v1/auth/sign-in", new { userName, password });
        Assert.True(response.StatusCode == HttpStatusCode.OK, $"Sign-in of {userName} failed with {(int)response.StatusCode}: {await response.Content.ReadAsStringAsync()}");
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        session.Csrf = body.RootElement.GetProperty("csrfToken").GetString();
        return session;
    }

    public static async Task<string> CreateUserAsync(ApiSession admin, string userName, UserRole role, string password = TestPasswords.Other)
    {
        using var response = await admin.PostAsync("/api/v1/users", new { userName, role = role.Name(), password });
        Assert.True(response.StatusCode == HttpStatusCode.Created, await response.Content.ReadAsStringAsync());
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return body.RootElement.GetProperty("id").GetString()!;
    }

    public async Task<IReadOnlyList<AuditRecord>> AuditAsync()
        => (await Service<IAuditLog>().QueryAsync(new AuditQuery { Limit = 500 }, TestContext.Current.CancellationToken)).Items;

    public async Task<IReadOnlyList<AuditRecord>> AuditWithAsync(string action)
    {
        IReadOnlyList<AuditRecord> records = [];
        await WaitForAsync(async () =>
        {
            records = await AuditAsync();
            return records.Any(r => r.Action == action);
        });
        return records;
    }

    public static async Task WaitForAsync(Func<Task<bool>> condition, TimeSpan? timeout = null)
    {
        var deadline = DateTime.UtcNow + (timeout ?? TimeSpan.FromSeconds(15));
        while (DateTime.UtcNow < deadline)
        {
            if (await condition())
            {
                return;
            }

            await Task.Delay(50);
        }

        Assert.Fail("The condition was not met in time.");
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Development");
        builder.UseSetting("Home", Home);
        foreach (var (key, value) in _settings)
        {
            builder.UseSetting(key, value);
        }

        builder.ConfigureServices(services =>
        {
            services.RemoveAll<TimeProvider>();
            services.AddSingleton<TimeProvider>(Time);
            services.RemoveAll<IPasswordHasher>();
            services.AddSingleton<IPasswordHasher>(Hasher);
            services.RemoveAll<SetupTokenConsole>();
            services.AddSingleton(new SetupTokenConsole(SetupConsole));
            services.RemoveAll<AuthRateLimitOptions>();
            services.AddSingleton(RateLimits);
            services.RemoveAll<SchedulerTuning>();
            services.AddSingleton(new SchedulerTuning { IdleRecheck = TimeSpan.FromMilliseconds(100), DeadlineRecheck = TimeSpan.FromMilliseconds(50) });
            if (!_realOrchestrator)
            {
                services.RemoveAll<IBackupOrchestrator>();
                services.AddSingleton<IBackupOrchestrator>(Orchestrator);
            }

            services.RemoveAll<ISntpClient>();
            services.AddSingleton<ISntpClient>(Sntp);
            services.RemoveAll<Updates.IReleaseFeedClient>();
            services.AddSingleton<Updates.IReleaseFeedClient>(Releases);
            services.RemoveAll<Updates.UpdateCheckEnvironment>();
            services.AddSingleton(new Updates.UpdateCheckEnvironment(FakeReleaseFeedClient.InstalledVersion, [Releases.PublicKey]));
            services.AddSingleton<ILogEventSink>(Logs);
            services.AddSingleton<IStartupFilter, TestNetworkFilter>();
            foreach (var configure in _services)
            {
                configure(services);
            }
        });
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        if (disposing)
        {
            SetupConsole.Dispose();
            if (_ownsHome)
            {
                _home.Dispose();
            }
        }
    }

    public override async ValueTask DisposeAsync()
    {
        await base.DisposeAsync();
        SetupConsole.Dispose();
        if (_ownsHome)
        {
            _home.Dispose();
        }

        GC.SuppressFinalize(this);
    }
}

internal sealed class ApiSession : IDisposable
{
    public ApiSession(HttpClient client)
    {
        Client = client;
    }

    public HttpClient Client { get; }

    public string? Csrf { get; set; }

    public string? Cookie { get; set; }

    public static ApiSession WithToken(HttpClient client, string token)
    {
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return new ApiSession(client);
    }

    public Task<HttpResponseMessage> GetAsync(string path) => SendAsync(HttpMethod.Get, path, null, null);

    public Task<HttpResponseMessage> PostAsync(string path, object? body = null, string? etag = null) => SendAsync(HttpMethod.Post, path, body, etag);

    public Task<HttpResponseMessage> PatchAsync(string path, object? body, string? etag) => SendAsync(HttpMethod.Patch, path, body, etag);

    public Task<HttpResponseMessage> PutAsync(string path, object? body, string? etag) => SendAsync(HttpMethod.Put, path, body, etag);

    public Task<HttpResponseMessage> DeleteAsync(string path, string? etag = null) => SendAsync(HttpMethod.Delete, path, null, etag);

    public async Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, object? body, string? etag, bool includeCsrf = true)
    {
        using var request = new HttpRequestMessage(method, path);
        if (body is not null)
        {
            request.Content = TestJson.Content(body);
        }

        if (etag is not null)
        {
            request.Headers.TryAddWithoutValidation("If-Match", etag);
        }

        if (includeCsrf && Csrf is not null && method != HttpMethod.Get)
        {
            request.Headers.Add(SessionCookie.CsrfHeader, Csrf);
        }

        if (Cookie is not null)
        {
            request.Headers.Add("Cookie", $"{SessionCookie.Name}={Cookie}");
        }

        var response = await Client.SendAsync(request);
        if (response.Headers.TryGetValues("Set-Cookie", out var cookies))
        {
            foreach (var cookie in cookies.Where(c => c.StartsWith(SessionCookie.Name + "=", StringComparison.Ordinal)))
            {
                var value = cookie[(SessionCookie.Name.Length + 1)..].Split(';')[0];
                Cookie = value.Length == 0 || cookie.Contains("expires=Thu, 01 Jan 1970", StringComparison.OrdinalIgnoreCase) ? null : value;
            }
        }

        return response;
    }

    public async Task<JsonElement> JsonAsync(string path)
    {
        using var response = await GetAsync(path);
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, $"GET {path} returned {(int)response.StatusCode}: {text}");
        return JsonElement.Parse(text);
    }

    public void Dispose() => Client.Dispose();
}

internal static class TestJson
{
    public static StringContent Content(object value)
        => new(JsonSerializer.Serialize(value), Encoding.UTF8, "application/json");

    public static Task<HttpResponseMessage> PostJsonAsync(this HttpClient client, string path, object value, CancellationToken cancellationToken)
        => client.PostAsync(new Uri(path, UriKind.Relative), Content(value), cancellationToken);
}

internal static class Http
{
    public static async Task<JsonElement> Body(this HttpResponseMessage response)
    {
        var text = await response.Content.ReadAsStringAsync();
        return text.Length == 0 ? default : JsonElement.Parse(text);
    }

    public static async Task<string> Code(this HttpResponseMessage response)
    {
        var body = await response.Body();
        return body.ValueKind == JsonValueKind.Object && body.TryGetProperty("code", out var code) ? code.GetString() ?? "" : "";
    }

    public static string ETag(this HttpResponseMessage response) => response.Headers.ETag?.ToString() ?? "";
}
