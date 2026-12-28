using Laganor.Core.Backup;
using Laganor.Core.Catalog;
using Laganor.Core.Configuration;
using Laganor.Core.Engines;
using Laganor.Core.Storage;
using Laganor.Core.Tests.Fakes;
using Xunit;

namespace Laganor.Core.Tests.Backup;

public sealed class MultiEngineOrchestratorTests : IDisposable
{
    private static readonly DateTimeOffset _start = new(2026, 7, 1, 2, 0, 0, TimeSpan.Zero);

    private readonly StorageHarness _h = new();
    private readonly FakeEngine _serverWrites = FakeEngine.ServerWrites();
    private readonly FakeEngine _logicalDump = FakeEngine.LogicalDump();
    private readonly ServerProfile _erp;
    private readonly ServerProfile _shop;

    public MultiEngineOrchestratorTests()
    {
        _h.Time.SetUtcNow(_start);
        _h.AddTarget("primary");
        _erp = new ServerProfile
        {
            Id = "erp",
            Engine = FakeEngine.ServerWritesId,
            StagingDirectory = Path.Combine(_h.Temp.Path, "erp"),
            ServerStagingDirectory = "/srv/staging",
        };
        _shop = new ServerProfile
        {
            Id = "shop",
            Engine = FakeEngine.LogicalDumpId,
            StagingDirectory = Path.Combine(_h.Temp.Path, "shop"),
            ServerStagingDirectory = "/ignored/by/dump/engines",
        };
        _h.Options.Servers.AddRange([_erp, _shop]);
        _serverWrites.Databases.AddRange([FakeEngine.User("Sales"), FakeEngine.User("Hr")]);
        _logicalDump.Databases.AddRange([FakeEngine.User("orders"), FakeEngine.User("catalog")]);
    }

    public void Dispose() => _h.Dispose();

    private BackupOrchestrator CreateOrchestrator(params IDatabaseEngine[] engines)
        => _h.CreateOrchestrator(engines: new DatabaseEngineRegistry(engines.Length == 0 ? [_serverWrites, _logicalDump] : engines));

    private List<(string Prefix, string Name)> Uploads()
        => [.. _h.Bucket("primary").Keys
            .Where(k => !ArtifactKeys.IsManifestKey(k, out _))
            .Select(k => (k[..k.IndexOf('/', StringComparison.Ordinal)], StorageKey.NameOf(k)))];

    [Fact]
    public async Task LogicalDumpEngineRunsEndToEndWithItsOwnArtifactsAndWithoutVerification()
    {
        var progress = new RecordingProgress<BackupProgress>();

        var report = await CreateOrchestrator().RunAsync(
            _shop, progress: progress, cancellationToken: TestContext.Current.CancellationToken);

        Assert.False(report.AnyFailed);
        Assert.Equal(FakeEngine.LogicalDumpId, report.EngineId);
        Assert.Equal(["catalog", "orders"], report.Results.Select(r => r.Database));
        Assert.All(report.Results, r =>
            Assert.EndsWith("_20260701_020000Z" + r.ArtifactId![^9..] + FakeEngine.LogicalDumpExtension + BackupFileName.EncryptedSuffix, r.StorageObjectName, StringComparison.Ordinal));
        Assert.All(Uploads(), u => Assert.Equal("shop", u.Prefix));
        Assert.Empty(_logicalDump.Verified);
        Assert.Equal(0, _logicalDump.UnsupportedCalls);
        Assert.DoesNotContain(progress.Items, p => p.Phase == BackupPhase.Verifying);
        Assert.Empty(_serverWrites.Requests);
        Assert.Equal(BackupProgressCode.Completed, progress.Items[^1].Code);
    }

    [Fact]
    public async Task LogicalDumpEngineWritesItsOwnFileIntoAnUnmappedAgentStaging()
    {
        _h.Options.Encryption.Enabled = false;
        _h.Options.Backup.Compression = true;

        var report = await CreateOrchestrator().RunAsync(_shop, cancellationToken: TestContext.Current.CancellationToken);

        Assert.All(_logicalDump.Requests, request =>
        {
            Assert.False(request.Staging.IsMapped);
            Assert.Equal(_shop.StagingDirectory, request.Staging.AgentDirectory);
            Assert.Equal(BackupKind.Full, request.Method.Kind);
            Assert.Equal(BackupUnit.Database, request.Method.Unit);
            Assert.True(request.Compression);
        });
        Assert.All(report.Results, r =>
        {
            Assert.StartsWith(_shop.StagingDirectory!, r.BackupPath, StringComparison.Ordinal);
            Assert.False(File.Exists(r.BackupPath));
            Assert.EndsWith(ContentCompression.ZstdSuffix, r.Copies[0].DataObjectKey!, StringComparison.Ordinal);
            using var decompressor = new ZstdSharp.Decompressor();
            Assert.Equal(
                FakeEngine.LogicalDumpContent + r.Database,
                System.Text.Encoding.UTF8.GetString(decompressor.Unwrap(_h.Bucket("primary").Get(r.Copies[0].DataObjectKey!))));
        });
    }

    [Fact]
    public async Task UnitsWithoutAMatchingMethodAreNotBackedUp()
    {
        _logicalDump.Databases.Add(FakeEngine.Globals());

        var report = await CreateOrchestrator().RunAsync(_shop, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(["catalog", "orders"], report.Results.Select(r => r.Database).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task TheEnginesMetadataReachesVerification()
    {
        var engine = FakeEngine.WithGlobals();
        engine.ListsGlobals = false;
        engine.Databases.Add(FakeEngine.User("orders"));
        engine.ArtifactMetadata["fake-dump.collation"] = "utf8mb4_bin";
        _shop.Engine = engine.Id;

        await CreateOrchestrator(engine).RunAsync(_shop, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal("utf8mb4_bin", Assert.Single(engine.VerifiedMetadata)["fake-dump.collation"]);
    }

    [Fact]
    public async Task SharedStagingEngineGetsTheServerSideMappingAndIsVerified()
    {
        var report = await CreateOrchestrator().RunAsync(_erp, cancellationToken: TestContext.Current.CancellationToken);

        Assert.False(report.AnyFailed);
        Assert.Equal(2, _serverWrites.Verified.Count);
        Assert.All(_serverWrites.Requests, request =>
        {
            Assert.True(request.Staging.IsMapped);
            Assert.Equal("/srv/staging/" + request.FileName, request.Staging.ServerPath(request.FileName));
            Assert.EndsWith(FakeEngine.ServerWritesExtension, request.FileName, StringComparison.Ordinal);
        });
    }

    [Fact]
    public async Task MixedConfigurationBacksUpEachServerWithItsOwnEngine()
    {
        var orchestrator = CreateOrchestrator();

        var erp = await orchestrator.RunAsync(_erp, cancellationToken: TestContext.Current.CancellationToken);
        var shop = await orchestrator.RunAsync(_shop, cancellationToken: TestContext.Current.CancellationToken);

        Assert.False(erp.AnyFailed);
        Assert.False(shop.AnyFailed);
        Assert.Equal(["Hr", "Sales"], _serverWrites.BackedUp.Order(StringComparer.Ordinal));
        Assert.Equal(["catalog", "orders"], _logicalDump.BackedUp.Order(StringComparer.Ordinal));
        Assert.All(Uploads().Where(u => u.Prefix == "erp"), u => Assert.Contains(FakeEngine.ServerWritesExtension, u.Name, StringComparison.Ordinal));
        Assert.All(Uploads().Where(u => u.Prefix == "shop"), u => Assert.Contains(FakeEngine.LogicalDumpExtension, u.Name, StringComparison.Ordinal));
        Assert.Equal(4, Uploads().Count);
        Assert.Equal([FakeEngine.ServerWritesId, FakeEngine.LogicalDumpId], _h.History.Reports.Select(r => r.EngineId));
        Assert.Equal(2, _h.Retention.Calls);
    }

    [Theory]
    [InlineData("no-such-engine")]
    [InlineData("")]
    [InlineData("  ")]
    public async Task UnknownEngineEndsTheRunWithATypedFailure(string engine)
    {
        _erp.Engine = engine;
        var progress = new RecordingProgress<BackupProgress>();

        var report = await CreateOrchestrator().RunAsync(
            _erp, progress: progress, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(BackupRunFailure.UnknownEngine, report.Failure);
        Assert.Contains(FakeEngine.ServerWritesId, report.FailureDetail, StringComparison.Ordinal);
        Assert.Empty(report.Results);
        Assert.Equal(0, _h.Retention.Calls);
        Assert.Same(report, Assert.Single(_h.Notifier.Sent));
        Assert.Same(report, Assert.Single(_h.History.Reports));
        Assert.Equal(BackupProgressCode.UnknownEngine, progress.Items[^1].Code);
        Assert.DoesNotContain(progress.Items, p => p.Phase == BackupPhase.Discovering);
        Assert.Empty(_serverWrites.Requests);
    }

    [Fact]
    public async Task EngineWithoutAPerDatabaseFullBackupIsRejected()
    {
        var cluster = FakeEngine.ClusterOnly();
        _erp.Engine = cluster.Id;

        var report = await CreateOrchestrator(cluster).RunAsync(_erp, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(BackupRunFailure.BackupMethodUnsupported, report.Failure);
        Assert.Empty(cluster.Requests);
    }

    [Fact]
    public async Task EngineErrorCodesAreKeptOnTheFailedResult()
    {
        _serverWrites.FailBackupFor.Add("Sales");
        _serverWrites.BackupFailure = new EngineOperationException(EngineErrorCodes.StagingFileNotVisible, "not visible");

        var report = await CreateOrchestrator().RunAsync(_erp, cancellationToken: TestContext.Current.CancellationToken);

        var sales = report.Results.Single(r => r.Database == "Sales");
        Assert.Equal(EngineErrorCodes.StagingFileNotVisible, sales.ErrorCode);
        Assert.Equal("not visible", sales.ErrorDetail);
        Assert.Null(report.Results.Single(r => r.Database == "Hr").ErrorCode);
    }
}
