using Laganor.Core.Catalog;
using Laganor.Core.Configuration;
using Laganor.Core.Storage;
using Laganor.Core.Tests.Fakes;
using Xunit;

namespace Laganor.Core.Tests.Retention;

public sealed class RetentionChainServiceTests : IDisposable
{
    private readonly StorageHarness _h = new();
    private readonly StorageTarget _target;

    public RetentionChainServiceTests()
    {
        Directory.CreateDirectory(_h.StagingDirectory);
        _h.Options.Retention = new RetentionOptions { LocalDays = 3, RemoteDays = 14, KeepLastPerDatabase = 1 };
        _target = _h.AddTarget("primary");
        _target.Retention = StorageRetentionPolicy.Tiered(7, 0, 0, 0);
    }

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public void Dispose() => _h.Dispose();

    private async Task<CatalogArtifact> SeedAsync(int daysAgo, CatalogArtifact? parent = null)
    {
        var artifact = await RetentionSeed.ArtifactAsync(_h, "Sales", daysAgo, targets: "primary");
        if (parent is null)
        {
            return artifact;
        }

        var dependent = artifact with { ParentArtifactId = parent.ArtifactId, BackupKind = "differential" };
        await _h.Catalog.UpsertArtifactAsync(dependent);
        return dependent;
    }

    [Fact]
    public async Task AnExpiredChainIsDeletedDependentsFirst()
    {
        await SeedAsync(1);
        var full = await SeedAsync(30);
        var diff = await SeedAsync(29, full);

        var report = await _h.CreateRetention().ApplyAsync(_h.Server, Token);

        Assert.Equal(2, report.Deleted);
        Assert.Equal(CopyState.Deleted, _h.Catalog.Copy(full.ArtifactId, "primary").State);
        Assert.Equal(CopyState.Deleted, _h.Catalog.Copy(diff.ArtifactId, "primary").State);
        var order = _h.Catalog.CopyHistory.Where(c => c.State == CopyState.Deleted).Select(c => c.ArtifactId).ToList();
        Assert.Equal([diff.ArtifactId, full.ArtifactId], order);
    }

    [Fact]
    public async Task AFullBackupStaysWhileADependentCannotBeDeletedYet()
    {
        await SeedAsync(1);
        var full = await SeedAsync(30);
        var diff = await SeedAsync(29, full);
        var copy = _h.Catalog.Copy(diff.ArtifactId, "primary");
        _h.Bucket("primary").Lock(copy.ManifestKey, _h.Time.GetUtcNow().AddDays(3));

        var report = await _h.CreateRetention().ApplyAsync(_h.Server, Token);

        Assert.Equal(0, report.Deleted);
        Assert.Equal(1, report.ImmutableRefused);
        Assert.Equal(1, report.Protected);
        Assert.Equal(CopyState.Committed, _h.Catalog.Copy(full.ArtifactId, "primary").State);
        Assert.Equal(CopyState.Committed, _h.Catalog.Copy(diff.ArtifactId, "primary").State);
        Assert.NotNull(_h.Catalog.Copy(diff.ArtifactId, "primary").RetainUntilUtc);

        _h.Time.Advance(TimeSpan.FromDays(4));
        var later = await _h.CreateRetention().ApplyAsync(_h.Server, Token);
        Assert.Equal(2, later.Deleted);
    }

    [Fact]
    public async Task TheOnlyCopyOfAFullStaysWhileLogsOnAnotherTargetNeedIt()
    {
        var archive = _h.AddTarget("archive");
        archive.Retention = new StorageRetentionPolicy { Days = 60, KeepLastPerUnit = 1 };
        await SeedAsync(1);
        var full = await SeedAsync(30);
        var log = await RetentionSeed.ArtifactAsync(_h, "Sales", 29, targets: "archive");
        await _h.Catalog.UpsertArtifactAsync(log with { ParentArtifactId = full.ArtifactId, BackupKind = ArtifactNames.LogBackup }, Token);

        var report = await _h.CreateRetention().ApplyAsync(_h.Server, Token);

        Assert.Equal((0, 1), (report.Deleted, report.Protected));
        Assert.Equal(CopyState.Committed, _h.Catalog.Copy(full.ArtifactId, "primary").State);
        archive.Retention = StorageRetentionPolicy.Tiered(7, 0, 0, 0);
        Assert.Equal(2, (await _h.CreateRetention().ApplyAsync(_h.Server, Token)).Deleted);
    }

    [Fact]
    public async Task ACopyWhoseLockOutlastsTheRuleWaitsWithoutAnAttempt()
    {
        await SeedAsync(1);
        var locked = await SeedAsync(10);
        var copy = _h.Catalog.Copy(locked.ArtifactId, "primary");
        await _h.Catalog.UpsertCopyAsync(copy with { RetainUntilUtc = _h.Time.GetUtcNow().AddDays(20) }, Token);

        var report = await _h.CreateRetention().ApplyAsync(_h.Server, Token);

        Assert.Equal(RetentionReportOf(0), report);
        Assert.Equal(CopyState.Committed, _h.Catalog.Copy(locked.ArtifactId, "primary").State);
    }

    private static Laganor.Core.Retention.RetentionReport RetentionReportOf(int deleted) => new(deleted, 0, 0, 0);
}
