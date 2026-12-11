using System.Text.Json.Nodes;
using Laganor.Core;
using Laganor.Core.Backup;
using Laganor.Core.Catalog;
using Laganor.Core.Crypto;
using Laganor.Core.Engines;
using Laganor.Core.Notifications;
using Laganor.Core.Restore;
using Laganor.Core.Secrets;
using Laganor.Core.Staging;
using Laganor.Core.Storage;
using Laganor.Persistence;
using Laganor.Persistence.Initialization;
using Laganor.Persistence.Targets;
using Laganor.Platform;
using Laganor.Storage.FileSystem;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Laganor.Engines.PostgreSql.IntegrationTests;

[Collection(Postgres19Group.Name)]
[Trait("Category", "Integration")]
public sealed class EndToEndTests(Postgres19Fixture fixture) : IAsyncLifetime
{
    private readonly string _root = Path.Combine(fixture.RootDirectory, "e2e-" + Guid.NewGuid().ToString("N")[..8]);
    private ServiceProvider? _provider;

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private ServiceProvider Services => _provider ?? throw new InvalidOperationException("Not initialised.");

    private string TargetRoot => Path.Combine(_root, "target");

    public async ValueTask InitializeAsync()
    {
        Directory.CreateDirectory(TargetRoot);
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(new AppPaths(Path.Combine(_root, "home")));
        services.AddSingleton<ISecretStore>(fixture.Secrets);
        services.AddSingleton<IBackupNotifier, SilentNotifier>();
        services.AddLaganorCore();
        services.AddLaganorPlatform();
        services.AddLaganorPersistence();
        services.AddLaganorPostgreSqlEngine();
        services.AddLaganorFileSystemStorage();
        _provider = services.BuildServiceProvider();
        await Services.GetRequiredService<IDatabaseInitializer>().InitializeAsync(Token);
        var keyring = Services.GetRequiredService<IKeyring>();
        if (keyring.List().Count == 0)
        {
            keyring.CreateFirstKey();
        }
        await Services.GetRequiredService<IStorageTargetRepository>().CreateAsync(
            new StorageTarget
            {
                Id = "vault",
                Name = "vault",
                Kind = FileSystemStorageProvider.ProviderKind,
                Settings = new JsonObject { [FileSystemStorageProvider.RootSetting] = TargetRoot },
            },
            cancellationToken: Token);
    }

    public async ValueTask DisposeAsync()
    {
        if (_provider is not null)
        {
            await _provider.DisposeAsync();
        }

        SqliteConnection.ClearAllPools();
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    [Fact]
    public async Task ClusterJobsBuildAWalChainThatRestoresOneDatabaseThroughThePlanToTheChosenMoment()
    {
        fixture.RequireTools();
        await PhysicalFixtures.AllowReplicationAsync(fixture);
        var suffix = Guid.NewGuid().ToString("N")[..8];
        var database = "chain_" + suffix;
        var atPoint = database + "_point";
        var server = fixture.Profile("it-cluster-jobs", PostgreSqlFixture.AdminUser, PostgreSqlFixture.AdminSecretName, PhysicalFixtures.Container(fixture), database);
        var full = new Core.Jobs.BackupJob { Id = "cluster", Name = "Cluster", Kind = BackupKind.Full, Unit = BackupUnit.Instance };
        var log = new Core.Jobs.BackupJob { Id = "wal", Name = "WAL", Kind = BackupKind.Log, Unit = BackupUnit.Instance };
        server.Jobs = [full, log];
        var slot = Physical.PhysicalNames.SlotFor(server.Id);
        try
        {
            await fixture.ExecuteAsync($"CREATE DATABASE {database}");
            await fixture.ExecuteAsync("CREATE TABLE t (id int PRIMARY KEY); INSERT INTO t VALUES (1);", database);
            var orchestrator = Services.GetRequiredService<IBackupOrchestrator>();

            var promoted = await orchestrator.RunAsync(new BackupRunRequest { Server = server, Job = log }, cancellationToken: Token);
            await fixture.ExecuteAsync("INSERT INTO t VALUES (2)", database);
            var point = new DateTimeOffset((DateTime)(await fixture.ScalarAsync<DateTime>("SELECT clock_timestamp()")), TimeSpan.Zero);
            await fixture.ExecuteAsync("INSERT INTO t VALUES (3)", database);
            var firstLog = await orchestrator.RunAsync(new BackupRunRequest { Server = server, Job = log }, cancellationToken: Token);
            await fixture.ExecuteAsync("INSERT INTO t VALUES (4)", database);
            var secondLog = await orchestrator.RunAsync(new BackupRunRequest { Server = server, Job = log }, cancellationToken: Token);

            foreach (var report in new[] { promoted, firstLog, secondLog })
            {
                Assert.False(report.AnyFailed, report.FailureDetail ?? string.Join("; ", report.Results.Select(r => $"{r.ErrorCode} {r.ErrorDetail}")));
            }

            var taken = Assert.Single(promoted.Results);
            Assert.Equal(ArtifactNames.InstanceUnitName, taken.Database);
            Assert.Equal(ArtifactNames.FullBackup, taken.BackupKind);
            Assert.Equal(ArtifactNames.LogBackup, Assert.Single(firstLog.Results).BackupKind);
            Assert.Equal(ArtifactNames.LogBackup, Assert.Single(secondLog.Results).BackupKind);

            var catalog = Services.GetRequiredService<IBackupCatalog>();
            var entries = await catalog.ListAsync(new CatalogQuery { SourceId = server.Id, Unit = ArtifactNames.InstanceUnitName, UnitKind = ArtifactNames.InstanceUnit }, Token);
            var unit = Core.Chains.ChainEntry.Group(entries);
            var engine = Services.GetRequiredService<IDatabaseEngineRegistry>().Resolve(server);
            var status = Core.Chains.ChainPlanner.Status(ArtifactNames.InstanceUnitName, unit, engine.Chain, [], ["vault"]);
            Assert.True(status.Intact, string.Join(", ", status.Breaks.Select(b => b.Code)));
            Assert.Contains(database, engine.Chain!.DatabasesIn(Core.Chains.ChainArtifact.From(unit.Single(e => e.Kind == BackupKind.Full).Artifact))!);
            var plan = Core.Chains.ChainPlanner.Plan(unit, engine.Chain, point)!;
            Assert.True(plan.StopsAtPoint);
            Assert.Equal(BackupKind.Full, plan.Steps[0].Kind);
            Assert.All(plan.Steps.Skip(1), s => Assert.Equal(BackupKind.Log, s.Kind));

            var restore = Services.GetRequiredService<IRestoreService>();
            var folder = Path.Combine(fixture.StagingDirectory, "plan-" + suffix);
            var steps = new List<Core.Chains.ChainRestoreStep>();
            try
            {
                foreach (var (step, index) in plan.Steps.Select((s, i) => (s, i)))
                {
                    var output = Path.Combine(folder, index + "_" + step.Artifact.Parts[0].Name);
                    await restore.RestoreAsync(
                        new RestoreRequest { SourceServer = server, ArtifactId = step.Artifact.ArtifactId, PreferredTargetId = step.TargetId, OutputPath = output, Verify = false },
                        cancellationToken: Token);
                    steps.Add(new Core.Chains.ChainRestoreStep(output, Core.Chains.ChainArtifact.From(step.Artifact)));
                }

                await engine.Restore!.RestoreAsync(
                    new EngineRestoreRequest
                    {
                        Server = server,
                        Staging = new StagingPathMap(fixture.StagingDirectory),
                        Steps = steps,
                        Database = atPoint,
                        SourceDatabase = database,
                        StopAtUtc = plan.PointUtc,
                    },
                    cancellationToken: Token);
            }
            finally
            {
                Directory.Delete(folder, recursive: true);
            }

            Assert.Equal(2L, await fixture.ScalarAsync<long>("SELECT count(*) FROM t", atPoint));
            Assert.Equal(2, await fixture.ScalarAsync<int>("SELECT max(id) FROM t", atPoint));
        }
        finally
        {
            await fixture.DropDatabaseIfExistsAsync(atPoint);
            await fixture.DropDatabaseIfExistsAsync(database);
            await fixture.ExecuteAsync($"SELECT pg_drop_replication_slot(slot_name) FROM pg_replication_slots WHERE slot_name = '{slot}'");
        }
    }

    [Fact]
    public async Task TheOrchestratorBacksUpEncryptsRebuildsTheCatalogAndRestoresIntoANewDatabase()
    {
        fixture.RequireTools();
        var server = fixture.AdminProfile(SeededPostgreSqlFixture.WeirdDatabase);
        var restored = "laganor_e2e_" + Guid.NewGuid().ToString("N")[..6];

        var report = await Services.GetRequiredService<IBackupOrchestrator>().RunAsync(server, cancellationToken: Token);

        Assert.False(report.AnyFailed, report.FailureDetail ?? string.Join("; ", report.Results.Select(r => $"{r.Database}: {r.ErrorCode} {r.ErrorDetail}")));
        Assert.Equal([ArtifactNames.GlobalsUnitName, SeededPostgreSqlFixture.WeirdDatabase], report.Results.Select(r => r.Database));
        Assert.Empty(fixture.StagingFiles());
        foreach (var copy in report.Results.SelectMany(r => r.Copies))
        {
            var data = await File.ReadAllBytesAsync(Path.Combine(TargetRoot, copy.DataObjectKey!), Token);
            Assert.Equal("LGNR"u8.ToArray(), data[..4]);
            Assert.EndsWith(ArtifactKeys.EncryptedManifestName, copy.ManifestKey, StringComparison.Ordinal);
            Assert.True(File.Exists(Path.Combine(TargetRoot, copy.ManifestKey!)));
        }

        var catalog = Services.GetRequiredService<IBackupCatalog>();
        var before = await ArtifactsAsync(catalog);
        WipeCatalog();
        var rebuild = await Services.GetRequiredService<ICatalogMaintenance>().RebuildAsync("vault", cancellationToken: Token);
        var after = await ArtifactsAsync(catalog);

        Assert.Empty(rebuild.Problems);
        Assert.Equal(2, rebuild.CopiesCommitted);
        Assert.All(before.Zip(after), pair => Assert.True(pair.First.Equivalent(pair.Second), $"{pair.First} != {pair.Second}"));
        var globals = Assert.Single(after, a => a.Unit == ArtifactNames.GlobalsUnitName);
        var database = Assert.Single(after, a => a.Unit == SeededPostgreSqlFixture.WeirdDatabase);
        Assert.Equal(ArtifactNames.GlobalsUnit, globals.UnitKind);
        Assert.Equal(ArtifactNames.DatabaseUnit, database.UnitKind);
        Assert.Equal(PostgreSqlEngine.EngineId, database.EngineId);
        var metadata = JsonNode.Parse(database.EngineMetadata)!;
        Assert.Equal(PostgreSqlMetadataKeys.CustomFormat, (string?)metadata[PostgreSqlMetadataKeys.Format]);
        Assert.Contains("citext", (string?)metadata[PostgreSqlMetadataKeys.Extensions], StringComparison.Ordinal);

        var restore = Services.GetRequiredService<IRestoreService>();
        try
        {
            var result = await restore.RestoreAsync(
                new RestoreRequest { SourceServer = server, ArtifactId = database.ArtifactId, RestoreTarget = server, NewDatabaseName = restored },
                cancellationToken: Token);
            var globalsCheck = await restore.RestoreAsync(
                new RestoreRequest { SourceServer = server, ArtifactId = globals.ArtifactId },
                cancellationToken: Token);
            var globalsAsDatabase = await Assert.ThrowsAsync<RestoreException>(() => restore.RestoreAsync(
                new RestoreRequest { SourceServer = server, ArtifactId = globals.ArtifactId, RestoreTarget = server, NewDatabaseName = "never" },
                cancellationToken: Token));
            var globalsRestore = await Services.GetRequiredService<IPostgreSqlBackup>().RestoreGlobalsAsync(
                new StagedArtifact(server, new StagingPathMap(fixture.StagingDirectory), globalsCheck.BackupPath),
                cancellationToken: Token);

            Assert.Equal(VerificationOutcome.Passed, result.Verification);
            Assert.Equal(restored, result.RestoredDatabase);
            Assert.Equal(await fixture.SnapshotAsync(SeededPostgreSqlFixture.WeirdDatabase), await fixture.SnapshotAsync(restored));
            Assert.Equal(VerificationOutcome.Passed, globalsCheck.Verification);
            Assert.Equal(PostgreSqlErrorCodes.GlobalsNotADatabase, globalsAsDatabase.Failure);
            Assert.Equal(globalsRestore.ErrorCount, globalsRestore.AlreadyExisted);
            File.Delete(result.BackupPath);
            File.Delete(globalsCheck.BackupPath);
        }
        finally
        {
            await fixture.DropDatabaseIfExistsAsync(restored);
            foreach (var file in fixture.StagingFiles())
            {
                File.Delete(file);
            }
        }
    }

    [Fact]
    public async Task ADatabaseNamedLikeTheGlobalsUnitIsKeptApartFromTheGlobals()
    {
        fixture.RequireTools();
        var name = ArtifactNames.GlobalsUnitName;
        var restored = "laganor_named_" + Guid.NewGuid().ToString("N")[..6];
        await fixture.DropDatabaseIfExistsAsync(name);
        await fixture.ExecuteAsync($"CREATE DATABASE {PostgreSqlStatements.QuoteIdentifier(name)}");
        await fixture.ExecuteAsync("CREATE TABLE marker (id int PRIMARY KEY, v text); INSERT INTO marker VALUES (1, 'named');", name);
        var server = fixture.AdminProfile(name);
        try
        {
            var report = await Services.GetRequiredService<IBackupOrchestrator>().RunAsync(server, cancellationToken: Token);

            Assert.False(report.AnyFailed, report.FailureDetail ?? string.Join("; ", report.Results.Select(r => $"{r.Database}: {r.ErrorCode} {r.ErrorDetail}")));
            Assert.Equal([name, name], report.Results.Select(r => r.Database));
            var artifacts = (await ArtifactsAsync(Services.GetRequiredService<IBackupCatalog>())).Where(a => a.Unit == name).ToList();
            Assert.Equal([ArtifactNames.DatabaseUnit, ArtifactNames.GlobalsUnit], artifacts.Select(a => a.UnitKind).Order(StringComparer.Ordinal));
            var database = artifacts.Single(a => a.UnitKind == ArtifactNames.DatabaseUnit);
            var globals = artifacts.Single(a => a.UnitKind == ArtifactNames.GlobalsUnit);

            var restore = Services.GetRequiredService<IRestoreService>();
            var result = await restore.RestoreAsync(
                new RestoreRequest { SourceServer = server, ArtifactId = database.ArtifactId, RestoreTarget = server, NewDatabaseName = restored },
                cancellationToken: Token);
            var globalsAsDatabase = await Assert.ThrowsAsync<RestoreException>(() => restore.RestoreAsync(
                new RestoreRequest { SourceServer = server, ArtifactId = globals.ArtifactId, RestoreTarget = server, NewDatabaseName = "never" },
                cancellationToken: Token));

            Assert.Equal(restored, result.RestoredDatabase);
            Assert.Equal("named", await fixture.ScalarAsync<string>("SELECT v FROM marker WHERE id = 1", restored));
            Assert.Equal(PostgreSqlErrorCodes.GlobalsNotADatabase, globalsAsDatabase.Failure);
            File.Delete(result.BackupPath);
        }
        finally
        {
            await fixture.DropDatabaseIfExistsAsync(restored);
            await fixture.DropDatabaseIfExistsAsync(name);
            foreach (var file in fixture.StagingFiles())
            {
                File.Delete(file);
            }
        }
    }

    private static async Task<List<CatalogArtifact>> ArtifactsAsync(IBackupCatalog catalog)
        => [.. (await catalog.ListAsync(new CatalogQuery(), Token)).Select(e => e.Artifact).DistinctBy(a => a.ArtifactId).OrderBy(a => a.ArtifactId, StringComparer.Ordinal)];

    private void WipeCatalog()
    {
        using var connection = new SqliteConnection($"Data Source={Services.GetRequiredService<AppPaths>().DatabasePath};Pooling=False");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM catalog_copies; DELETE FROM catalog_artifacts;";
        command.ExecuteNonQuery();
    }

    private sealed class SilentNotifier : IBackupNotifier
    {
        public Task NotifyAsync(BackupRunReport report, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }
}
