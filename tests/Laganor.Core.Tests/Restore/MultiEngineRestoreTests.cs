using Laganor.Core.Configuration;
using Laganor.Core.Engines;
using Laganor.Core.Restore;
using Laganor.Core.Tests.Fakes;
using Xunit;

namespace Laganor.Core.Tests.Restore;

public sealed class MultiEngineRestoreTests : IDisposable
{
    private readonly FakeEngine _serverWrites = FakeEngine.ServerWrites();
    private readonly StorageHarness _h = new(FakeEngine.LogicalDump());
    private readonly ServerProfile _shopTest;
    private readonly ServerProfile _erpTest;

    public MultiEngineRestoreTests()
    {
        _h.Engine.Databases.Add(FakeEngine.User("orders"));
        _h.AddTarget("primary");
        _shopTest = Profile("shop-test", FakeEngine.LogicalDumpId);
        _erpTest = Profile("erp-test", FakeEngine.ServerWritesId);
    }

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public void Dispose() => _h.Dispose();

    private ServerProfile Profile(string id, string engine)
        => new() { Id = id, Engine = engine, StagingDirectory = Path.Combine(_h.Temp.Path, id) };

    private RestoreService CreateService() => _h.CreateRestore(new DatabaseEngineRegistry([_serverWrites, _h.Engine]));

    private async Task<string> BackUpOrdersAsync() => (await _h.BackUpAsync(Token)).Results.Single().ArtifactId!;

    [Fact]
    public async Task DumpIsRestoredIntoAnEngineWithoutNativeVerification()
    {
        var artifactId = await BackUpOrdersAsync();
        var progress = new RecordingProgress<RestoreProgress>();

        var result = await CreateService().RestoreAsync(
            new RestoreRequest { SourceServer = _h.Server, ArtifactId = artifactId, RestoreTarget = _shopTest, NewDatabaseName = "orders_copy" },
            progress,
            Token);

        Assert.Equal(VerificationOutcome.Unsupported, result.Verification);
        Assert.Equal("orders_copy", result.RestoredDatabase);
        Assert.EndsWith(FakeEngine.LogicalDumpExtension, result.BackupPath, StringComparison.Ordinal);
        Assert.StartsWith(_shopTest.StagingDirectory!, result.BackupPath, StringComparison.Ordinal);
        var (path, database) = Assert.Single(_h.Engine.Restored);
        Assert.Equal(result.BackupPath, path);
        Assert.Equal("orders_copy", database);
        Assert.Equal(0, _h.Engine.UnsupportedCalls);
        Assert.DoesNotContain(progress.Items, p => p.Phase == RestorePhase.Verifying);
        Assert.Contains(progress.Items, p => p.Phase == RestorePhase.Restoring);
    }

    [Fact]
    public async Task TheEngineGetsBackTheMetadataItRecorded()
    {
        _h.Engine.ArtifactMetadata["fake-dump.collation"] = "utf8mb4_bin";
        var artifactId = await BackUpOrdersAsync();

        await CreateService().RestoreAsync(
            new RestoreRequest { SourceServer = _h.Server, ArtifactId = artifactId, RestoreTarget = _shopTest, NewDatabaseName = "orders_copy" },
            cancellationToken: Token);

        Assert.Equal("utf8mb4_bin", Assert.Single(_h.Engine.RestoredMetadata)["fake-dump.collation"]);
    }

    [Fact]
    public void UnreadableEngineMetadataBecomesEmpty()
    {
        var artifact = new Core.Catalog.CatalogArtifact { ArtifactId = "a", SourceId = "s", EngineId = "e", Unit = "u", EngineMetadata = "not json" };

        Assert.Empty(RestoreService.EngineMetadataOf(artifact));
        Assert.Equal("1", RestoreService.EngineMetadataOf(artifact with { EngineMetadata = "{\"x\": \"1\", \"n\": 2}" })["x"]);
    }

    [Fact]
    public async Task VerifyOnlyRequestOnAnEngineWithoutVerificationReportsUnsupported()
    {
        var artifactId = await BackUpOrdersAsync();

        var result = await CreateService().RestoreAsync(new RestoreRequest { SourceServer = _h.Server, ArtifactId = artifactId }, cancellationToken: Token);

        Assert.Equal(VerificationOutcome.Unsupported, result.Verification);
        Assert.Equal(FakeEngine.LogicalDumpContent + "orders", await File.ReadAllTextAsync(result.BackupPath, Token));
    }

    [Fact]
    public async Task ArtifactOfAnotherEngineIsNotRestoredAndNotDownloaded()
    {
        var artifactId = await BackUpOrdersAsync();

        var ex = await Assert.ThrowsAsync<RestoreException>(() => CreateService().RestoreAsync(
            new RestoreRequest { SourceServer = _h.Server, ArtifactId = artifactId, RestoreTarget = _erpTest, NewDatabaseName = "orders_copy" },
            cancellationToken: Token));

        Assert.Equal(RestoreFailures.ArtifactNotSupported, ex.Failure);
        Assert.Empty(_serverWrites.Restored);
        Assert.False(Directory.Exists(_erpTest.StagingDirectory));
    }

    [Fact]
    public async Task ArtifactOfAnotherEngineIsNotVerifiedByTheWrongEngine()
    {
        var artifactId = await BackUpOrdersAsync();

        var result = await CreateService().RestoreAsync(
            new RestoreRequest { SourceServer = Profile("erp", FakeEngine.ServerWritesId), ArtifactId = artifactId },
            cancellationToken: Token);

        Assert.Equal(VerificationOutcome.Unsupported, result.Verification);
        Assert.Empty(_serverWrites.Verified);
    }

    [Fact]
    public async Task UnknownTargetEngineIsATypedFailure()
    {
        var artifactId = await BackUpOrdersAsync();

        var ex = await Assert.ThrowsAsync<RestoreException>(() => CreateService().RestoreAsync(
            new RestoreRequest { SourceServer = _h.Server, ArtifactId = artifactId, RestoreTarget = Profile("mystery", "no-such-engine"), NewDatabaseName = "x" },
            cancellationToken: Token));

        Assert.Equal(RestoreFailures.UnknownEngine, ex.Failure);
        Assert.Equal("no-such-engine", Assert.IsType<UnknownEngineException>(ex.InnerException).EngineId);
    }

    [Fact]
    public async Task DownloadAndDecryptNeedNoEngine()
    {
        var artifactId = await BackUpOrdersAsync();

        var result = await CreateService().RestoreAsync(
            new RestoreRequest { SourceServer = Profile("orphan", "removed-engine"), ArtifactId = artifactId, Verify = false },
            cancellationToken: Token);

        Assert.Equal(VerificationOutcome.NotRequested, result.Verification);
        Assert.True(File.Exists(result.BackupPath));
    }
}
