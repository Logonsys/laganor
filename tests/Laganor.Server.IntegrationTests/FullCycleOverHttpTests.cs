using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using DotNet.Testcontainers.Configurations;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.SqlClient;
using Testcontainers.MsSql;
using Xunit;

namespace Laganor.Server.IntegrationTests;

[Trait("Category", "Integration")]
public sealed class FullCycleOverHttpTests : IAsyncLifetime
{
    private const string Image = "mcr.microsoft.com/mssql/server:2022-latest";
    private const string ContainerStaging = "/laganor/staging";
    private const string Database = "LaganorApi";
    private const string Restored = "LaganorApiRestored";
    private const string KnownRow = "known-row";
    private const string AdminPassword = "admin-password-for-integration-1";

    private readonly string _runId = Guid.NewGuid().ToString("N")[..12];
    private readonly string _root;
    private readonly string _sqlPassword;
    private MsSqlContainer? _container;

    public FullCycleOverHttpTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "laganor-api-it-" + _runId);
        _sqlPassword = $"Lg-{_runId}-Aa1!";
    }

    private string Staging => Path.Combine(_root, "staging");

    private string Home => Path.Combine(_root, "home");

    private string TargetRoot => Path.Combine(_root, "target");

    public async ValueTask InitializeAsync()
    {
        Directory.CreateDirectory(Staging);
        Directory.CreateDirectory(TargetRoot);
        TestcontainersSettings.ResourceReaperEnabled = false;
        var builder = new MsSqlBuilder(Image)
            .WithName("laganor-api-it-" + _runId)
            .WithLabel("laganor.tests", "server-api")
            .WithPassword(_sqlPassword)
            .WithBindMount(Staging, ContainerStaging);
        if (LinuxHostUserId() is { } userId)
        {
            builder = builder
                .WithEnvironment("HOME", "/var/opt/mssql")
                .WithCreateParameterModifier(parameters => parameters.User = $"{userId}:10001");
        }

        _container = builder.Build();
        await _container.StartAsync();
        await ExecuteAsync("master", $"CREATE DATABASE [{Database}]; ALTER DATABASE [{Database}] SET RECOVERY SIMPLE;");
        await ExecuteAsync(Database, $"CREATE TABLE dbo.Items (Id int NOT NULL PRIMARY KEY, Name nvarchar(64) NOT NULL); INSERT dbo.Items VALUES (42, N'{KnownRow}');");
    }

    public async ValueTask DisposeAsync()
    {
        if (_container is not null)
        {
            await _container.DisposeAsync();
        }

        SqlConnection.ClearAllPools();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        for (var attempt = 0; attempt < 5 && Directory.Exists(_root); attempt++)
        {
            try
            {
                Directory.Delete(_root, recursive: true);
            }
            catch (IOException)
            {
                await Task.Delay(300);
            }
            catch (UnauthorizedAccessException)
            {
                await Task.Delay(300);
            }
        }
    }

    [Fact]
    public async Task AFullBackupAndRestoreCycleRunsPurelyOverHttp()
    {
        await using var factory = new Factory(Home);
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new UriBuilder(Uri.UriSchemeHttps, "localhost").Uri, HandleCookies = true });
        var api = new Api(client);

        Assert.True((await api.GetAsync("/api/v1/setup")).GetProperty("setupRequired").GetBoolean());
        var token = (await File.ReadAllTextAsync(Path.Combine(Home, "private", "setup-token"), TestContext.Current.CancellationToken)).Trim();
        await api.SendAsync(HttpMethod.Post, "/api/v1/setup", new { token, userName = "admin", password = AdminPassword }, HttpStatusCode.Created);
        var signIn = await api.SendAsync(HttpMethod.Post, "/api/v1/auth/sign-in", new { userName = "admin", password = AdminPassword }, HttpStatusCode.OK);
        api.Csrf = signIn.GetProperty("csrfToken").GetString();

        await api.SendAsync(HttpMethod.Post, "/api/v1/keys/rotate", null, HttpStatusCode.Created);
        await api.SendAsync(HttpMethod.Post, "/api/v1/storage-targets", new { id = "disk", name = "Disk", kind = "filesystem", settings = new { root = TargetRoot } }, HttpStatusCode.Created);
        await api.SendAsync(HttpMethod.Post, "/api/v1/sources", new
        {
            id = "sql",
            name = "SQL Server",
            engine = "sqlserver",
            connection = new { host = _container!.Hostname, port = _container.GetMappedPublicPort(1433), userName = "sa", connectTimeoutSeconds = 30 },
            engineSettings = new Dictionary<string, string> { ["IntegratedSecurity"] = "false", ["TrustServerCertificate"] = "true" },
            databases = new { mode = "explicit-list", include = new[] { Database } },
            stagingDirectory = Staging,
            serverStagingDirectory = ContainerStaging,
            password = _sqlPassword,
        }, HttpStatusCode.Created);

        var preflight = await api.FinishAsync(await api.SendAsync(HttpMethod.Post, "/api/v1/sources/sql/preflight", null, HttpStatusCode.Accepted));
        Assert.True(preflight.GetProperty("result").GetProperty("ready").GetBoolean(), preflight.ToString());

        var run = await api.SendAsync(HttpMethod.Post, "/api/v1/sources/sql/runs", new { }, HttpStatusCode.Accepted);
        var events = await api.EventsAsync(run.GetProperty("id").GetString()!);
        Assert.Equal("completed", events[^1].Type);
        Assert.Contains(events, e => e.Type == "copy");
        var finished = await api.FinishAsync(run);
        Assert.True(finished.GetProperty("state").GetString() == "succeeded", finished.ToString());
        Assert.Equal("succeeded", finished.GetProperty("result").GetProperty("outcome").GetString());

        var catalog = await api.GetAsync("/api/v1/catalog/artifacts?sourceId=sql&unit=" + Database);
        var artifact = Assert.Single(catalog.GetProperty("items").EnumerateArray());
        Assert.Equal("committed", artifact.GetProperty("copies")[0].GetProperty("state").GetString());

        var restore = await api.SendAsync(HttpMethod.Post, "/api/v1/restores", new
        {
            artifactId = artifact.GetProperty("id").GetString(),
            sourceId = "sql",
            newDatabaseName = Restored,
        }, HttpStatusCode.Accepted);
        var restored = await api.FinishAsync(restore);
        Assert.True(restored.GetProperty("state").GetString() == "succeeded", restored.ToString());
        Assert.Equal(KnownRow, await ScalarAsync(Restored, "SELECT Name FROM dbo.Items WHERE Id = 42"));

        var audit = await api.GetAsync("/api/v1/audit?limit=500");
        var actions = audit.GetProperty("items").EnumerateArray().Select(a => a.GetProperty("action").GetString()).ToList();
        foreach (var action in new[] { "setup.completed", "storage-target.created", "source.created", "run.started", "restore.started", "operation.finished" })
        {
            Assert.Contains(action, actions);
        }

        Assert.DoesNotContain(_sqlPassword, audit.ToString(), StringComparison.Ordinal);
    }

    private SqlConnectionStringBuilder Connection(string database) => new()
    {
        DataSource = $"{_container!.Hostname},{_container.GetMappedPublicPort(1433)}",
        UserID = "sa",
        Password = _sqlPassword,
        InitialCatalog = database,
        TrustServerCertificate = true,
    };

    private async Task ExecuteAsync(string database, string sql)
    {
        await using var connection = new SqlConnection(Connection(database).ConnectionString);
        await connection.OpenAsync();
        await using var command = new SqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }

    private async Task<object?> ScalarAsync(string database, string sql)
    {
        await using var connection = new SqlConnection(Connection(database).ConnectionString);
        await connection.OpenAsync();
        await using var command = new SqlCommand(sql, connection);
        return await command.ExecuteScalarAsync();
    }

    private static string? LinuxHostUserId()
    {
        const string statusFile = "/proc/self/status";
        if (!OperatingSystem.IsLinux() || !File.Exists(statusFile))
        {
            return null;
        }

        var line = File.ReadLines(statusFile).FirstOrDefault(l => l.StartsWith("Uid:", StringComparison.Ordinal));
        return line?.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).ElementAtOrDefault(1);
    }

    private sealed class Factory(string home) : WebApplicationFactory<Program>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseSetting("Home", home);
            builder.UseSetting("Secrets:Protector", "keyfile");
            builder.UseSetting("Server:Tls:Mode", "none");
            builder.UseSetting("Logging:Console:Format", "off");
        }
    }

    private sealed class Api(HttpClient client)
    {
        public string? Csrf { get; set; }

        public async Task<JsonElement> GetAsync(string path)
        {
            using var response = await client.GetAsync(new Uri(path, UriKind.Relative), TestContext.Current.CancellationToken);
            var text = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
            Assert.True(response.IsSuccessStatusCode, $"GET {path}: {(int)response.StatusCode} {text}");
            return JsonElement.Parse(text);
        }

        public async Task<JsonElement> SendAsync(HttpMethod method, string path, object? body, HttpStatusCode expected)
        {
            using var request = new HttpRequestMessage(method, path);
            if (body is not null)
            {
                request.Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
            }

            if (Csrf is not null)
            {
                request.Headers.Add("X-CSRF-Token", Csrf);
            }

            using var response = await client.SendAsync(request, TestContext.Current.CancellationToken);
            var text = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
            Assert.True(response.StatusCode == expected, $"{method} {path}: {(int)response.StatusCode} {text}");
            return text.Length == 0 ? default : JsonElement.Parse(text);
        }

        public async Task<JsonElement> FinishAsync(JsonElement started)
        {
            var path = "/api/v1/operations/" + started.GetProperty("id").GetString();
            var deadline = DateTime.UtcNow.AddMinutes(5);
            while (DateTime.UtcNow < deadline)
            {
                var operation = await GetAsync(path);
                if (operation.GetProperty("state").GetString() != "running")
                {
                    return operation;
                }

                await Task.Delay(250, TestContext.Current.CancellationToken);
            }

            Assert.Fail("The operation did not finish in time.");
            return default;
        }

        public async Task<List<(string Type, JsonElement Data)>> EventsAsync(string operationId)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, $"/api/v1/operations/{operationId}/events");
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, TestContext.Current.CancellationToken);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(TestContext.Current.CancellationToken));
            var events = new List<(string, JsonElement)>();
            var type = "";
            while (await reader.ReadLineAsync(TestContext.Current.CancellationToken) is { } line)
            {
                if (line.StartsWith("event: ", StringComparison.Ordinal))
                {
                    type = line[7..];
                }
                else if (line.StartsWith("data: ", StringComparison.Ordinal))
                {
                    events.Add((type, JsonElement.Parse(line[6..])));
                }
            }

            return events;
        }
    }
}
