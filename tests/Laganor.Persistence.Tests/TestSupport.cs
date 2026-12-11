using System.Security.Cryptography;
using System.Text;
using Laganor.Core;
using Laganor.Core.Backup;
using Laganor.Core.Catalog;
using Laganor.Core.Configuration;
using Laganor.Core.Secrets;
using Laganor.Persistence.Audit;
using Laganor.Persistence.Configuration;
using Laganor.Persistence.History;
using Laganor.Persistence.Initialization;
using Laganor.Persistence.Profiles;
using Laganor.Persistence.Settings;
using Laganor.Persistence.Storage;
using Laganor.Persistence.Targets;
using Laganor.Persistence.Transfer;
using Laganor.Platform;
using Laganor.Storage.Contract;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Laganor.Persistence.Tests;

internal sealed class TempDirectory : IDisposable
{
    public TempDirectory()
    {
        Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "laganor-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path);
    }

    public string Path { get; }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try
        {
            Directory.Delete(Path, recursive: true);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}

internal sealed class ManualTimeProvider(DateTimeOffset start) : TimeProvider
{
    private DateTimeOffset _now = start;

    public override DateTimeOffset GetUtcNow() => _now;

    public void Advance(TimeSpan delta) => _now += delta;

    public void Set(DateTimeOffset value) => _now = value;
}

internal sealed class InMemorySecretStore : ISecretStore
{
    private readonly Dictionary<string, byte[]> _values = new(StringComparer.Ordinal);
    private readonly Lock _gate = new();

    public byte[]? GetBytes(string name)
    {
        lock (_gate)
        {
            return _values.TryGetValue(name, out var value) ? [.. value] : null;
        }
    }

    public void SetBytes(string name, byte[] value)
    {
        lock (_gate)
        {
            _values[name] = [.. value];
        }
    }

    public string? GetString(string name) => GetBytes(name) is { } bytes ? Encoding.UTF8.GetString(bytes) : null;

    public void SetString(string name, string value) => SetBytes(name, Encoding.UTF8.GetBytes(value));

    public bool Exists(string name)
    {
        lock (_gate)
        {
            return _values.ContainsKey(name);
        }
    }

    public void Delete(string name)
    {
        lock (_gate)
        {
            _values.Remove(name);
        }
    }

    public void Update(string name, SecretTransform transform)
    {
        lock (_gate)
        {
            var current = _values.TryGetValue(name, out var value) ? value.ToArray() : null;
            var result = transform(current);
            if (ReferenceEquals(result, current))
            {
                return;
            }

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
        lock (_gate)
        {
            return [.. _values.Keys.Order(StringComparer.Ordinal)];
        }
    }
}

internal sealed class TestDatabase : IAsyncDisposable
{
    public static readonly DateTimeOffset Start = new(2026, 12, 1, 8, 0, 0, TimeSpan.Zero);

    private readonly bool _ownsDirectory;
    private readonly TempDirectory? _temp;

    private TestDatabase(string root, bool ownsDirectory, TempDirectory? temp, ManualTimeProvider time, InMemorySecretStore secrets, TimeSpan busyTimeout)
    {
        Root = root;
        _ownsDirectory = ownsDirectory;
        _temp = temp;
        Time = time;
        Secrets = secrets;
        Paths = new AppPaths(root);
        var services = new ServiceCollection();
        services.AddSingleton(Paths);
        services.AddSingleton<TimeProvider>(time);
        services.AddSingleton<ISecretStore>(secrets);
        services.AddLaganorPlatform();
        services.AddLaganorPersistence();
        services.AddStorageProvider<InMemoryStorageProvider>();
        services.AddSingleton<Laganor.Core.Notifications.INotificationProvider, FakeNotificationProvider>();
        services.Configure<PersistenceOptions>(o => o.BusyTimeout = busyTimeout);
        Provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true });
    }

    public string Root { get; }

    public AppPaths Paths { get; }

    public ManualTimeProvider Time { get; }

    public InMemorySecretStore Secrets { get; }

    public ServiceProvider Provider { get; }

    public string DatabasePath => Paths.DatabasePath;

    public IDatabaseInitializer Initializer => Provider.GetRequiredService<IDatabaseInitializer>();

    public IServerProfileRepository Profiles => Provider.GetRequiredService<IServerProfileRepository>();

    public ISettingsRepository Settings => Provider.GetRequiredService<ISettingsRepository>();

    public DatabaseOptionsMonitor Options => Provider.GetRequiredService<DatabaseOptionsMonitor>();

    public IRunHistoryStore History => Provider.GetRequiredService<IRunHistoryStore>();

    public IAuditLog Audit => Provider.GetRequiredService<IAuditLog>();

    public IConfigurationTransfer Transfer => Provider.GetRequiredService<IConfigurationTransfer>();

    public IStorageTargetRepository Targets => Provider.GetRequiredService<IStorageTargetRepository>();

    public Notifications.INotificationChannelRepository Channels => Provider.GetRequiredService<Notifications.INotificationChannelRepository>();

    public Notifications.INotificationDeliveryStore Deliveries => Provider.GetRequiredService<Notifications.INotificationDeliveryStore>();

    public IBackupCatalog Catalog => Provider.GetRequiredService<IBackupCatalog>();

    public static async Task<TestDatabase> CreateAsync(bool initialize = true, TimeSpan? busyTimeout = null)
    {
        var temp = new TempDirectory();
        var database = new TestDatabase(
            System.IO.Path.Combine(temp.Path, "home"),
            ownsDirectory: true,
            temp,
            new ManualTimeProvider(Start),
            new InMemorySecretStore(),
            busyTimeout ?? TimeSpan.FromSeconds(10));
        if (initialize)
        {
            await database.Initializer.InitializeAsync(TestContext.Current.CancellationToken);
        }

        return database;
    }

    public TestDatabase Reopen(TimeSpan? busyTimeout = null)
        => new(Root, ownsDirectory: false, temp: null, Time, Secrets, busyTimeout ?? TimeSpan.FromSeconds(10));

    public LaganorDbContext CreateContext() => Provider.GetRequiredService<IDbContextFactory<LaganorDbContext>>().CreateDbContext();

    public SqliteConnection OpenRaw()
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = DatabasePath,
            Mode = SqliteOpenMode.ReadWrite,
            Pooling = false,
            DefaultTimeout = 10,
        }.ToString());
        connection.Open();
        return connection;
    }

    public long Scalar(string sql)
    {
        using var connection = OpenRaw();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return Convert.ToInt64(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture);
    }

    public string? ScalarText(string sql)
    {
        using var connection = OpenRaw();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return command.ExecuteScalar() as string;
    }

    public void Execute(string sql)
    {
        using var connection = OpenRaw();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    public async ValueTask DisposeAsync()
    {
        await Provider.DisposeAsync();
        if (_ownsDirectory)
        {
            _temp?.Dispose();
        }
    }
}

internal static class Samples
{
    public static ServerProfile Profile(string id, string? name = null)
    {
        var profile = new ServerProfile
        {
            Id = id,
            Name = name ?? $"Server {id}",
            Engine = "sqlserver",
            Connection = new ConnectionOptions
            {
                Host = $"{id}.example",
                Port = 1433,
                UserName = "backup",
                PasswordSecretName = $"db-password-{id}",
                ConnectTimeoutSeconds = 20,
            },
            Databases = new DatabaseSelectionOptions
            {
                Mode = DatabaseSelectionMode.ExplicitList,
                Include = ["Sales", "Stock"],
                Exclude = ["Scratch"],
                IncludeSystemDatabases = true,
            },
            StagingDirectory = $"/stage/{id}",
            ServerStagingDirectory = $"D:\\Stage\\{id}",
            StoragePrefix = $"prefix/{id}",
            Jobs = [Laganor.Core.Jobs.BackupJob.ImplicitFull("0 30 2 * * ?")],
            Enabled = true,
        };
        profile.EngineSettings["IntegratedSecurity"] = "false";
        profile.EngineSettings["Checksum"] = "true";
        return profile;
    }

    public static BackupRunReport Run(
        string serverId,
        DateTimeOffset started,
        RunTrigger trigger = RunTrigger.Scheduled,
        params BackupResult[] results)
        => new(started, results.Length == 0 ? [Success("Sales")] : results)
        {
            ServerId = serverId,
            ServerName = $"Server {serverId}",
            EngineId = "sqlserver",
            FinishedUtc = started.AddMinutes(5),
            Trigger = trigger,
        };

    public static BackupResult Success(string database) => new()
    {
        Database = database,
        Status = BackupStatus.Success,
        BackupPath = $"/stage/{database}.bak",
        EncryptedPath = $"/stage/{database}.bak.enc",
        PlainSha256 = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(database))),
        StorageObjectId = $"obj-{database}",
        StorageObjectName = $"{database}.bak.enc",
        SizeBytes = 123_456,
        Duration = TimeSpan.FromMilliseconds(4_321),
    };

    public static BackupResult Failure(string database) => new()
    {
        Database = database,
        Status = BackupStatus.Failed,
        FailedPhase = BackupPhase.Uploading,
        ErrorCode = "core.storage-failed",
        ErrorDetail = "The upload failed.",
        Duration = TimeSpan.FromMilliseconds(250),
    };

    public static AuditEntry Audit(string action, string actor = "alice", string? target = "erp") => new()
    {
        Action = action,
        Actor = new AuditActor($"id-{actor}", actor),
        TargetType = "server-profile",
        TargetId = target,
        Outcome = AuditOutcome.Success,
        Detail = new System.Text.Json.Nodes.JsonObject { ["field"] = "cron", ["count"] = 2 },
        SourceAddress = "192.0.2.10",
    };

    public static async Task<StoredServerProfile> SaveProfileAsync(TestDatabase database, string id, string? name = null)
        => await database.Profiles.CreateAsync(Profile(id, name), TestContext.Current.CancellationToken);

}
