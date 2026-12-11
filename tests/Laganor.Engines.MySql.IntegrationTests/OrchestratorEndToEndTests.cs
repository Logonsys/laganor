using System.Globalization;
using System.Text.Json.Nodes;
using Laganor.Core;
using Laganor.Core.Backup;
using Laganor.Core.Catalog;
using Laganor.Core.Configuration;
using Laganor.Core.Crypto;
using Laganor.Core.Engines;
using Laganor.Core.Notifications;
using Laganor.Core.Restore;
using Laganor.Core.Secrets;
using Laganor.Core.Storage;
using Laganor.Persistence;
using Laganor.Persistence.Initialization;
using Laganor.Persistence.Targets;
using Laganor.Platform;
using Laganor.Storage.FileSystem;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Laganor.Engines.MySql.IntegrationTests;

[Trait("Category", "Integration")]
public abstract class OrchestratorEndToEndTests<TFixture>(TFixture fixture) : IAsyncLifetime
    where TFixture : ServerFixture
{
    private const string TargetId = "nas";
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
        services.AddSingleton(fixture.Secrets);
        services.AddSingleton<IBackupNotifier, SilentNotifier>();
        services.AddLaganorCore();
        services.AddLaganorPlatform();
        services.AddLaganorPersistence();
        services.AddLaganorMySqlEngines();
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
                Id = TargetId,
                Name = TargetId,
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

        GC.SuppressFinalize(this);
    }

    [Fact]
    public async Task BackUpEncryptedToAFileSystemTargetRebuildTheCatalogAndRestoreIntoANewSchema()
    {
        await fixture.RequireToolsAsync();
        var user = "lg_e2e_" + Guid.NewGuid().ToString("N")[..8];
        await fixture.CreateUserAsync(user, "E2e-pw1", $"SELECT ON {SampleSchema.Name}.*");
        var server = fixture.Profile(schemas: SampleSchema.Name);
        server.EngineSettings[MySqlSettings.BackupGlobalsKey] = "true";
        var restored = "lg_e2e_copy_" + Guid.NewGuid().ToString("N")[..8];
        try
        {
            var report = await Services.GetRequiredService<IBackupOrchestrator>().RunAsync(server, cancellationToken: Token);

            Assert.False(report.AnyFailed, report.FailureDetail ?? string.Join("; ", report.Results.Select(r => $"{r.Database}: {r.ErrorCode} {r.ErrorDetail}")));
            Assert.Equal([ArtifactNames.GlobalsUnitName, SampleSchema.Name], report.Results.Select(r => r.Database).Order(StringComparer.Ordinal));
            Assert.All(report.Results, r => Assert.False(File.Exists(r.BackupPath)));
            var schemaResult = report.Results.Single(r => r.Database == SampleSchema.Name);
            var accountsResult = report.Results.Single(r => r.Database == ArtifactNames.GlobalsUnitName);
            Assert.All(schemaResult.Copies, c => Assert.EndsWith(".sql.zst.enc", c.DataObjectKey!, StringComparison.Ordinal));
            foreach (var copy in report.Results.SelectMany(r => r.Copies))
            {
                var data = await File.ReadAllBytesAsync(Path.Combine(TargetRoot, copy.DataObjectKey!), Token);
                Assert.Equal("LGNR"u8.ToArray(), data[..4]);
                Assert.True(File.Exists(Path.Combine(TargetRoot, copy.ManifestKey!)));
            }

            var catalog = Services.GetRequiredService<IBackupCatalog>();
            var before = await catalog.GetArtifactAsync(schemaResult.ArtifactId!, Token);
            Assert.Equal(ArtifactNames.DatabaseUnit, before!.UnitKind);
            Assert.Equal(fixture.Flavor.EngineId, before.EngineId);
            Assert.Contains(fixture.Flavor.Key(MySqlMetadataNames.BinaryLogFile), before.EngineMetadata, StringComparison.Ordinal);
            Assert.Equal(ArtifactNames.GlobalsUnit, (await catalog.GetArtifactAsync(accountsResult.ArtifactId!, Token))!.UnitKind);

            WipeCatalog();
            var rebuild = await Services.GetRequiredService<ICatalogMaintenance>().RebuildAsync(TargetId, cancellationToken: Token);
            Assert.Equal(2, rebuild.CopiesCommitted);
            Assert.Empty(rebuild.Problems);
            Assert.True(before.Equivalent((await catalog.GetArtifactAsync(schemaResult.ArtifactId!, Token))!));

            var restore = Services.GetRequiredService<IRestoreService>();
            var result = await restore.RestoreAsync(
                new RestoreRequest { SourceServer = server, ArtifactId = schemaResult.ArtifactId!, RestoreTarget = server, NewDatabaseName = restored },
                cancellationToken: Token);
            Assert.True(result.Verified);
            Assert.Equal(restored, result.RestoredDatabase);
            Assert.Equal(TargetId, result.UsedTargetId);
            await SampleSchema.AssertEquivalentAsync(fixture, SampleSchema.Name, restored);

            await fixture.ExecuteAsync($"DROP USER {MySqlStatements.Account(user, "%")}");
            var accountsFile = Path.Combine(_root, "accounts.sql");
            var fetched = await restore.RestoreAsync(
                new RestoreRequest { SourceServer = server, ArtifactId = accountsResult.ArtifactId!, OutputPath = accountsFile },
                cancellationToken: Token);
            Assert.True(fetched.Verified);
            var engine = (MySqlFamilyEngine)Services.GetRequiredService<IDatabaseEngineRegistry>().Resolve(server);
            var accounts = await engine.MySqlBackup.RestoreAccountsAsync(
                new StagedArtifact(server, new Core.Staging.StagingPathMap(fixture.StagingDirectory), accountsFile),
                new AccountsRestoreOptions { OnlyAccounts = [$"{user}@%"] },
                Token);
            Assert.Equal([$"{user}@%"], accounts.Created);
            Assert.Contains("SELECT", (string)(await fixture.RowsAsync($"SHOW GRANTS FOR {MySqlStatements.Account(user, "%")}"))[^1][0]!, StringComparison.Ordinal);
        }
        finally
        {
            await fixture.ExecuteAsync($"DROP USER IF EXISTS {MySqlStatements.Account(user, "%")}");
            await fixture.DropSchemaAsync(restored);
        }
    }

    [Fact]
    public async Task LogJobsBuildABinaryLogChainThatRestoresThroughThePlanToTheChosenSecond()
    {
        await fixture.RequireToolsAsync();
        var schema = "lg_chain_" + Guid.NewGuid().ToString("N")[..8];
        var atPoint = schema + "_point";
        var atEnd = schema + "_end";
        await fixture.ExecuteAsync($"CREATE DATABASE {MySqlStatements.QuoteIdentifier(schema)}");
        try
        {
            await fixture.ExecuteAsync("CREATE TABLE t (id int PRIMARY KEY)", schema);
            var server = fixture.Profile(schemas: schema);
            var full = new Core.Jobs.BackupJob { Id = "nightly", Name = "Nightly", Kind = BackupKind.Full };
            var log = new Core.Jobs.BackupJob { Id = "logs", Name = "Logs", Kind = BackupKind.Log };
            server.Jobs = [full, log];
            var orchestrator = Services.GetRequiredService<IBackupOrchestrator>();

            await fixture.ExecuteAsync("INSERT INTO t VALUES (1)", schema);
            var promoted = await orchestrator.RunAsync(new BackupRunRequest { Server = server, Job = log }, cancellationToken: Token);
            await fixture.ExecuteAsync("INSERT INTO t VALUES (2)", schema);
            var before = Convert.ToInt64(await fixture.ScalarAsync("SELECT UNIX_TIMESTAMP()"), CultureInfo.InvariantCulture);
            long point;
            do
            {
                await Task.Delay(100, Token);
                point = Convert.ToInt64(await fixture.ScalarAsync("SELECT UNIX_TIMESTAMP()"), CultureInfo.InvariantCulture);
            }
            while (point <= before);
            long after;
            do
            {
                await Task.Delay(100, Token);
                after = Convert.ToInt64(await fixture.ScalarAsync("SELECT UNIX_TIMESTAMP()"), CultureInfo.InvariantCulture);
            }
            while (after <= point);
            await fixture.ExecuteAsync("INSERT INTO t VALUES (3)", schema);
            var firstLog = await orchestrator.RunAsync(new BackupRunRequest { Server = server, Job = log }, cancellationToken: Token);
            await fixture.ExecuteAsync("INSERT INTO t VALUES (4)", schema);
            var secondLog = await orchestrator.RunAsync(new BackupRunRequest { Server = server, Job = log }, cancellationToken: Token);

            foreach (var report in new[] { promoted, firstLog, secondLog })
            {
                Assert.False(report.AnyFailed, report.FailureDetail ?? string.Join("; ", report.Results.Select(r => $"{r.ErrorCode} {r.ErrorDetail}")));
            }

            Assert.Equal(ArtifactNames.FullBackup, Assert.Single(promoted.Results).BackupKind);
            Assert.Equal(ArtifactNames.LogBackup, Assert.Single(firstLog.Results).BackupKind);
            Assert.Equal(ArtifactNames.LogBackup, Assert.Single(secondLog.Results).BackupKind);

            var catalog = Services.GetRequiredService<IBackupCatalog>();
            var unit = Core.Chains.ChainEntry.Group(await catalog.ListAsync(new CatalogQuery { SourceId = server.Id, Unit = schema }, Token));
            var engine = (MySqlFamilyEngine)Services.GetRequiredService<IDatabaseEngineRegistry>().Resolve(server);
            var status = Core.Chains.ChainPlanner.Status(schema, unit, engine.Chain, [], [TargetId]);
            Assert.True(status.Intact, string.Join(", ", status.Breaks.Select(b => b.Code)));
            var latest = Core.Chains.ChainPlanner.Plan(unit, engine.Chain)!;
            var middle = Core.Chains.ChainPlanner.Plan(unit, engine.Chain, DateTimeOffset.FromUnixTimeSeconds(point))!;
            Assert.Equal([BackupKind.Full, BackupKind.Log, BackupKind.Log], latest.Steps.Select(s => s.Kind));
            Assert.True(middle.StopsAtPoint);

            await RestorePlanAsync(server, engine, middle, atPoint);
            await RestorePlanAsync(server, engine, latest, atEnd);

            var pointRows = (await fixture.RowsAsync("SELECT id FROM t ORDER BY id", atPoint)).Select(r => Convert.ToInt32(r[0], CultureInfo.InvariantCulture)).ToList();
            var endRows = (await fixture.RowsAsync("SELECT id FROM t ORDER BY id", atEnd)).Select(r => Convert.ToInt32(r[0], CultureInfo.InvariantCulture)).ToList();
            Assert.Equal([1, 2], pointRows);
            Assert.Equal([1, 2, 3, 4], endRows);
        }
        finally
        {
            await fixture.DropSchemaAsync(schema);
            await fixture.DropSchemaAsync(atPoint);
            await fixture.DropSchemaAsync(atEnd);
        }
    }

    private async Task RestorePlanAsync(Core.Configuration.ServerProfile server, MySqlFamilyEngine engine, Core.Chains.RestorePlan plan, string database)
    {
        var restore = Services.GetRequiredService<IRestoreService>();
        var folder = Path.Combine(fixture.StagingDirectory, "chain-" + Guid.NewGuid().ToString("N")[..8]);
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

            await engine.MySqlRestore.RestoreAsync(
                new EngineRestoreRequest
                {
                    Server = server,
                    Staging = new Core.Staging.StagingPathMap(fixture.StagingDirectory),
                    Steps = steps,
                    Database = database,
                    StopAtUtc = plan.StopsAtPoint ? plan.PointUtc : null,
                },
                cancellationToken: Token);
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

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

[Collection(MySqlNewestGroup.Name)]
public sealed class MySqlEndToEndTests(MySqlNewestFixture fixture) : OrchestratorEndToEndTests<MySqlNewestFixture>(fixture);

[Collection(MariaDbNewestGroup.Name)]
public sealed class MariaDbEndToEndTests(MariaDbNewestFixture fixture) : OrchestratorEndToEndTests<MariaDbNewestFixture>(fixture);
