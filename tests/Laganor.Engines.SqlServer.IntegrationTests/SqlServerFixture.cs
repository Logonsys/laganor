using System.Text;
using DotNet.Testcontainers.Configurations;
using Laganor.Core;
using Laganor.Core.Configuration;
using Laganor.Core.Engines;
using Laganor.Core.Secrets;
using Laganor.Core.Staging;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Testcontainers.MsSql;
using Xunit;

namespace Laganor.Engines.SqlServer.IntegrationTests;

[CollectionDefinition(Name)]
public sealed class SqlServerTestGroup : ICollectionFixture<SqlServerFixture>
{
    public const string Name = "SqlServer";
}

public sealed class SqlServerFixture : IAsyncLifetime
{
    public const string Image = "mcr.microsoft.com/mssql/server:2022-latest";
    public const string ContainerLabel = "laganor.tests";
    public const string SqlServerStagingDirectory = "/laganor/staging";
    public const string SmallDatabase = "LaganorSmall";
    public const string OtherDatabase = "LaganorOther";
    public const string WeirdDatabase = "Weird ]Name 'q";
    public const string KnownRowName = "known-row";
    public const string BackupLogin = "laganor_backup_it";
    public const string AdminSecretName = "sql-admin";
    public const string BackupLoginSecretName = "sql-backup-login";
    public const int SqlServerPort = 1433;
    private const string MssqlGroupId = "10001";
    private const string MssqlHome = "/var/opt/mssql";

    private readonly string _runId = Guid.NewGuid().ToString("N")[..12];
    private readonly InMemorySecretStore _secrets = new();
    private MsSqlContainer? _container;

    public SqlServerFixture()
    {
        RootDirectory = Path.Combine(Path.GetTempPath(), $"laganor-it-{_runId}");
        AgentStagingDirectory = Path.Combine(RootDirectory, "staging");
        AdminPassword = $"Lg-{_runId}-Aa1!";
        BackupLoginPassword = $"Bk-{_runId}-Zz9!";
        Connections = new SqlConnectionFactory(_secrets);
        Paths = new AppPaths(Path.Combine(RootDirectory, "data"));
    }

    public string RootDirectory { get; }

    public string AgentStagingDirectory { get; }

    public string AdminPassword { get; }

    public string BackupLoginPassword { get; }

    public SqlConnectionFactory Connections { get; }

    public AppPaths Paths { get; }

    public string ServerHost { get; private set; } = "";

    public int ServerPort { get; private set; }

    public string ContainerName => $"laganor-it-{_runId}";

    public async ValueTask InitializeAsync()
    {
        Directory.CreateDirectory(AgentStagingDirectory);
        Directory.CreateDirectory(Paths.RootDirectory);
        _secrets.SetString(AdminSecretName, AdminPassword);
        _secrets.SetString(BackupLoginSecretName, BackupLoginPassword);

        TestcontainersSettings.ResourceReaperEnabled = false;
        var builder = new MsSqlBuilder(Image)
            .WithName(ContainerName)
            .WithLabel(ContainerLabel, "sqlserver")
            .WithPassword(AdminPassword)
            .WithBindMount(AgentStagingDirectory, SqlServerStagingDirectory);

        if (LinuxHostUserId() is { } userId)
        {
            builder = builder
                .WithEnvironment("HOME", MssqlHome)
                .WithCreateParameterModifier(parameters => parameters.User = $"{userId}:{MssqlGroupId}");
        }

        _container = builder.Build();
        await _container.StartAsync().ConfigureAwait(false);
        ServerHost = _container.Hostname;
        ServerPort = _container.GetMappedPublicPort(SqlServerPort);

        await SeedAsync().ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        if (_container is not null)
        {
            await _container.DisposeAsync().ConfigureAwait(false);
        }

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
    }

    public ServerProfile AdminProfile(params string[] explicitDatabases) => Profile("it-admin", "sa", AdminSecretName, explicitDatabases);

    public ServerProfile BackupLoginProfile(params string[] explicitDatabases)
        => Profile("it-backup", BackupLogin, BackupLoginSecretName, explicitDatabases);

    public ServerProfile Profile(string id, string userId, string secretName, params string[] explicitDatabases)
    {
        var profile = new ServerProfile
        {
            Id = id,
            Name = id,
            StagingDirectory = AgentStagingDirectory,
            ServerStagingDirectory = SqlServerStagingDirectory,
            Connection = new ConnectionOptions
            {
                Host = ServerHost,
                Port = ServerPort,
                UserName = userId,
                PasswordSecretName = secretName,
                ConnectTimeoutSeconds = 30,
            },
            Databases = explicitDatabases.Length == 0
                ? new DatabaseSelectionOptions()
                : new DatabaseSelectionOptions { Mode = DatabaseSelectionMode.ExplicitList, Include = [.. explicitDatabases] },
        };
        new SqlServerSettings { IntegratedSecurity = false, TrustServerCertificate = true }.ApplyTo(profile);
        return profile;
    }

    public TransientCredential AdminCredential => TransientCredential.WithPassword("sa", AdminPassword);

    public SqlServerCatalog Catalog() => new(Connections);

    public SqlServerBackupService BackupService() => new(Connections, NullLogger<SqlServerBackupService>.Instance);

    public SqlServerProvisioner Provisioner() => new(Connections, NullLogger<SqlServerProvisioner>.Instance);

    public SqlServerPreflight Preflight(LaganorOptions? options = null)
        => new(Monitor(options ?? new LaganorOptions()), Catalog(), BackupService(), Paths);

    public StagingPathMap StagingMap(ServerProfile server) => new LaganorOptions().StagingMapFor(server, Paths);

    public async Task<string> BackupAsync(
        ServerProfile server,
        string database,
        string fileName,
        IProgress<int>? progress = null,
        bool compression = true,
        CancellationToken cancellationToken = default)
    {
        var artifact = await BackupService().BackupAsync(
            new BackupRequest
            {
                Server = server,
                Database = database,
                Method = SqlServerEngine.SqlServerCapabilities.BackupMethods[0],
                Staging = StagingMap(server),
                FileName = fileName,
                Compression = compression,
            },
            progress,
            cancellationToken).ConfigureAwait(false);
        return artifact.Path;
    }

    public Task VerifyAsync(ServerProfile server, string path, CancellationToken cancellationToken = default)
        => BackupService().VerifyAsync(new StagedArtifact(server, StagingMap(server), path), cancellationToken);

    public Task RestoreAsync(
        ServerProfile server,
        string path,
        string newDatabaseName,
        IProgress<int>? progress = null,
        CancellationToken cancellationToken = default)
        => BackupService().RestoreAsNewDatabaseAsync(new StagedArtifact(server, StagingMap(server), path), newDatabaseName, progress, cancellationToken);

    public async Task<ProvisionResult> EnsureBackupLoginAsync(CancellationToken cancellationToken)
        => await Provisioner().EnsureBackupLoginAsync(
            AdminProfile(),
            AdminCredential,
            new BackupLoginRequest(BackupLogin, IsIntegratedAccount: false, BackupLoginPassword),
            [SmallDatabase, WeirdDatabase, "model"],
            cancellationToken).ConfigureAwait(false);

    public async Task ExecuteAsync(string sql, string database = SqlConnectionFactory.MasterDatabase, CancellationToken cancellationToken = default)
    {
        var connection = await Connections.OpenAsync(AdminProfile(), AdminCredential, database, cancellationToken).ConfigureAwait(false);
        await using (connection.ConfigureAwait(false))
        {
            var command = new SqlCommand(sql, connection) { CommandTimeout = 600 };
            await using (command.ConfigureAwait(false))
            {
                await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }
        }
    }

    public async Task<object?> ScalarAsync(string sql, string database = SqlConnectionFactory.MasterDatabase, CancellationToken cancellationToken = default)
    {
        var connection = await Connections.OpenAsync(AdminProfile(), AdminCredential, database, cancellationToken).ConfigureAwait(false);
        await using (connection.ConfigureAwait(false))
        {
            var command = new SqlCommand(sql, connection);
            await using (command.ConfigureAwait(false))
            {
                return await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
            }
        }
    }

    public async Task DropDatabaseIfExistsAsync(string database)
    {
        var quoted = SqlStatements.QuoteIdentifier(database);
        await ExecuteAsync($"IF DB_ID(N'{database.Replace("'", "''", StringComparison.Ordinal)}') IS NOT NULL "
                           + $"BEGIN ALTER DATABASE {quoted} SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE {quoted}; END")
            .ConfigureAwait(false);
    }

    public static IOptionsMonitor<LaganorOptions> Monitor(LaganorOptions options) => new StaticOptionsMonitor<LaganorOptions>(options);

    private async Task SeedAsync()
    {
        foreach (var database in new[] { SmallDatabase, OtherDatabase, WeirdDatabase })
        {
            var quoted = SqlStatements.QuoteIdentifier(database);
            await ExecuteAsync($"CREATE DATABASE {quoted}; ALTER DATABASE {quoted} SET RECOVERY SIMPLE;").ConfigureAwait(false);
            await ExecuteAsync(
                $"CREATE TABLE dbo.Items (Id int NOT NULL PRIMARY KEY, Name nvarchar(64) NOT NULL); "
                + $"INSERT dbo.Items (Id, Name) VALUES (42, N'{KnownRowName}');",
                database).ConfigureAwait(false);
        }
    }

    public static MsSqlBuilder RunAsHostUser(MsSqlBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        return LinuxHostUserId() is { } userId
            ? builder.WithEnvironment("HOME", MssqlHome).WithCreateParameterModifier(parameters => parameters.User = $"{userId}:{MssqlGroupId}")
            : builder;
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

    private sealed class InMemorySecretStore : ISecretStore
    {
        private readonly Dictionary<string, byte[]> _values = new(StringComparer.Ordinal);

        public byte[]? GetBytes(string name) => _values.TryGetValue(name, out var value) ? [.. value] : null;

        public void SetBytes(string name, byte[] value) => _values[name] = [.. value];

        public string? GetString(string name) => GetBytes(name) is { } bytes ? Encoding.UTF8.GetString(bytes) : null;

        public void SetString(string name, string value) => SetBytes(name, Encoding.UTF8.GetBytes(value));

        public bool Exists(string name) => _values.ContainsKey(name);

        public void Delete(string name) => _values.Remove(name);

        public void Update(string name, SecretTransform transform)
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

    private sealed class StaticOptionsMonitor<T>(T value) : IOptionsMonitor<T>
    {
        public T CurrentValue { get; } = value;

        public T Get(string? name) => CurrentValue;

        public IDisposable? OnChange(Action<T, string?> listener) => null;
    }
}
