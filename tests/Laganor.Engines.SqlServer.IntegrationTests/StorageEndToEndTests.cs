using System.Collections.Concurrent;
using System.Text;
using System.Text.Json.Nodes;
using Laganor.Core;
using Laganor.Core.Backup;
using Laganor.Core.Catalog;
using Laganor.Core.Configuration;
using Laganor.Core.Crypto;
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
public sealed class StorageEndToEndTests(SqlServerFixture fixture) : IAsyncLifetime
{
    private readonly string _root = Path.Combine(fixture.RootDirectory, "e2e-" + Guid.NewGuid().ToString("N")[..8]);
    private ServiceProvider? _provider;

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private ServiceProvider Services => _provider ?? throw new InvalidOperationException("Not initialised.");

    private string FirstRoot => Path.Combine(_root, "first");

    private string SecondRoot => Path.Combine(_root, "second");

    public async ValueTask InitializeAsync()
    {
        Directory.CreateDirectory(FirstRoot);
        Directory.CreateDirectory(SecondRoot);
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
        var targets = Services.GetRequiredService<IStorageTargetRepository>();
        await targets.CreateAsync(Target("first", FirstRoot), cancellationToken: Token);
        await targets.CreateAsync(Target("second", SecondRoot), cancellationToken: Token);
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
    public async Task BackupToOneAndTwoTargetsRebuildTheCatalogAndRestoreFromTheSecondCopy()
    {
        var server = fixture.AdminProfile(SqlServerFixture.SmallDatabase, SqlServerFixture.OtherDatabase);
        var orchestrator = Services.GetRequiredService<IBackupOrchestrator>();
        var catalog = Services.GetRequiredService<IBackupCatalog>();
        var stagingEvents = new ConcurrentQueue<string>();
        using var watcher = Watch(fixture.AgentStagingDirectory, stagingEvents);

        server.StorageTargets = ["first"];
        var single = await orchestrator.RunAsync(server, cancellationToken: Token);
        server.StorageTargets = [];
        var both = await orchestrator.RunAsync(server, cancellationToken: Token);
        await Task.Delay(500, Token);

        Assert.False(single.AnyFailed, single.FailureDetail ?? string.Join("; ", single.Results.Select(r => r.ErrorDetail)));
        Assert.All(single.Results, r => Assert.Equal("first", Assert.Single(r.Copies).TargetId));
        Assert.False(both.AnyFailed, string.Join("; ", both.Results.Select(r => r.ErrorDetail)));
        Assert.All(both.Results, r => Assert.Equal(["first", "second"], r.Copies.Select(c => c.TargetId).Order(StringComparer.Ordinal)));
        Assert.DoesNotContain(stagingEvents, path => path.EndsWith(BackupFileName.EncryptedSuffix, StringComparison.Ordinal));
        Assert.All(both.Results.Concat(single.Results), r => Assert.False(File.Exists(r.BackupPath)));
        foreach (var result in both.Results)
        {
            foreach (var copy in result.Copies)
            {
                var root = copy.TargetId == "first" ? FirstRoot : SecondRoot;
                var data = await File.ReadAllBytesAsync(Path.Combine(root, copy.DataObjectKey!), Token);
                Assert.Equal("LGNR"u8.ToArray(), data[..4]);
                Assert.True(File.Exists(Path.Combine(root, copy.ManifestKey!)));
            }
        }

        var artifactsBefore = await SnapshotArtifactsAsync(catalog);
        var copiesBefore = await SnapshotCopiesAsync(catalog);
        Assert.Equal(4, artifactsBefore.Count);
        Assert.Equal(6, copiesBefore.Count);
        WipeCatalog();
        Assert.Empty(await SnapshotCopiesAsync(catalog));

        var maintenance = Services.GetRequiredService<ICatalogMaintenance>();
        var first = await maintenance.RebuildAsync("first", cancellationToken: Token);
        var second = await maintenance.RebuildAsync("second", cancellationToken: Token);

        Assert.Equal(4, first.CopiesCommitted);
        Assert.Equal(2, second.CopiesCommitted);
        Assert.Empty(first.Problems.Concat(second.Problems));
        var artifactsAfter = await SnapshotArtifactsAsync(catalog);
        var copiesAfter = await SnapshotCopiesAsync(catalog);
        Assert.Equal(artifactsBefore.Count, artifactsAfter.Count);
        Assert.All(artifactsBefore.Zip(artifactsAfter), pair => Assert.True(pair.First.Equivalent(pair.Second), $"{pair.First} != {pair.Second}"));
        Assert.Equal(copiesBefore.Count, copiesAfter.Count);
        Assert.All(copiesBefore.Zip(copiesAfter), pair => Assert.True(pair.First.Equivalent(pair.Second), $"{pair.First} != {pair.Second}"));

        var small = both.Results.Single(r => r.Database == SqlServerFixture.SmallDatabase);
        var other = both.Results.Single(r => r.Database == SqlServerFixture.OtherDatabase);
        File.Delete(Path.Combine(FirstRoot, small.Copies.Single(c => c.TargetId == "first").DataObjectKey!));
        await CorruptAsync(Path.Combine(FirstRoot, other.Copies.Single(c => c.TargetId == "first").DataObjectKey!));

        const string fromMissing = "LaganorSmall_FromSecond";
        const string fromCorrupted = "LaganorOther_FromSecond";
        try
        {
            var restoredSmall = await RestoreAsync(server, small.ArtifactId!, fromMissing);
            var restoredOther = await RestoreAsync(server, other.ArtifactId!, fromCorrupted);

            Assert.Equal("second", restoredSmall.UsedTargetId);
            Assert.Equal(new RestoreCopyAttempt("first", false, StorageErrorCodes.NotFound), restoredSmall.Attempts[0] with { Detail = null });
            Assert.Equal(CopyState.Missing, (await catalog.GetCopiesAsync(small.ArtifactId!, Token)).Single(c => c.TargetId == "first").State);
            Assert.True(restoredSmall.Verified);
            Assert.Equal(fromMissing, restoredSmall.RestoredDatabase);
            Assert.Equal(SqlServerFixture.KnownRowName, await fixture.ScalarAsync("SELECT Name FROM dbo.Items WHERE Id = 42;", fromMissing, Token));

            Assert.Equal("second", restoredOther.UsedTargetId);
            Assert.Equal(RestoreFailures.BackupCorrupted, restoredOther.Attempts[0].FailureCode);
            Assert.Equal(SqlServerFixture.KnownRowName, await fixture.ScalarAsync("SELECT Name FROM dbo.Items WHERE Id = 42;", fromCorrupted, Token));
            Assert.DoesNotContain(
                Directory.EnumerateFiles(fixture.AgentStagingDirectory, "*", SearchOption.AllDirectories),
                f => f.EndsWith(RestoreService.PartialSuffix, StringComparison.Ordinal) || f.EndsWith(BackupFileName.EncryptedSuffix, StringComparison.Ordinal));
        }
        finally
        {
            await fixture.DropDatabaseIfExistsAsync(fromMissing);
            await fixture.DropDatabaseIfExistsAsync(fromCorrupted);
        }
    }

    private static StorageTarget Target(string id, string root) => new()
    {
        Id = id,
        Name = id,
        Kind = FileSystemStorageProvider.ProviderKind,
        Settings = new JsonObject { [FileSystemStorageProvider.RootSetting] = root, [FileSystemStorageProvider.VerifyReadBackSetting] = id == "second" },
    };

    private static async Task CorruptAsync(string path)
    {
        var bytes = await File.ReadAllBytesAsync(path, Token);
        bytes[bytes.Length / 2] ^= 0x42;
        await File.WriteAllBytesAsync(path, bytes, Token);
    }

    private static FileSystemWatcher Watch(string directory, ConcurrentQueue<string> events)
    {
        var watcher = new FileSystemWatcher(directory) { IncludeSubdirectories = true };
        watcher.Created += (_, e) => events.Enqueue(e.FullPath);
        watcher.Renamed += (_, e) => events.Enqueue(e.FullPath);
        watcher.EnableRaisingEvents = true;
        return watcher;
    }

    private async Task<RestoreResult> RestoreAsync(ServerProfile server, string artifactId, string newName)
        => await Services.GetRequiredService<IRestoreService>().RestoreAsync(
            new RestoreRequest
            {
                SourceServer = server,
                ArtifactId = artifactId,
                PreferredTargetId = "first",
                RestoreTarget = server,
                NewDatabaseName = newName,
            },
            cancellationToken: Token);

    private static async Task<List<CatalogArtifact>> SnapshotArtifactsAsync(IBackupCatalog catalog)
        => [.. (await catalog.ListAsync(new CatalogQuery(), Token)).Select(e => e.Artifact).DistinctBy(a => a.ArtifactId).OrderBy(a => a.ArtifactId, StringComparer.Ordinal)];

    private static async Task<List<CatalogCopy>> SnapshotCopiesAsync(IBackupCatalog catalog)
        => [.. (await catalog.ListAsync(new CatalogQuery(), Token)).Select(e => e.Copy).OrderBy(c => c.ArtifactId, StringComparer.Ordinal).ThenBy(c => c.TargetId, StringComparer.Ordinal)];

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
