using Laganor.Core.Backup;
using Laganor.Core.Catalog;
using Laganor.Core.Configuration;
using Laganor.Core.Engines;
using Laganor.Core.Tests.Fakes;
using Xunit;

namespace Laganor.Core.Tests.Retention;

public sealed class MultiEngineRetentionTests : IDisposable
{
    private readonly StorageHarness _h = new(FakeEngine.LogicalDump());
    private readonly DatabaseEngineRegistry _registry = new([FakeEngine.ServerWrites(), FakeEngine.LogicalDump()]);

    public MultiEngineRetentionTests()
    {
        Directory.CreateDirectory(_h.StagingDirectory);
        _h.Options.Retention = new RetentionOptions { LocalDays = 3, RemoteDays = 14, KeepLastPerDatabase = 0 };
    }

    public void Dispose() => _h.Dispose();

    [Fact]
    public void RegistryExposesEveryEnginesExtensionsOnce()
        => Assert.Equal(
            [FakeEngine.LogicalDumpExtension, FakeEngine.ClusterArchiveExtension, FakeEngine.ServerWritesExtension],
            _registry.ArtifactExtensions);

    [Fact]
    public async Task LocalFilesOfEveryRegisteredExtensionExpire()
    {
        var dump = LocalFile(BackupFileName.Create("orders", _h.Time.GetUtcNow().AddDays(-10), FakeEngine.LogicalDumpExtension), ageDays: 10);
        var bak = LocalFile(BackupFileName.Create("Sales", _h.Time.GetUtcNow().AddDays(-10), FakeEngine.ServerWritesExtension), ageDays: 10);
        var unknown = LocalFile("orders_20200101_000000Z.zip", ageDays: 100);

        await _h.CreateRetention(_registry).ApplyAsync(_h.Server, TestContext.Current.CancellationToken);

        Assert.False(File.Exists(dump));
        Assert.False(File.Exists(bak));
        Assert.True(File.Exists(unknown));
    }

    [Fact]
    public async Task StoredCopiesOfEveryEngineExpireTheSameWay()
    {
        _h.AddTarget("primary");
        var orders = await RetentionSeed.ArtifactAsync(_h, "orders", 30, targets: "primary");
        await RetentionSeed.ArtifactAsync(_h, "orders", 1, targets: "primary");

        var report = await _h.CreateRetention(_registry).ApplyAsync(_h.Server, TestContext.Current.CancellationToken);

        Assert.Equal(1, report.Deleted);
        Assert.Equal(CopyState.Deleted, _h.Catalog.Copy(orders.ArtifactId, "primary").State);
    }

    private string LocalFile(string name, int ageDays)
    {
        var path = Path.Combine(_h.StagingDirectory, name);
        File.WriteAllText(path, "x");
        File.SetLastWriteTimeUtc(path, _h.Time.GetUtcNow().AddDays(-ageDays).UtcDateTime);
        return path;
    }
}
