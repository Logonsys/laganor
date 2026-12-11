using System.Collections.Concurrent;
using System.Text;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Configurations;
using DotNet.Testcontainers.Networks;
using Laganor.Core;
using Laganor.Core.Backup;
using Laganor.Core.Chains;
using Laganor.Core.Configuration;
using Laganor.Core.Engines;
using Laganor.Core.Preflight;
using Laganor.Core.Secrets;
using Laganor.Core.Staging;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging.Abstractions;
using Testcontainers.MsSql;
using Xunit;

namespace Laganor.Engines.SqlServer.IntegrationTests;

public sealed class AvailabilityGroupFixture : IAsyncLifetime
{
    public const string GroupName = "laganor_ag";
    public const string GroupDatabase = "LaganorAg";
    public const string StandaloneDatabase = "LaganorAlone";
    public const string SecretName = "sql-ag-admin";
    private const string CertificatePath = "/var/opt/mssql/data/laganor_ag";
    private readonly string _runId = Guid.NewGuid().ToString("N")[..10];
    private readonly AgSecrets _secrets = new();
    private readonly List<MsSqlContainer> _containers = [];
    private INetwork? _network;

    public AvailabilityGroupFixture()
    {
        RootDirectory = Path.Combine(Path.GetTempPath(), $"laganor-ag-{_runId}");
        Password = $"Ag-{_runId}-Aa1!";
        Connections = new SqlConnectionFactory(_secrets);
    }

    public string RootDirectory { get; }

    public string Password { get; }

    public SqlConnectionFactory Connections { get; }

    public string? SkipReason { get; private set; }

    public string StagingFor(int replica) => Path.Combine(RootDirectory, "staging" + replica);

    public async ValueTask InitializeAsync()
    {
        _secrets.SetString(SecretName, Password);
        TestcontainersSettings.ResourceReaperEnabled = false;
        _network = new NetworkBuilder().WithName("laganor-ag-" + _runId).Build();
        await _network.CreateAsync().ConfigureAwait(false);
        foreach (var replica in new[] { 1, 2 })
        {
            Directory.CreateDirectory(StagingFor(replica));
            var container = SqlServerFixture.RunAsHostUser(new MsSqlBuilder(SqlServerFixture.Image))
                .WithName($"laganor-ag-{_runId}-{replica}")
                .WithLabel(SqlServerFixture.ContainerLabel, "sqlserver-ag")
                .WithPassword(Password)
                .WithHostname("sql" + replica)
                .WithNetwork(_network)
                .WithNetworkAliases("sql" + replica)
                .WithEnvironment("MSSQL_ENABLE_HADR", "1")
                .WithBindMount(StagingFor(replica), SqlServerFixture.SqlServerStagingDirectory)
                .Build();
            _containers.Add(container);
        }

        await Task.WhenAll(_containers.Select(c => c.StartAsync())).ConfigureAwait(false);
        try
        {
            await CreateGroupAsync().ConfigureAwait(false);
        }
        catch (SqlException ex)
        {
            SkipReason = "The availability group could not be created in containers: " + ex.Message;
        }
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var container in _containers)
        {
            await container.DisposeAsync().ConfigureAwait(false);
        }

        if (_network is not null)
        {
            await _network.DeleteAsync().ConfigureAwait(false);
        }

        SqlConnection.ClearAllPools();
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

    public ServerProfile Profile(int replica, Action<SqlServerSettings>? configure = null)
    {
        var container = _containers[replica - 1];
        var profile = new ServerProfile
        {
            Id = "ag-" + replica,
            Name = "ag-" + replica,
            StagingDirectory = StagingFor(replica),
            ServerStagingDirectory = SqlServerFixture.SqlServerStagingDirectory,
            Connection = new ConnectionOptions
            {
                Host = container.Hostname,
                Port = container.GetMappedPublicPort(SqlServerFixture.SqlServerPort),
                UserName = "sa",
                PasswordSecretName = SecretName,
                ConnectTimeoutSeconds = 30,
            },
        };
        var settings = new SqlServerSettings { IntegratedSecurity = false, TrustServerCertificate = true };
        configure?.Invoke(settings);
        settings.ApplyTo(profile);
        return profile;
    }

    public async Task ExecuteAsync(int replica, string sql, string database = SqlConnectionFactory.MasterDatabase)
    {
        var connection = await Connections.OpenAsync(Profile(replica), database: database).ConfigureAwait(false);
        await using (connection.ConfigureAwait(false))
        {
            var command = new SqlCommand(sql, connection) { CommandTimeout = 300 };
            await using (command.ConfigureAwait(false))
            {
                await command.ExecuteNonQueryAsync().ConfigureAwait(false);
            }
        }
    }

    public async Task<object?> ScalarAsync(int replica, string sql, string database = SqlConnectionFactory.MasterDatabase)
    {
        var connection = await Connections.OpenAsync(Profile(replica), database: database).ConfigureAwait(false);
        await using (connection.ConfigureAwait(false))
        {
            var command = new SqlCommand(sql, connection) { CommandTimeout = 300 };
            await using (command.ConfigureAwait(false))
            {
                return await command.ExecuteScalarAsync().ConfigureAwait(false);
            }
        }
    }

    private static string Endpoint(int replica) => "tcp:" + new string('/', 2) + "sql" + replica.ToString(System.Globalization.CultureInfo.InvariantCulture) + ":5022";

    private async Task CreateGroupAsync()
    {
        var key = Password.Replace("'", "''", StringComparison.Ordinal);
        foreach (var replica in new[] { 1, 2 })
        {
            await ExecuteAsync(replica, $"CREATE MASTER KEY ENCRYPTION BY PASSWORD = '{key}';").ConfigureAwait(false);
        }

        await ExecuteAsync(1, $"""
            CREATE CERTIFICATE laganor_ag_cert WITH SUBJECT = 'laganor ag';
            BACKUP CERTIFICATE laganor_ag_cert TO FILE = '{CertificatePath}.cer'
                WITH PRIVATE KEY (FILE = '{CertificatePath}.pvk', ENCRYPTION BY PASSWORD = '{key}');
            """).ConfigureAwait(false);
        foreach (var extension in new[] { ".cer", ".pvk" })
        {
            var bytes = await _containers[0].ReadFileAsync(CertificatePath + extension).ConfigureAwait(false);
            await _containers[1].CopyAsync(bytes, CertificatePath + extension, fileMode: Unix.FileMode644).ConfigureAwait(false);
        }

        await ExecuteAsync(2, $"""
            CREATE CERTIFICATE laganor_ag_cert FROM FILE = '{CertificatePath}.cer'
                WITH PRIVATE KEY (FILE = '{CertificatePath}.pvk', DECRYPTION BY PASSWORD = '{key}');
            """).ConfigureAwait(false);
        foreach (var replica in new[] { 1, 2 })
        {
            await ExecuteAsync(replica, """
                CREATE ENDPOINT laganor_hadr AS TCP (LISTENER_PORT = 5022)
                    FOR DATABASE_MIRRORING (ROLE = ALL, AUTHENTICATION = CERTIFICATE laganor_ag_cert, ENCRYPTION = REQUIRED ALGORITHM AES);
                ALTER ENDPOINT laganor_hadr STATE = STARTED;
                """).ConfigureAwait(false);
        }

        await ExecuteAsync(1, $"""
            CREATE AVAILABILITY GROUP [{GroupName}] WITH (CLUSTER_TYPE = NONE)
            FOR REPLICA ON
                N'sql1' WITH (ENDPOINT_URL = N'{Endpoint(1)}', AVAILABILITY_MODE = SYNCHRONOUS_COMMIT, FAILOVER_MODE = MANUAL, SEEDING_MODE = AUTOMATIC, SECONDARY_ROLE (ALLOW_CONNECTIONS = ALL)),
                N'sql2' WITH (ENDPOINT_URL = N'{Endpoint(2)}', AVAILABILITY_MODE = SYNCHRONOUS_COMMIT, FAILOVER_MODE = MANUAL, SEEDING_MODE = AUTOMATIC, SECONDARY_ROLE (ALLOW_CONNECTIONS = ALL));
            ALTER AVAILABILITY GROUP [{GroupName}] GRANT CREATE ANY DATABASE;
            """).ConfigureAwait(false);
        await ExecuteAsync(2, $"""
            ALTER AVAILABILITY GROUP [{GroupName}] JOIN WITH (CLUSTER_TYPE = NONE);
            ALTER AVAILABILITY GROUP [{GroupName}] GRANT CREATE ANY DATABASE;
            """).ConfigureAwait(false);
        await ExecuteAsync(1, $"""
            CREATE DATABASE [{GroupDatabase}];
            ALTER DATABASE [{GroupDatabase}] SET RECOVERY FULL;
            CREATE DATABASE [{StandaloneDatabase}];
            """).ConfigureAwait(false);
        await ExecuteAsync(1, "CREATE TABLE dbo.Items (Id int NOT NULL PRIMARY KEY); INSERT dbo.Items VALUES (1), (2);", GroupDatabase).ConfigureAwait(false);
        await ExecuteAsync(1, $"""
            BACKUP DATABASE [{GroupDatabase}] TO DISK = N'/var/opt/mssql/data/laganor_ag_seed.bak';
            ALTER AVAILABILITY GROUP [{GroupName}] ADD DATABASE [{GroupDatabase}];
            """).ConfigureAwait(false);
        for (var attempt = 0; attempt < 120; attempt++)
        {
            var state = await ScalarAsync(2, $"""
                SELECT TOP (1) drs.synchronization_state_desc
                FROM sys.dm_hadr_database_replica_states drs
                JOIN sys.databases d ON d.database_id = drs.database_id
                WHERE d.name = N'{GroupDatabase}' AND drs.is_local = 1;
                """).ConfigureAwait(false);
            if (state is "SYNCHRONIZED")
            {
                return;
            }

            await Task.Delay(TimeSpan.FromSeconds(1)).ConfigureAwait(false);
        }

        throw new TimeoutException("The database did not reach the secondary replica.");
    }

    private sealed class AgSecrets : ISecretStore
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
}

[CollectionDefinition(Name)]
public sealed class AvailabilityGroupTestGroup : ICollectionFixture<AvailabilityGroupFixture>
{
    public const string Name = "SqlServerAvailabilityGroup";
}

[Collection(AvailabilityGroupTestGroup.Name)]
[Trait("Category", "Integration")]
public sealed class AvailabilityGroupTests(AvailabilityGroupFixture fixture)
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private SqlServerCatalog Catalog() => new(fixture.Connections);

    private SqlServerBackupService Backup() => new(fixture.Connections, NullLogger<SqlServerBackupService>.Instance);

    private StagingPathMap Staging(ServerProfile server) => new LaganorOptions().StagingMapFor(server, new AppPaths(Path.Combine(fixture.RootDirectory, "home")));

    [Fact]
    public async Task OnThePrimaryTheGroupDatabaseIsSkippedBecauseTheGroupPrefersTheSecondary()
    {
        Assert.SkipWhen(fixture.SkipReason is not null, fixture.SkipReason ?? "");
        var primary = fixture.Profile(1);

        var databases = await Catalog().ListDatabasesAsync(primary, credential: null, Token);
        var ignoring = await Catalog().ListDatabasesAsync(fixture.Profile(1, s => s.FollowBackupPreference = false), credential: null, Token);
        var replicas = await Catalog().GetAvailabilityAsync(primary, Token);

        Assert.Equal(SqlServerAvailabilityCodes.NotPreferredReplica, databases.Single(d => d.Name == AvailabilityGroupFixture.GroupDatabase).SkipCode);
        Assert.Null(databases.Single(d => d.Name == AvailabilityGroupFixture.StandaloneDatabase).SkipCode);
        Assert.Null(ignoring.Single(d => d.Name == AvailabilityGroupFixture.GroupDatabase).SkipCode);
        Assert.Null(databases.Single(d => d.Name == AvailabilityGroupFixture.GroupDatabase).IneligibleReason(BackupKind.Differential));
        Assert.Equal(new AvailabilityReplica(IsPrimary: true, IsPreferred: false), replicas[AvailabilityGroupFixture.GroupDatabase]);
        Assert.False(replicas.ContainsKey(AvailabilityGroupFixture.StandaloneDatabase));
    }

    [Fact]
    public async Task OnTheSecondaryAFullIsCopyOnlyADifferentialIsRefusedAndTheLogContinuesToARestorableChain()
    {
        Assert.SkipWhen(fixture.SkipReason is not null, fixture.SkipReason ?? "");
        var secondary = fixture.Profile(2, s => s.CopyOnly = false);
        var databases = await Catalog().ListDatabasesAsync(secondary, credential: null, Token);
        var group = databases.Single(d => d.Name == AvailabilityGroupFixture.GroupDatabase);
        Assert.Null(group.SkipCode);
        Assert.Equal(SqlServerAvailabilityCodes.SecondaryNoDifferential, group.IneligibleReason(BackupKind.Differential));

        var full = await BackupAsync(secondary, BackupKind.Full, "full");
        Assert.Equal(true, full.CopyOnly);
        await fixture.ExecuteAsync(1, "INSERT dbo.Items VALUES (3);", AvailabilityGroupFixture.GroupDatabase);
        await WaitForReplicaAsync(3);
        var fullArtifact = Chain(full, BackupKind.Full, "f");
        var chain = new SqlServerChain(fixture.Connections, NullLogger<SqlServerChain>.Instance);
        var check = await chain.CheckAsync(
            new ChainCheckRequest { Server = secondary, Database = AvailabilityGroupFixture.GroupDatabase, Kind = BackupKind.Log, Candidates = [new(fullArtifact, true)] },
            Token);
        Assert.True(check.Intact, check.BreakCode);

        var log = await BackupAsync(secondary, BackupKind.Log, "log");
        var restored = AvailabilityGroupFixture.GroupDatabase + "_restored";
        try
        {
            await chain.RestoreChainAsync(
                new ChainRestoreRequest
                {
                    Server = secondary,
                    Staging = Staging(secondary),
                    Steps = [new(full.Path, fullArtifact), new(log.Path, Chain(log, BackupKind.Log, "l"))],
                    NewDatabaseName = restored,
                },
                cancellationToken: Token);

            Assert.Equal(3, (int)(await fixture.ScalarAsync(2, "SELECT COUNT(*) FROM dbo.Items;", restored))!);
        }
        finally
        {
            SqlConnection.ClearAllPools();
            await fixture.ExecuteAsync(2, $"IF DB_ID(N'{restored}') IS NOT NULL BEGIN ALTER DATABASE [{restored}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{restored}]; END;");
            File.Delete(full.Path);
            File.Delete(log.Path);
        }
    }

    [Fact]
    public async Task ThePreflightTellsWhereTheGroupDatabaseIsBackedUp()
    {
        Assert.SkipWhen(fixture.SkipReason is not null, fixture.SkipReason ?? "");
        var options = new LaganorOptions();

        var onPrimary = await Preflight(options).RunAsync(fixture.Profile(1), cancellationToken: Token);
        var onSecondary = await Preflight(options).RunAsync(fixture.Profile(2), cancellationToken: Token);

        var primaryCheck = onPrimary.Checks.Single(c => c.Kind == SqlServerPreflightChecks.AvailabilityGroup);
        Assert.Equal(SqlServerPreflightFindings.AvailabilitySomeElsewhere, primaryCheck.Finding);
        Assert.Contains(AvailabilityGroupFixture.GroupDatabase, primaryCheck.Detail, StringComparison.Ordinal);
        Assert.Equal(SqlServerPreflightFindings.AvailabilityBackedUpHere, onSecondary.Checks.Single(c => c.Kind == SqlServerPreflightChecks.AvailabilityGroup).Finding);
    }

    private SqlServerPreflight Preflight(LaganorOptions options)
        => new(SqlServerFixture.Monitor(options), Catalog(), Backup(), new AppPaths(Path.Combine(fixture.RootDirectory, "home")));

    private async Task WaitForReplicaAsync(int rows)
    {
        for (var attempt = 0; attempt < 60; attempt++)
        {
            if (await fixture.ScalarAsync(2, "SELECT COUNT(*) FROM dbo.Items;", AvailabilityGroupFixture.GroupDatabase) is int count && count == rows)
            {
                return;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(500), Token);
        }
    }

    private async Task<BackupArtifact> BackupAsync(ServerProfile server, BackupKind kind, string name)
    {
        var method = SqlServerEngine.SqlServerCapabilities.FindMethod(kind, BackupUnit.Database)!;
        return await Backup().BackupAsync(
            new BackupRequest
            {
                Server = server,
                Database = AvailabilityGroupFixture.GroupDatabase,
                Method = method,
                Staging = Staging(server),
                FileName = name + "_" + Guid.NewGuid().ToString("N")[..8] + method.ArtifactExtension,
                Compression = false,
            },
            cancellationToken: Token);
    }

    private static ChainArtifact Chain(BackupArtifact artifact, BackupKind kind, string id)
        => new(id, kind, artifact.CopyOnly ?? false, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, artifact.Metadata);
}
