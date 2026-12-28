using System.Text;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Configurations;
using DotNet.Testcontainers.Containers;
using Laganor.Core.Backup;
using Laganor.Core.Chains;
using Laganor.Core.Configuration;
using Laganor.Core.Engines;
using Laganor.Core.Preflight;
using Laganor.Core.Restore;
using Laganor.Core.Secrets;
using Laganor.Core.Staging;
using Laganor.Shares.Smb;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Laganor.Engines.SqlServer.IntegrationTests;

[Collection(SqlServerTestGroup.Name)]
[Trait("Category", "Integration")]
public sealed class ShareStagingTests(SqlServerFixture fixture) : IAsyncLifetime
{
    private const string SecretName = "staging-share-it";
    private const string ShareUser = "laganor";
    private const string Folder = "share-it";
    private readonly string _password = "Pw-" + Guid.NewGuid().ToString("N");
    private readonly MemorySecrets _secrets = new();
    private IContainer? _samba;
    private StagingShares _shares = null!;
    private StagingShareSettings _share = null!;
    private string _spool = "";

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private string ShareDirectory => Path.Combine(fixture.AgentStagingDirectory, Folder);

    public async ValueTask InitializeAsync()
    {
        TestcontainersSettings.ResourceReaperEnabled = false;
        var image = new ImageFromDockerfileBuilder()
            .WithDockerfileDirectory(Path.Combine(AppContext.BaseDirectory, "Samba"))
            .WithDockerfile("Dockerfile")
            .WithName("laganor-it-samba:local")
            .WithCleanUp(false)
            .Build();
        await image.CreateAsync().ConfigureAwait(true);
        _samba = new ContainerBuilder(image)
            .WithName("laganor-it-samba-" + Guid.NewGuid().ToString("N")[..8])
            .WithLabel(SqlServerFixture.ContainerLabel, "samba")
            .WithEnvironment("SMB_USER", ShareUser)
            .WithEnvironment("SMB_PASSWORD", _password)
            .WithEnvironment("SMB_FORCE_USER", "root")
            .WithBindMount(fixture.AgentStagingDirectory, "/share")
            .WithPortBinding(445, assignRandomHostPort: true)
            .WithWaitStrategy(Wait.ForUnixContainer().UntilInternalTcpPortIsAvailable(445))
            .Build();
        await _samba.StartAsync().ConfigureAwait(true);
        _secrets.SetString(SecretName, _password);
        _shares = new StagingShares([new SmbStagingShareConnector(TimeProvider.System)], TimeProvider.System, _secrets);
        _share = new StagingShareSettings
        {
            Host = _samba.Hostname,
            Port = _samba.GetMappedPublicPort(445),
            Share = "staging",
            ServerRoot = SqlServerFixture.SqlServerStagingDirectory,
            UserName = ShareUser,
            PasswordSecretName = SecretName,
            RequireEncryption = true,
        };
        _spool = Path.Combine(fixture.RootDirectory, "spool-" + Guid.NewGuid().ToString("N")[..8]);
    }

    public async ValueTask DisposeAsync()
    {
        if (_samba is not null)
        {
            await _samba.DisposeAsync().ConfigureAwait(true);
        }
    }

    [Fact]
    public async Task ABackupComesOverTheShareAndARestoreGoesBackWithoutAMount()
    {
        var server = Profile();
        var map = new LaganorOptions().StagingMapFor(server, fixture.Paths);
        var service = new SqlServerBackupService(fixture.Connections, NullLogger<SqlServerBackupService>.Instance, _shares);
        var fileName = BackupFileName.Create(SqlServerFixture.SmallDatabase, DateTimeOffset.UnixEpoch.AddSeconds(Random.Shared.Next()), SqlServerEngine.BackupExtension);
        long fetched = 0;

        var artifact = await service.BackupAsync(
            new BackupRequest
            {
                Server = server,
                Database = SqlServerFixture.SmallDatabase,
                Method = SqlServerEngine.SqlServerCapabilities.BackupMethods[0],
                Staging = map,
                FileName = fileName,
                Compression = true,
                BytesWritten = new SynchronousProgress<long>(bytes => fetched = bytes),
            },
            null,
            Token).ConfigureAwait(true);

        Assert.Equal(Path.Combine(_spool, fileName), artifact.Path);
        Assert.Equal(new FileInfo(artifact.Path).Length, fetched);
        Assert.True(File.Exists(Path.Combine(ShareDirectory, fileName)));

        var staged = new StagedArtifact(server, map, artifact.Path);
        await service.VerifyAsync(staged, Token).ConfigureAwait(true);
        await service.ReleaseAsync(staged, Token).ConfigureAwait(true);
        Assert.False(File.Exists(Path.Combine(ShareDirectory, fileName)));

        var restoreFolder = Path.Combine(_spool, "restore", "run-1");
        Directory.CreateDirectory(restoreFolder);
        var restorePath = Path.Combine(restoreFolder, fileName);
        File.Move(artifact.Path, restorePath);
        var restored = "LaganorShare" + Guid.NewGuid().ToString("N")[..8];
        try
        {
            await service.RestoreAsNewDatabaseAsync(new StagedArtifact(server, map, restorePath), restored, null, Token).ConfigureAwait(true);
            Assert.Equal(SqlServerFixture.KnownRowName, await fixture.ScalarAsync("SELECT Name FROM dbo.Items WHERE Id = 42;", restored, Token).ConfigureAwait(true));
            Assert.False(File.Exists(Path.Combine(ShareDirectory, "restore", "run-1", fileName)));
        }
        finally
        {
            await fixture.DropDatabaseIfExistsAsync(restored).ConfigureAwait(true);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ARestoreRemovesItsFolderFromTheShareUnlessItHoldsSomethingElse(bool foreignFile)
    {
        var server = Profile();
        var map = new LaganorOptions().StagingMapFor(server, fixture.Paths);
        var service = new SqlServerBackupService(fixture.Connections, NullLogger<SqlServerBackupService>.Instance, _shares);
        var fileName = BackupFileName.Create(SqlServerFixture.SmallDatabase, DateTimeOffset.UnixEpoch.AddSeconds(Random.Shared.Next()), SqlServerEngine.BackupExtension);
        var artifact = await service.BackupAsync(
            new BackupRequest
            {
                Server = server,
                Database = SqlServerFixture.SmallDatabase,
                Method = SqlServerEngine.SqlServerCapabilities.BackupMethods[0],
                Staging = map,
                FileName = fileName,
            },
            null,
            Token).ConfigureAwait(true);
        await service.ReleaseAsync(new StagedArtifact(server, map, artifact.Path), Token).ConfigureAwait(true);
        var run = "run-" + Guid.NewGuid().ToString("N")[..8];
        var restorePath = Path.Combine(_spool, "restore", run, fileName);
        Directory.CreateDirectory(Path.GetDirectoryName(restorePath)!);
        File.Move(artifact.Path, restorePath);
        var shareRun = Path.Combine(ShareDirectory, "restore", run);
        if (foreignFile)
        {
            Directory.CreateDirectory(shareRun);
            await File.WriteAllTextAsync(Path.Combine(shareRun, "keep.txt"), "keep", Token).ConfigureAwait(true);
        }

        var restored = "LaganorShare" + Guid.NewGuid().ToString("N")[..8];
        try
        {
            await new SqlServerRestore(fixture.Connections, NullLogger<SqlServerRestore>.Instance, _shares).RestoreAsync(
                new EngineRestoreRequest
                {
                    Server = server,
                    Staging = map,
                    Steps = [new ChainRestoreStep(restorePath, new ChainArtifact("full", BackupKind.Full, true, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, artifact.Metadata))],
                    Database = restored,
                },
                cancellationToken: Token).ConfigureAwait(true);

            Assert.Equal(SqlServerFixture.KnownRowName, await fixture.ScalarAsync("SELECT Name FROM dbo.Items WHERE Id = 42;", restored, Token).ConfigureAwait(true));
            Assert.Equal(foreignFile, Directory.Exists(shareRun));
            Assert.Equal(foreignFile ? ["keep.txt"] : [], Directory.Exists(shareRun) ? Directory.GetFiles(shareRun).Select(f => Path.GetFileName(f)) : []);
            Assert.True(Directory.Exists(Path.Combine(ShareDirectory, "restore")));
        }
        finally
        {
            await fixture.DropDatabaseIfExistsAsync(restored).ConfigureAwait(true);
        }
    }

    [Fact]
    public async Task ALogBackupThatCannotBeFetchedStaysOnTheShare()
    {
        var database = "LaganorShareLog" + Guid.NewGuid().ToString("N")[..8];
        await fixture.ExecuteAsync($"CREATE DATABASE [{database}]; ALTER DATABASE [{database}] SET RECOVERY FULL;", cancellationToken: Token).ConfigureAwait(true);
        try
        {
            var server = Profile();
            var map = new LaganorOptions().StagingMapFor(server, fixture.Paths);
            BackupArtifact? known = null;
            BackupRequest Request(BackupKind kind, string extension) => new()
            {
                Server = server,
                Database = database,
                Method = new BackupMethod(kind, BackupUnit.Database, extension),
                Staging = map,
                FileName = BackupFileName.Create(database, DateTimeOffset.UnixEpoch, extension),
                CopyOnly = false,
                Taken = artifact =>
                {
                    known = artifact;
                    return Task.CompletedTask;
                },
            };
            await new SqlServerBackupService(fixture.Connections, NullLogger<SqlServerBackupService>.Instance, _shares)
                .BackupAsync(Request(BackupKind.Full, SqlServerEngine.BackupExtension), null, Token).ConfigureAwait(true);
            var refusing = new StagingShares([new RefusesTheFetch(new SmbStagingShareConnector(TimeProvider.System))], TimeProvider.System, _secrets);
            var log = Request(BackupKind.Log, SqlServerEngine.LogBackupExtension);

            var failure = await Assert.ThrowsAsync<EngineOperationException>(() => new SqlServerBackupService(fixture.Connections, NullLogger<SqlServerBackupService>.Instance, refusing)
                .BackupAsync(log, null, Token)).ConfigureAwait(true);

            Assert.Equal(StagingShareCodes.AccessDenied, failure.Code);
            Assert.True(File.Exists(Path.Combine(ShareDirectory, log.FileName)));
            Assert.False(File.Exists(log.AgentPath));
            Assert.True(known!.OnServer);
            Assert.True(known.Metadata.ContainsKey(SqlServerChainMetadata.LastLsn));

            var service = new SqlServerBackupService(fixture.Connections, NullLogger<SqlServerBackupService>.Instance, _shares);
            var collected = await service.CollectAsync(log, known, Token).ConfigureAwait(true);

            Assert.False(collected!.OnServer);
            Assert.Equal(new FileInfo(Path.Combine(ShareDirectory, log.FileName)).Length, new FileInfo(log.AgentPath).Length);
            var staged = new StagedArtifact(server, map, collected.Path);
            await service.VerifyAsync(staged, Token).ConfigureAwait(true);
            await service.ReleaseAsync(staged, Token).ConfigureAwait(true);
            Assert.False(File.Exists(Path.Combine(ShareDirectory, log.FileName)));
        }
        finally
        {
            await fixture.DropDatabaseIfExistsAsync(database).ConfigureAwait(true);
        }
    }

    [Fact]
    public async Task ThePreflightSignsInToTheShareAndReadsTheFileSqlServerWrote()
    {
        var report = await Preflight().RunAsync(Profile(), cancellationToken: Token).ConfigureAwait(true);

        var share = Assert.Single(report.Checks, c => c.Kind == PreflightCheckKinds.StagingShare);
        Assert.Equal(CheckStatus.Ok, share.Status);
        Assert.Equal(PreflightFindings.ShareReady, share.Finding);
        Assert.Equal("3.1.1", share.Arguments![PreflightArguments.ShareDialect]);
        Assert.Contains(report.Checks, c => c.Kind == PreflightCheckKinds.ServerWriteAccess && c.Status == CheckStatus.Ok);
        Assert.Contains(report.Checks, c => c.Kind == PreflightCheckKinds.ServerFileReadable && c.Status == CheckStatus.Ok);
        Assert.Empty(Directory.EnumerateFiles(ShareDirectory, SqlServerPreflight.ProbeFilePrefix + "*"));
    }

    [Fact]
    public async Task AWrongSharePasswordIsASignInFailureInThePreflight()
    {
        _secrets.SetString("staging-share-wrong", "wrong");
        var server = Profile();
        server.StagingShare = _share with { PasswordSecretName = "staging-share-wrong" };

        var report = await Preflight().RunAsync(server, cancellationToken: Token).ConfigureAwait(true);

        var share = Assert.Single(report.Checks, c => c.Kind == PreflightCheckKinds.StagingShare);
        Assert.Equal(CheckStatus.Error, share.Status);
        Assert.Equal(StagingShareCodes.SignInFailed, share.Finding);
        Assert.Contains(report.Checks, c => c.Kind == PreflightCheckKinds.ServerWriteAccess && c.Status == CheckStatus.Skipped);
    }

    private SqlServerPreflight Preflight()
        => new(
            SqlServerFixture.Monitor(new LaganorOptions()),
            fixture.Catalog(),
            new SqlServerBackupService(fixture.Connections, NullLogger<SqlServerBackupService>.Instance, _shares),
            fixture.Paths,
            null,
            _shares);

    private ServerProfile Profile()
    {
        var server = fixture.AdminProfile();
        server.StagingDirectory = _spool;
        server.ServerStagingDirectory = SqlServerFixture.SqlServerStagingDirectory + "/" + Folder;
        server.StagingShare = _share;
        return server;
    }

    private sealed class SynchronousProgress<T>(Action<T> report) : IProgress<T>
    {
        public void Report(T value) => report(value);
    }

    private sealed class RefusesTheFetch(SmbStagingShareConnector inner) : IStagingShareConnector
    {
        private int _connections;

        public Task<IStagingShareSession> ConnectAsync(StagingShareEndpoint endpoint, CancellationToken cancellationToken = default)
            => Interlocked.Increment(ref _connections) == 1
                ? inner.ConnectAsync(endpoint, cancellationToken)
                : throw new StagingShareException(StagingShareCodes.AccessDenied, "refused");
    }

    private sealed class MemorySecrets : ISecretStore
    {
        private readonly Dictionary<string, byte[]> _values = new(StringComparer.Ordinal);

        public byte[]? GetBytes(string name) => _values.TryGetValue(name, out var value) ? [.. value] : null;

        public void SetBytes(string name, byte[] value) => _values[name] = [.. value];

        public string? GetString(string name) => GetBytes(name) is { } bytes ? Encoding.UTF8.GetString(bytes) : null;

        public void SetString(string name, string value) => SetBytes(name, Encoding.UTF8.GetBytes(value));

        public bool Exists(string name) => _values.ContainsKey(name);

        public void Delete(string name) => _values.Remove(name);

        public void Update(string name, SecretTransform transform) => throw new NotSupportedException();

        public void Move(string sourceName, string targetName) => throw new NotSupportedException();

        public IReadOnlyList<string> Names() => [.. _values.Keys];
    }
}
