using System.Collections.Concurrent;
using System.Text;
using System.Text.Json.Nodes;
using Laganor.Core;
using Laganor.Core.Backup;
using Laganor.Core.Catalog;
using Laganor.Core.Chains;
using Laganor.Core.Configuration;
using Laganor.Core.Crypto;
using Laganor.Core.Engines;
using Laganor.Core.Jobs;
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

namespace Laganor.Engines.SqlServer.IntegrationTests;

[Collection(SqlServerTestGroup.Name)]
[Trait("Category", "Integration")]
public sealed class JobChainEndToEndTests(SqlServerFixture fixture) : IAsyncLifetime
{
    private readonly string _root = Path.Combine(fixture.RootDirectory, "jobs-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly string _database = "LaganorJobs_" + Guid.NewGuid().ToString("N")[..8];
    private readonly List<string> _restored = [];
    private ServiceProvider? _provider;

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private ServiceProvider Services => _provider ?? throw new InvalidOperationException("Not initialised.");

    public async ValueTask InitializeAsync()
    {
        Directory.CreateDirectory(Path.Combine(_root, "target"));
        var quoted = SqlStatements.QuoteIdentifier(_database);
        await fixture.ExecuteAsync($"CREATE DATABASE {quoted}; ALTER DATABASE {quoted} SET RECOVERY FULL;");
        await fixture.ExecuteAsync("CREATE TABLE dbo.Items (Id int NOT NULL PRIMARY KEY);", _database);
        var secrets = new MemorySecrets();
        secrets.SetString(SqlServerFixture.AdminSecretName, fixture.AdminPassword);
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(new AppPaths(Path.Combine(_root, "home")));
        services.AddSingleton<ISecretStore>(secrets);
        services.AddSingleton<IBackupNotifier, SilentNotifier>();
        services.AddLaganorCore();
        services.AddLaganorPlatform();
        services.AddLaganorPersistence();
        services.AddLaganorSqlServerEngine();
        services.AddLaganorFileSystemStorage();
        _provider = services.BuildServiceProvider();
        await Services.GetRequiredService<IDatabaseInitializer>().InitializeAsync(Token);
        Services.GetRequiredService<IKeyring>().CreateFirstKey();
        await Services.GetRequiredService<IStorageTargetRepository>().CreateAsync(
            new StorageTarget
            {
                Id = "nas",
                Name = "NAS",
                Kind = FileSystemStorageProvider.ProviderKind,
                Settings = new JsonObject { [FileSystemStorageProvider.RootSetting] = Path.Combine(_root, "target") },
            },
            cancellationToken: Token);
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var database in _restored.Append(_database))
        {
            await fixture.DropDatabaseIfExistsAsync(database);
        }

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

    private async Task InsertAsync(int id) => await fixture.ExecuteAsync($"INSERT dbo.Items (Id) VALUES ({id});", _database, Token);

    [Fact]
    public async Task JobsBuildAChainInTheCatalogThatRestoresThroughThePlan()
    {
        var server = fixture.AdminProfile(_database);
        var full = new BackupJob { Id = "nightly", Name = "Nightly", Kind = BackupKind.Full, Rules = new JobRules { CopyOnly = false } };
        var differential = new BackupJob { Id = "six-hourly", Name = "Six-hourly", Kind = BackupKind.Differential };
        var log = new BackupJob { Id = "logs", Name = "Logs", Kind = BackupKind.Log, Scope = new JobScope { Mode = JobScopeMode.Eligible } };
        server.Jobs = [full, differential, log];
        var orchestrator = Services.GetRequiredService<IBackupOrchestrator>();
        var catalog = Services.GetRequiredService<IBackupCatalog>();

        await InsertAsync(1);
        var firstLog = await orchestrator.RunAsync(new BackupRunRequest { Server = server, Job = log }, cancellationToken: Token);
        await InsertAsync(2);
        var differentialRun = await orchestrator.RunAsync(new BackupRunRequest { Server = server, Job = differential }, cancellationToken: Token);
        await InsertAsync(3);
        var secondLog = await orchestrator.RunAsync(new BackupRunRequest { Server = server, Job = log }, cancellationToken: Token);
        await InsertAsync(4);
        var thirdLog = await orchestrator.RunAsync(new BackupRunRequest { Server = server, Job = log }, cancellationToken: Token);

        foreach (var report in new[] { firstLog, differentialRun, secondLog, thirdLog })
        {
            Assert.False(report.AnyFailed, report.FailureDetail ?? string.Join("; ", report.Results.Select(r => r.ErrorDetail)));
        }

        var promoted = Assert.Single(firstLog.Results);
        Assert.Equal(ArtifactNames.FullBackup, promoted.BackupKind);
        Assert.Equal(SqlServerChainCodes.LogChainNotStarted, promoted.ChainCode);
        Assert.Equal(ArtifactNames.DifferentialBackup, Assert.Single(differentialRun.Results).BackupKind);
        Assert.Equal(ArtifactNames.LogBackup, Assert.Single(thirdLog.Results).BackupKind);

        var entries = await catalog.ListAsync(new CatalogQuery { SourceId = server.Id, Unit = _database }, Token);
        var unit = ChainEntry.Group(entries);
        var engine = Services.GetRequiredService<IDatabaseEngineRegistry>().Resolve(server);
        var status = ChainPlanner.Status(_database, unit, engine.Chain, [], ["nas"]);
        Assert.True(status.Intact, string.Join(", ", status.Breaks.Select(b => b.Code)));
        Assert.Equal(promoted.ArtifactId, status.Base!.ArtifactId);
        var plan = ChainPlanner.Plan(unit, engine.Chain)!;
        Assert.Equal([BackupKind.Full, BackupKind.Differential, BackupKind.Log, BackupKind.Log], plan.Steps.Select(s => s.Kind));
        var differentialArtifact = unit.Single(e => e.Kind == BackupKind.Differential).Artifact;
        Assert.Equal(promoted.ArtifactId, differentialArtifact.ParentArtifactId);

        Assert.Equal(4, await RestoredRowsAsync(server, plan));
    }

    [Fact]
    public async Task ALogTakenWhileTheTargetIsDownIsUploadedLaterAndItsChangesCanBeRestored()
    {
        var server = fixture.AdminProfile(_database);
        var full = new BackupJob { Id = "nightly", Name = "Nightly", Kind = BackupKind.Full, Rules = new JobRules { CopyOnly = false } };
        var log = new BackupJob { Id = "logs", Name = "Logs", Kind = BackupKind.Log };
        server.Jobs = [full, log];
        var orchestrator = Services.GetRequiredService<IBackupOrchestrator>();
        var catalog = Services.GetRequiredService<IBackupCatalog>();
        var target = Path.Combine(_root, "target");

        await InsertAsync(1);
        var first = await orchestrator.RunAsync(new BackupRunRequest { Server = server, Job = full }, cancellationToken: Token);
        Assert.False(first.AnyFailed, first.FailureDetail);
        await InsertAsync(2);
        Directory.Move(target, target + "-away");
        await File.WriteAllTextAsync(target, "down", Token);
        var failed = Assert.Single((await orchestrator.RunAsync(new BackupRunRequest { Server = server, Job = log }, cancellationToken: Token)).Results);
        Assert.Equal((BackupStatus.Failed, ArtifactNames.LogBackup), (failed.Status, failed.BackupKind));
        Assert.True(File.Exists(failed.BackupPath));

        File.Delete(target);
        Directory.Move(target + "-away", target);
        await InsertAsync(3);
        var next = Assert.Single((await orchestrator.RunAsync(new BackupRunRequest { Server = server, Job = log }, cancellationToken: Token)).Results);

        Assert.Equal((BackupStatus.Success, ArtifactNames.LogBackup, (string?)null), (next.Status, next.BackupKind, next.ChainCode));
        Assert.False(File.Exists(failed.BackupPath));
        var entries = await catalog.ListAsync(new CatalogQuery { SourceId = server.Id, Unit = _database, States = [CopyState.Committed] }, Token);
        var engine = Services.GetRequiredService<IDatabaseEngineRegistry>().Resolve(server);
        var plan = ChainPlanner.Plan(ChainEntry.Group(entries), engine.Chain)!;
        Assert.Equal([BackupKind.Full, BackupKind.Log, BackupKind.Log], plan.Steps.Select(s => s.Kind));
        Assert.Equal(failed.ArtifactId, plan.Steps[1].Artifact.ArtifactId);
        Assert.Equal(3, await RestoredRowsAsync(server, plan));
    }

    [Fact]
    public async Task ALogThatSqlServerWroteWhereLaganorCannotSeeItIsFinishedByTheNextRun()
    {
        var server = fixture.AdminProfile(_database);
        var full = new BackupJob { Id = "nightly", Name = "Nightly", Kind = BackupKind.Full, Rules = new JobRules { CopyOnly = false } };
        var log = new BackupJob { Id = "logs", Name = "Logs", Kind = BackupKind.Log };
        server.Jobs = [full, log];
        var orchestrator = Services.GetRequiredService<IBackupOrchestrator>();
        var elsewhere = Directory.CreateDirectory(Path.Combine(fixture.AgentStagingDirectory, "elsewhere-" + _database));
        try
        {
            await InsertAsync(1);
            var first = await orchestrator.RunAsync(new BackupRunRequest { Server = server, Job = full }, cancellationToken: Token);
            Assert.False(first.AnyFailed, first.FailureDetail);
            await InsertAsync(2);
            server.ServerStagingDirectory = SqlServerFixture.SqlServerStagingDirectory + "/" + elsewhere.Name;
            var failed = Assert.Single((await orchestrator.RunAsync(new BackupRunRequest { Server = server, Job = log }, cancellationToken: Token)).Results);
            Assert.Equal((BackupStatus.Failed, EngineErrorCodes.StagingFileNotVisible), (failed.Status, failed.ErrorCode));

            var written = Assert.Single(elsewhere.GetFiles());
            written.MoveTo(Path.Combine(fixture.AgentStagingDirectory, written.Name));
            server.ServerStagingDirectory = SqlServerFixture.SqlServerStagingDirectory;
            await InsertAsync(3);
            var next = Assert.Single((await orchestrator.RunAsync(new BackupRunRequest { Server = server, Job = log }, cancellationToken: Token)).Results);

            Assert.Equal((BackupStatus.Success, ArtifactNames.LogBackup, (string?)null), (next.Status, next.BackupKind, next.ChainCode));
            Assert.DoesNotContain(PendingLogs.Read(fixture.AgentStagingDirectory), l => l.Unit == _database);
            var entries = await Services.GetRequiredService<IBackupCatalog>().ListAsync(new CatalogQuery { SourceId = server.Id, Unit = _database, States = [CopyState.Committed] }, Token);
            var plan = ChainPlanner.Plan(ChainEntry.Group(entries), Services.GetRequiredService<IDatabaseEngineRegistry>().Resolve(server).Chain)!;
            Assert.Equal([BackupKind.Full, BackupKind.Log, BackupKind.Log], plan.Steps.Select(s => s.Kind));
            Assert.Equal(3, await RestoredRowsAsync(server, plan));
        }
        finally
        {
            elsewhere.Delete(recursive: true);
        }
    }

    private async Task<int> RestoredRowsAsync(ServerProfile server, RestorePlan plan)
    {
        var engine = Services.GetRequiredService<IDatabaseEngineRegistry>().Resolve(server);
        var restore = Services.GetRequiredService<IRestoreService>();
        var folder = Path.Combine(fixture.AgentStagingDirectory, "jobs-" + Guid.NewGuid().ToString("N")[..8]);
        var steps = new List<ChainRestoreStep>();
        foreach (var (step, index) in plan.Steps.Select((s, i) => (s, i)))
        {
            var output = Path.Combine(folder, index + "_" + step.Artifact.Parts[0].Name);
            await restore.RestoreAsync(
                new RestoreRequest { SourceServer = server, ArtifactId = step.Artifact.ArtifactId, PreferredTargetId = step.TargetId, OutputPath = output, Verify = false },
                cancellationToken: Token);
            steps.Add(new ChainRestoreStep(output, ChainArtifact.From(step.Artifact)));
        }

        var restoredName = _database + "_restored";
        _restored.Add(restoredName);
        try
        {
            await engine.Chain!.RestoreChainAsync(
                new ChainRestoreRequest
                {
                    Server = server,
                    Staging = fixture.StagingMap(server),
                    Steps = steps,
                    NewDatabaseName = restoredName,
                },
                cancellationToken: Token);
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }

        return (int)(await fixture.ScalarAsync("SELECT COUNT(*) FROM dbo.Items;", restoredName, Token))!;
    }

    private sealed class SilentNotifier : IBackupNotifier
    {
        public Task NotifyAsync(BackupRunReport report, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class MemorySecrets : ISecretStore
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
}
