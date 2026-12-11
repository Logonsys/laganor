using System.Text;
using DotNet.Testcontainers.Configurations;
using DotNet.Testcontainers.Containers;
using Laganor.Core.Catalog;
using Laganor.Core.Configuration;
using Laganor.Core.Engines;
using Laganor.Core.Platform;
using Laganor.Core.Secrets;
using Laganor.Core.Staging;
using Laganor.Core;
using Laganor.Platform;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using MySqlConnector;
using Testcontainers.MariaDb;
using Testcontainers.MySql;
using Xunit;

namespace Laganor.Engines.MySql.IntegrationTests;

public abstract class ServerFixture : IAsyncLifetime
{
    public const string ContainerLabel = "laganor.tests";
    public const string ToolsVariable = "LAGANOR_TEST_CLIENT_TOOLS";
    public const string RootSecret = "db-root";
    public const string BackupUser = "laganor_backup";
    public const string BackupSecret = "db-backup";
    public const int ServerPort = 3306;

    private readonly string _runId = Guid.NewGuid().ToString("N")[..10];
    private readonly MemorySecrets _secrets = new();
    private IContainer? _container;
    private ServiceProvider? _platform;

    protected ServerFixture(EngineFlavor flavor, string image)
    {
        Flavor = flavor;
        Image = image;
        RootDirectory = Path.Combine(Path.GetTempPath(), $"laganor-my-it-{_runId}");
        StagingDirectory = Path.Combine(RootDirectory, "staging");
        Paths = new AppPaths(Path.Combine(RootDirectory, "home"));
        RootPassword = $"Rt-{_runId}-1a";
        BackupPassword = $"Bk\"{_runId}'#\\x y";
        Connections = new MySqlConnectionFactory(_secrets);
    }

    public EngineFlavor Flavor { get; }

    public string Image { get; }

    public string RootDirectory { get; }

    public string StagingDirectory { get; }

    public AppPaths Paths { get; }

    public string RootPassword { get; }

    public string BackupPassword { get; }

    public MySqlConnectionFactory Connections { get; }

    public ISecretStore Secrets => _secrets;

    public string Host { get; private set; } = "";

    public int Port { get; private set; }

    public ServerVersion Version { get; private set; }

    public static string? ToolsDirectory => Environment.GetEnvironmentVariable(ToolsVariable) is { Length: > 0 } value ? value : null;

    public IDataDirectoryHardening Hardening => _platform!.GetRequiredService<IDataDirectoryHardening>();

    protected abstract bool ServerHasTls { get; }

    public bool HasTls => ServerHasTls;

    public async ValueTask InitializeAsync()
    {
        Directory.CreateDirectory(StagingDirectory);
        _secrets.SetString(RootSecret, RootPassword);
        _secrets.SetString(BackupSecret, BackupPassword);
        _platform = new ServiceCollection().AddLaganorPlatform().BuildServiceProvider();

        TestcontainersSettings.ResourceReaperEnabled = false;
        _container = BuildContainer($"laganor-it-{Flavor.EngineId}-{_runId}");
        await _container.StartAsync().ConfigureAwait(false);
        Host = _container.Hostname;
        Port = _container.GetMappedPublicPort(ServerPort);

        var connection = await OpenRootAsync().ConfigureAwait(false);
        await using (connection.ConfigureAwait(false))
        {
            Version = ServerVersion.Parse(connection.ServerVersion);
        }

        await SeedAsync().ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        if (_container is not null)
        {
            await _container.DisposeAsync().ConfigureAwait(false);
        }

        if (_platform is not null)
        {
            await _platform.DisposeAsync().ConfigureAwait(false);
        }

        MySqlConnection.ClearAllPools();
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

    protected abstract IContainer BuildContainer(string name);

    public ServerProfile Profile(
        string user = "root",
        string secret = RootSecret,
        string? engine = null,
        params string[] schemas)
    {
        var profile = new ServerProfile
        {
            Id = "it-" + Flavor.EngineId,
            Name = "it-" + Flavor.EngineId,
            Engine = engine ?? Flavor.EngineId,
            StagingDirectory = StagingDirectory,
            Connection = new ConnectionOptions
            {
                Host = Host,
                Port = Port,
                UserName = user,
                PasswordSecretName = secret,
                ConnectTimeoutSeconds = 20,
            },
            Databases = schemas.Length == 0
                ? new DatabaseSelectionOptions()
                : new DatabaseSelectionOptions { Mode = DatabaseSelectionMode.ExplicitList, Include = [.. schemas] },
        };
        if (ToolsDirectory is { } tools)
        {
            profile.EngineSettings[MySqlSettings.ClientToolsDirectoryKey] = tools;
        }

        return profile;
    }

    public MySqlFamilyEngine Engine(IClientToolLocator? tools = null, LaganorOptions? options = null)
    {
        var services = new MySqlEngineServices(
            Connections,
            tools ?? SharedLocator,
            new ClientOptionFileFactory(Paths, TimeProvider.System, Hardening),
            new StaticOptionsMonitor<LaganorOptions>(options ?? new LaganorOptions()),
            Paths,
            TimeProvider.System);
        return Flavor.IsMariaDb ? new MariaDbEngine(services) : new MySqlEngine(services);
    }

    public static IClientToolLocator SharedLocator { get; } = new ClientToolLocator();

    public StagingPathMap Staging => new(StagingDirectory);

    public async Task RequireToolsAsync()
    {
        foreach (var kind in new[] { ToolKind.Dump, ToolKind.Client })
        {
            var selection = await SharedLocator.LocateAsync(Flavor, kind, ToolsDirectory, Version, TestContext.Current.CancellationToken).ConfigureAwait(false);
            if (!selection.Found)
            {
                Assert.Skip(
                    $"No compatible {Flavor.ProductName} {kind.ToString().ToLowerInvariant()} tool for server {Version} ({selection.FailureName}). "
                    + $"Install {Flavor.ProductName}'s client tools or set {ToolsVariable} to a folder that contains them. Rejected: "
                    + string.Join("; ", selection.Rejected.Select(r => $"{r.Path} ({r.Reason})")));
            }
        }
    }

    public async Task<BackupArtifact> BackupAsync(ServerProfile server, string schema, IProgress<long>? bytes = null, MySqlFamilyEngine? engine = null, CancellationToken cancellationToken = default)
        => await (engine ?? Engine()).Backup.BackupAsync(
                new BackupRequest
                {
                    Server = server,
                    Database = schema,
                    Method = MySqlFamilyEngine.FamilyCapabilities.BackupMethods[schema == ArtifactNames.GlobalsUnitName ? 1 : 0],
                    Staging = Staging,
                    FileName = $"{(schema == ArtifactNames.GlobalsUnitName ? "accounts" : schema)}-{Guid.NewGuid():N}.sql",
                    BytesWritten = bytes,
                },
                cancellationToken: cancellationToken)
            .ConfigureAwait(false);

    public StagedArtifact Staged(ServerProfile server, BackupArtifact artifact)
        => new(server, Staging, artifact.Path) { Metadata = artifact.Metadata };

    public async Task<MySqlConnection> OpenRootAsync(string? database = null)
        => await Connections.OpenAsync(Profile(), database: database, cancellationToken: TestContext.Current.CancellationToken).ConfigureAwait(false);

    public async Task ExecuteAsync(string sql, string? database = null)
    {
        var connection = await OpenRootAsync(database).ConfigureAwait(false);
        await using (connection.ConfigureAwait(false))
        {
            var command = new MySqlCommand(sql, connection) { CommandTimeout = 600 };
            await using (command.ConfigureAwait(false))
            {
                await command.ExecuteNonQueryAsync(TestContext.Current.CancellationToken).ConfigureAwait(false);
            }
        }
    }

    public async Task<object?> ScalarAsync(string sql, string? database = null)
    {
        var connection = await OpenRootAsync(database).ConfigureAwait(false);
        await using (connection.ConfigureAwait(false))
        {
            var command = new MySqlCommand(sql, connection);
            await using (command.ConfigureAwait(false))
            {
                var value = await command.ExecuteScalarAsync(TestContext.Current.CancellationToken).ConfigureAwait(false);
                return value is DBNull ? null : value;
            }
        }
    }

    public async Task<List<object?[]>> RowsAsync(string sql, string? database = null)
    {
        var rows = new List<object?[]>();
        var connection = await OpenRootAsync(database).ConfigureAwait(false);
        await using (connection.ConfigureAwait(false))
        {
            var command = new MySqlCommand(sql, connection);
            await using (command.ConfigureAwait(false))
            {
                var reader = await command.ExecuteReaderAsync(TestContext.Current.CancellationToken).ConfigureAwait(false);
                await using (reader.ConfigureAwait(false))
                {
                    while (await reader.ReadAsync(TestContext.Current.CancellationToken).ConfigureAwait(false))
                    {
                        var row = new object?[reader.FieldCount];
                        for (var i = 0; i < row.Length; i++)
                        {
                            row[i] = reader.IsDBNull(i) ? null : reader.GetValue(i);
                        }

                        rows.Add(row);
                    }
                }
            }
        }

        return rows;
    }

    public Task DropSchemaAsync(string schema) => ExecuteAsync(MySqlStatements.DropSchema(schema));

    public async Task CreateUserAsync(string user, string password, params string[] grants)
    {
        var account = MySqlStatements.Account(user, "%");
        await ExecuteAsync($"DROP USER IF EXISTS {account}").ConfigureAwait(false);
        await ExecuteAsync($"CREATE USER {account} IDENTIFIED BY {MySqlStatements.QuoteString(password)}").ConfigureAwait(false);
        foreach (var grant in grants)
        {
            await ExecuteAsync($"GRANT {grant} TO {account}").ConfigureAwait(false);
        }
    }

    private Task SeedAsync() => SampleSchema.CreateAsync(this, SampleSchema.Name);

    private sealed class MemorySecrets : ISecretStore
    {
        private readonly Dictionary<string, byte[]> _values = new(StringComparer.Ordinal);

        public byte[]? GetBytes(string name)
        {
            lock (_values)
            {
                return _values.TryGetValue(name, out var value) ? [.. value] : null;
            }
        }

        public void SetBytes(string name, byte[] value)
        {
            lock (_values)
            {
                _values[name] = [.. value];
            }
        }

        public string? GetString(string name) => GetBytes(name) is { } bytes ? Encoding.UTF8.GetString(bytes) : null;

        public void SetString(string name, string value) => SetBytes(name, Encoding.UTF8.GetBytes(value));

        public bool Exists(string name) => GetBytes(name) is not null;

        public void Delete(string name)
        {
            lock (_values)
            {
                _values.Remove(name);
            }
        }

        public void Update(string name, SecretTransform transform)
        {
            lock (_values)
            {
                var result = transform(GetBytes(name));
                if (result is null)
                {
                    _values.Remove(name);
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

        public IReadOnlyList<string> Names()
        {
            lock (_values)
            {
                return [.. _values.Keys];
            }
        }
    }
}

public sealed class StaticOptionsMonitor<T>(T value) : IOptionsMonitor<T>
{
    public T CurrentValue { get; } = value;

    public T Get(string? name) => CurrentValue;

    public IDisposable? OnChange(Action<T, string?> listener) => null;
}

public abstract class MySqlImageFixture(string image, bool gtid) : ServerFixture(EngineFlavor.MySql, image)
{
    protected override bool ServerHasTls => true;

    protected override IContainer BuildContainer(string name)
    {
        var command = new List<string> { "--log-bin=binlog", "--server-id=1", "--character-set-server=utf8mb4" };
        if (gtid)
        {
            command.AddRange(["--gtid-mode=ON", "--enforce-gtid-consistency=ON"]);
        }

        return new MySqlBuilder(Image)
            .WithName(name)
            .WithLabel(ContainerLabel, Flavor.EngineId)
            .WithUsername("root")
            .WithPassword(RootPassword)
            .WithCommand([.. command])
            .Build();
    }
}

public abstract class MariaDbImageFixture(string image, bool tls) : ServerFixture(EngineFlavor.MariaDb, image)
{
    protected override bool ServerHasTls => tls;

    protected override IContainer BuildContainer(string name)
        => new MariaDbBuilder(Image)
            .WithName(name)
            .WithLabel(ContainerLabel, Flavor.EngineId)
            .WithUsername("root")
            .WithPassword(RootPassword)
            .WithCommand("--log-bin=binlog", "--server-id=1", "--binlog-format=ROW", "--character-set-server=utf8mb4")
            .Build();
}

public sealed class MySqlOldestFixture() : MySqlImageFixture("mysql:8.0.46", gtid: false);

public sealed class MySqlNewestFixture() : MySqlImageFixture("mysql:26.10.0", gtid: true);

public sealed class MariaDbOldestFixture() : MariaDbImageFixture("mariadb:10.6.28", tls: false);

public sealed class MariaDbNewestFixture() : MariaDbImageFixture("mariadb:13.1.2", tls: true);

[CollectionDefinition(Name)]
public sealed class MySqlOldestGroup : ICollectionFixture<MySqlOldestFixture>
{
    public const string Name = "mysql-8.0";
}

[CollectionDefinition(Name)]
public sealed class MySqlNewestGroup : ICollectionFixture<MySqlNewestFixture>
{
    public const string Name = "mysql-newest";
}

[CollectionDefinition(Name)]
public sealed class MariaDbOldestGroup : ICollectionFixture<MariaDbOldestFixture>
{
    public const string Name = "mariadb-10.6";
}

[CollectionDefinition(Name)]
public sealed class MariaDbNewestGroup : ICollectionFixture<MariaDbNewestFixture>
{
    public const string Name = "mariadb-newest";
}
