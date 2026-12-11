using System.Collections.Concurrent;
using System.Text;
using DotNet.Testcontainers.Configurations;
using Laganor.Core;
using Laganor.Core.Configuration;
using Laganor.Core.Engines;
using Laganor.Core.Platform;
using Laganor.Core.Secrets;
using Laganor.Core.Staging;
using Laganor.Engines.PostgreSql.Tools;
using Laganor.Platform;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using Testcontainers.PostgreSql;
using Xunit;

namespace Laganor.Engines.PostgreSql.IntegrationTests;

public abstract class PostgreSqlFixture : IAsyncLifetime
{
    public const string ContainerLabel = "laganor.tests";
    public const string ToolsVariable = "LAGANOR_TEST_POSTGRESQL_TOOLS";
    public const string AdminUser = "postgres";
    public const string AdminSecretName = "pg-admin";
    public const int PostgreSqlPort = 5432;

    private readonly string _runId = Guid.NewGuid().ToString("N")[..12];
    private ServiceProvider? _platform;
    private PostgreSqlContainer? _container;

    protected PostgreSqlFixture(string image)
    {
        Image = image;
        RootDirectory = Path.Combine(Path.GetTempPath(), $"laganor-pg-it-{_runId}");
        StagingDirectory = Path.Combine(RootDirectory, "staging");
        Paths = new AppPaths(Path.Combine(RootDirectory, "data"));
        AdminPassword = $"Pg-{_runId}-Aa1!";
        Connections = new PostgreSqlConnectionFactory(Secrets);
    }

    public string Image { get; }

    public string RootDirectory { get; }

    public string StagingDirectory { get; }

    public AppPaths Paths { get; }

    public string AdminPassword { get; }

    public MemorySecrets Secrets { get; } = new();

    public PostgreSqlConnectionFactory Connections { get; }

    public string Host { get; private set; } = "";

    public int Port { get; private set; }

    public int ServerMajor { get; private set; }

    public IReadOnlyList<string> ConfiguredToolPaths { get; } = ReadConfiguredToolPaths();

    public ToolSelection Tools { get; private set; } = new(null, [], 0);

    public IDataDirectoryHardening Hardening => _platform!.GetRequiredService<IDataDirectoryHardening>();

    public PostgreSqlContainer Container => _container ?? throw new InvalidOperationException("The container is not running.");

    public string ContainerName => $"laganor-pg-it-{GetType().Name.ToLowerInvariant()}-{_runId}";

    public async ValueTask InitializeAsync()
    {
        Directory.CreateDirectory(StagingDirectory);
        Directory.CreateDirectory(Paths.RootDirectory);
        Secrets.SetString(AdminSecretName, AdminPassword);
        _platform = new ServiceCollection().AddSingleton(Paths).AddLaganorCore().AddLaganorPlatform().BuildServiceProvider();

        TestcontainersSettings.ResourceReaperEnabled = false;
        await BeforeStartAsync().ConfigureAwait(false);
        var builder = new PostgreSqlBuilder(Image)
            .WithName(ContainerName)
            .WithLabel(ContainerLabel, "postgresql")
            .WithUsername(AdminUser)
            .WithPassword(AdminPassword);
        _container = Configure(builder).Build();
        await _container.StartAsync().ConfigureAwait(false);
        Host = _container.Hostname;
        Port = _container.GetMappedPublicPort(PostgreSqlPort);

        var info = await Catalog().GetServerInfoAsync(AdminProfile()).ConfigureAwait(false);
        ServerMajor = info.Major;
        Tools = await new ClientToolLocator(new ToolProcessRunner(), new ProcessEnvironmentVariables())
            .SelectAsync(ConfiguredToolPaths, ServerMajor).ConfigureAwait(false);
        await SeedAsync().ConfigureAwait(false);
    }

    public virtual async ValueTask DisposeAsync()
    {
        if (_container is not null)
        {
            await _container.DisposeAsync().ConfigureAwait(false);
        }

        if (_platform is not null)
        {
            await _platform.DisposeAsync().ConfigureAwait(false);
        }

        NpgsqlConnection.ClearAllPools();
        for (var attempt = 0; attempt < 5 && Directory.Exists(RootDirectory); attempt++)
        {
            try
            {
                Directory.Delete(RootDirectory, recursive: true);
            }
            catch (IOException)
            {
                await Task.Delay(200).ConfigureAwait(false);
            }
            catch (UnauthorizedAccessException)
            {
                await Task.Delay(200).ConfigureAwait(false);
            }
        }

        GC.SuppressFinalize(this);
    }

    public void RequireTools()
        => Assert.SkipWhen(
            Tools.Selected is null,
            $"No PostgreSQL client tools of major version {ServerMajor} or newer were found (installed: "
            + $"{string.Join(", ", Tools.Installed.Select(t => $"{t.Version} in {t.Directory}"))}). Install them or set {ToolsVariable}.");

    public ServerProfile AdminProfile(params string[] explicitDatabases)
        => Profile("it-admin", AdminUser, AdminSecretName, explicitDatabases);

    public ServerProfile Profile(string id, string user, string secretName, params string[] explicitDatabases)
        => Profile(id, user, secretName, _ => { }, explicitDatabases);

    public ServerProfile Profile(string id, string user, string secretName, Action<PostgreSqlSettings> configure, params string[] explicitDatabases)
    {
        var profile = new ServerProfile
        {
            Id = id,
            Name = id,
            StagingDirectory = StagingDirectory,
            Connection = new ConnectionOptions
            {
                Host = Host,
                Port = Port,
                UserName = user,
                PasswordSecretName = secretName,
                ConnectTimeoutSeconds = 30,
            },
            Databases = explicitDatabases.Length == 0
                ? new DatabaseSelectionOptions()
                : new DatabaseSelectionOptions { Mode = DatabaseSelectionMode.ExplicitList, Include = [.. explicitDatabases] },
        };
        var settings = new PostgreSqlSettings { SslMode = DefaultSslMode, ClientToolsPaths = ConfiguredToolPaths };
        ConfigureSettings(settings);
        configure(settings);
        settings.ApplyTo(profile);
        return profile;
    }

    public async Task<string> CreateLoginAsync(string role, string password, string attributes = "")
    {
        Secrets.SetString("pw-" + role.Replace('_', '-'), password);
        await ExecuteAsync(
            $"DO $$ BEGIN IF NOT EXISTS (SELECT 1 FROM pg_roles WHERE rolname = '{role}') THEN CREATE ROLE {role} LOGIN; END IF; END $$; "
            + $"ALTER ROLE {role} LOGIN PASSWORD '{password}' {attributes};").ConfigureAwait(false);
        return "pw-" + role.Replace('_', '-');
    }

    public PostgreSqlCatalog Catalog() => new(Connections);

    public PostgreSqlBackupService BackupService(IToolProcessRunner? runner = null, IClientToolLocator? locator = null)
    {
        var actualRunner = runner ?? new ToolProcessRunner();
        return new PostgreSqlBackupService(
            Connections,
            locator ?? new ClientToolLocator(actualRunner, new ProcessEnvironmentVariables()),
            actualRunner,
            Hardening,
            TimeProvider.System,
            NullLogger<PostgreSqlBackupService>.Instance);
    }

    public PostgreSqlProvisioner Provisioner() => new(Connections, NullLogger<PostgreSqlProvisioner>.Instance);

    public PostgreSqlPreflight Preflight(LaganorOptions? options = null)
        => new(
            new StaticOptionsMonitor<LaganorOptions>(options ?? new LaganorOptions()),
            Catalog(),
            new ClientToolLocator(new ToolProcessRunner(), new ProcessEnvironmentVariables()),
            Paths);

    public StagingPathMap Staging => new(StagingDirectory);

    public async Task<BackupArtifact> BackupAsync(
        ServerProfile server,
        string database,
        PostgreSqlBackupService? service = null,
        IProgress<int>? percent = null,
        IProgress<long>? bytes = null,
        CancellationToken cancellationToken = default)
    {
        var globals = database == Laganor.Core.Catalog.ArtifactNames.GlobalsUnitName;
        var method = globals ? PostgreSqlEngine.GlobalsMethod : PostgreSqlEngine.DatabaseMethod;
        return await (service ?? BackupService()).BackupAsync(
            new BackupRequest
            {
                Server = server,
                Database = database,
                Method = method,
                Staging = Staging,
                FileName = Laganor.Core.Backup.BackupFileName.Create(database, TimeProvider.System.GetUtcNow(), method.ArtifactExtension),
                Compression = true,
                BytesWritten = bytes,
            },
            percent,
            cancellationToken).ConfigureAwait(false);
    }

    public StagedArtifact Staged(ServerProfile server, string path) => new(server, Staging, path);

    public async Task ExecuteAsync(string sql, string database = "postgres")
    {
        var cancellationToken = CancellationToken.None;
        var connection = await Connections.OpenAsync(AdminProfile(), database: database, cancellationToken: cancellationToken).ConfigureAwait(false);
        await using (connection.ConfigureAwait(false))
        {
            var command = new NpgsqlCommand(sql, connection) { CommandTimeout = 600 };
            await using (command.ConfigureAwait(false))
            {
                await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }
        }
    }

    public async Task<T?> ScalarAsync<T>(string sql, string database = "postgres")
    {
        var cancellationToken = CancellationToken.None;
        var connection = await Connections.OpenAsync(AdminProfile(), database: database, cancellationToken: cancellationToken).ConfigureAwait(false);
        await using (connection.ConfigureAwait(false))
        {
            var command = new NpgsqlCommand(sql, connection);
            await using (command.ConfigureAwait(false))
            {
                var value = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
                return value is null or DBNull ? default : (T)value;
            }
        }
    }

    public async Task DropDatabaseIfExistsAsync(string database)
        => await ExecuteAsync($"DROP DATABASE IF EXISTS {PostgreSqlStatements.QuoteIdentifier(database)} WITH (FORCE)").ConfigureAwait(false);

    public IReadOnlyList<string> StagingFiles()
        => [.. Directory.EnumerateFiles(StagingDirectory, "*", SearchOption.AllDirectories)];

    protected virtual PostgreSqlSslMode DefaultSslMode => PostgreSqlSslMode.Prefer;

    protected virtual PostgreSqlBuilder Configure(PostgreSqlBuilder builder) => builder;

    protected virtual void ConfigureSettings(PostgreSqlSettings settings)
    {
    }

    protected virtual Task SeedAsync() => Task.CompletedTask;

    protected virtual Task BeforeStartAsync() => Task.CompletedTask;

    private static List<string> ReadConfiguredToolPaths()
        => Environment.GetEnvironmentVariable(ToolsVariable) is { Length: > 0 } value
            ? [.. value.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)]
            : [];
}

public sealed class MemorySecrets : ISecretStore
{
    private readonly ConcurrentDictionary<string, byte[]> _values = new(StringComparer.Ordinal);

    public byte[]? GetBytes(string name) => _values.TryGetValue(name, out var value) ? [.. value] : null;

    public void SetBytes(string name, byte[] value) => _values[name] = [.. value];

    public string? GetString(string name) => GetBytes(name) is { } bytes ? Encoding.UTF8.GetString(bytes) : null;

    public void SetString(string name, string value) => SetBytes(name, Encoding.UTF8.GetBytes(value));

    public bool Exists(string name) => _values.ContainsKey(name);

    public void Delete(string name) => _values.TryRemove(name, out _);

    public void Update(string name, SecretTransform transform)
    {
        lock (_values)
        {
            var result = transform(GetBytes(name));
            if (result is null)
            {
                _values.TryRemove(name, out _);
            }
            else
            {
                _values[name] = [.. result];
            }
        }
    }

    public void Move(string sourceName, string targetName)
    {
        if (GetBytes(sourceName) is { } value)
        {
            SetBytes(targetName, value);
            Delete(sourceName);
        }
    }

    public IReadOnlyList<string> Names() => [.. _values.Keys];
}

public sealed class StaticOptionsMonitor<T>(T value) : IOptionsMonitor<T>
{
    public T CurrentValue { get; } = value;

    public T Get(string? name) => CurrentValue;

    public IDisposable? OnChange(Action<T, string?> listener) => null;
}

public sealed class RecordingRunner : IToolProcessRunner
{
    private readonly ToolProcessRunner _inner = new();

    public ConcurrentQueue<int> Started { get; } = new();

    public ConcurrentQueue<ToolInvocation> Invocations { get; } = new();

    public Task<ToolResult> RunAsync(ToolInvocation invocation, CancellationToken cancellationToken = default)
    {
        Invocations.Enqueue(invocation);
        return _inner.RunAsync(
            invocation with
            {
                Started = pid =>
                {
                    Started.Enqueue(pid);
                    invocation.Started?.Invoke(pid);
                },
            },
            cancellationToken);
    }
}
