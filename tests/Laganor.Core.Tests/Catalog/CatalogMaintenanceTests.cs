using Laganor.Core.Auditing;
using Laganor.Core.Catalog;
using Laganor.Core.Crypto;
using Laganor.Core.Restore;
using Laganor.Core.Storage;
using Laganor.Core.Tests.Fakes;
using Xunit;

namespace Laganor.Core.Tests.Catalog;

public sealed class CatalogMaintenanceTests : IDisposable
{
    private readonly StorageHarness _h = new();

    public CatalogMaintenanceTests()
    {
        _h.Engine.Databases.AddRange([FakeEngine.User("Sales"), FakeEngine.User("Hr")]);
        _h.AddTarget("primary");
        _h.AddTarget("secondary");
    }

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public void Dispose() => _h.Dispose();

    [Fact]
    public async Task WipingTheCatalogAndRebuildingFromEveryTargetYieldsTheSameCatalog()
    {
        await _h.BackUpAsync(Token);
        _h.Time.Advance(TimeSpan.FromHours(1));
        await _h.BackUpAsync(Token);
        var artifacts = _h.Catalog.Artifacts;
        var copies = _h.Catalog.Copies;
        _h.Catalog.Clear();

        var primary = await _h.CreateMaintenance().RebuildAsync("primary", "local:admin", Token);
        var secondary = await _h.CreateMaintenance().RebuildAsync("secondary", cancellationToken: Token);

        Assert.Equal(new CatalogRebuildReport("primary", 8, 4, 4, 4, 0, []), primary with { Problems = [] });
        Assert.Empty(primary.Problems);
        Assert.Equal(4, secondary.CopiesCommitted);
        Assert.Equal(artifacts.Count, _h.Catalog.Artifacts.Count);
        foreach (var (expected, actual) in artifacts.Zip(_h.Catalog.Artifacts))
        {
            Assert.True(expected.Equivalent(actual), $"{expected} differs from {actual}");
        }

        Assert.Equal(copies.Count, _h.Catalog.Copies.Count);
        foreach (var (expected, actual) in copies.Zip(_h.Catalog.Copies))
        {
            Assert.True(expected.Equivalent(actual), $"{expected} differs from {actual}");
        }

        var audit = _h.Audit.Events.Where(e => e.Action == AuditActions.CatalogRebuilt).ToList();
        Assert.Equal(2, audit.Count);
        Assert.Equal("local:admin", audit[0].ActorName);
        Assert.Equal("primary", audit[0].TargetId);
        Assert.Equal("4", audit[0].Detail["manifestsRead"]);
    }

    [Fact]
    public async Task TheRebuiltCatalogRestoresTheBackup()
    {
        var report = await _h.BackUpAsync(Token);
        _h.Catalog.Clear();
        await _h.CreateMaintenance().RebuildAsync("secondary", cancellationToken: Token);
        var sales = report.Results.Single(r => r.Database == "Sales");

        var restored = await _h.CreateRestore().RestoreAsync(
            new RestoreRequest { SourceServer = _h.Server, ArtifactId = sales.ArtifactId! },
            cancellationToken: Token);

        Assert.Equal("secondary", restored.UsedTargetId);
        Assert.Equal(FakeEngine.ServerWritesContent + "Sales", await File.ReadAllTextAsync(restored.BackupPath, Token));
    }

    [Fact]
    public async Task UnreadableManifestsAreReportedAndSkipped()
    {
        var report = await _h.BackUpAsync(Token);
        var sales = report.Results.Single(r => r.Database == "Sales").Copies.Single(c => c.TargetId == "primary");
        var hr = report.Results.Single(r => r.Database == "Hr").Copies.Single(c => c.TargetId == "primary");
        _h.Bucket("primary").Corrupt(sales.ManifestKey!, offset: 120);
        _h.Bucket("primary").Set(hr.ManifestKey!, [.. "{\"manifestVersion\": 9}"u8], _h.Time.GetUtcNow());
        _h.Catalog.Clear();

        var rebuilt = await _h.CreateMaintenance().RebuildAsync("primary", cancellationToken: Token);

        Assert.Equal(0, rebuilt.ManifestsRead);
        Assert.Equal(
            [new CatalogProblem(hr.ManifestKey!, ManifestErrors.Unencrypted), new CatalogProblem(sales.ManifestKey!, BackupEncryptionErrors.Corrupted)],
            rebuilt.Problems.OrderBy(p => p.Key, StringComparer.Ordinal));
        Assert.Empty(_h.Catalog.Artifacts);
    }

    [Fact]
    public async Task UnencryptedManifestsAreAcceptedOnlyWhenEncryptionIsOff()
    {
        _h.Options.Encryption.Enabled = false;
        await _h.BackUpAsync(Token);
        _h.Catalog.Clear();

        var rebuilt = await _h.CreateMaintenance().RebuildAsync("primary", cancellationToken: Token);
        _h.Options.Encryption.Enabled = true;
        _h.Catalog.Clear();
        var refused = await _h.CreateMaintenance().RebuildAsync("primary", cancellationToken: Token);

        Assert.Equal(2, rebuilt.CopiesCommitted);
        Assert.All(_h.Catalog.Artifacts, a => Assert.False(a.Encrypted));
        Assert.Equal(0, refused.CopiesCommitted);
        Assert.All(refused.Problems, p => Assert.Equal(ManifestErrors.Unencrypted, p.Code));
    }

    [Fact]
    public async Task AManifestWhoseDataIsGoneIsRecordedAsMissing()
    {
        var report = await _h.BackUpAsync(Token);
        var copy = report.Results[0].Copies.Single(c => c.TargetId == "primary");
        _h.Bucket("primary").Remove(copy.DataObjectKey!);
        _h.Catalog.Clear();

        var rebuilt = await _h.CreateMaintenance().RebuildAsync("primary", cancellationToken: Token);

        Assert.Equal(1, rebuilt.CopiesMissingData);
        Assert.Equal(CopyState.Missing, _h.Catalog.Copy(report.Results[0].ArtifactId!, "primary").State);
    }

    [Fact]
    public async Task RebuildingAnUnknownTargetIsATypedFailure()
    {
        var ex = await Assert.ThrowsAsync<StorageException>(() => _h.CreateMaintenance().RebuildAsync("nope", cancellationToken: Token));

        Assert.Equal(StorageErrorCodes.TargetNotFound, ex.Code);
    }

    [Fact]
    public async Task TheSweepMarksCopiesThatAreGoneAsMissing()
    {
        var report = await _h.BackUpAsync(Token);
        var sales = report.Results.Single(r => r.Database == "Sales");
        _h.Bucket("primary").Remove(sales.Copies.Single(c => c.TargetId == "primary").DataObjectKey!);

        var swept = await _h.CreateMaintenance().SweepAsync("primary", cancellationToken: Token);

        var missing = Assert.Single(swept.MissingCopies);
        Assert.Equal(sales.ArtifactId, missing.ArtifactId);
        Assert.Equal(CopyState.Missing, _h.Catalog.Copy(sales.ArtifactId!, "primary").State);
        Assert.Equal(CopyState.Committed, _h.Catalog.Copy(sales.ArtifactId!, "secondary").State);
        Assert.Empty(swept.OrphanObjects);
    }

    [Fact]
    public async Task OrphanDataOlderThanTheGracePeriodIsReportedAndCanBeDeleted()
    {
        var bucket = _h.Bucket("primary");
        var now = _h.Time.GetUtcNow();
        bucket.Set("erp/Sales/20260101T000000000Z-00000001/Sales.bak.enc", [1], now.AddHours(-30));
        bucket.Set("erp/Sales/20260101T000000000Z-00000002/Sales.bak.enc", [1], now.AddHours(-2));
        bucket.Set("erp/Sales/20260101T000000000Z-00000003/Sales.bak.enc", [1], now.AddHours(-30));
        bucket.Set("erp/Sales/20260101T000000000Z-00000003/manifest.json.enc", [1], now.AddHours(-30));

        var reported = await _h.CreateMaintenance().SweepAsync("primary", cancellationToken: Token);
        var deleted = await _h.CreateMaintenance().SweepAsync(
            "primary",
            new CatalogSweepOptions { DeleteOrphans = true, ActorName = "local:admin" },
            Token);
        var shortGrace = await _h.CreateMaintenance().SweepAsync(
            "primary",
            new CatalogSweepOptions { GracePeriod = TimeSpan.FromHours(1) },
            Token);

        Assert.Equal(["erp/Sales/20260101T000000000Z-00000001/Sales.bak.enc"], reported.OrphanObjects.Select(o => o.Key));
        Assert.Equal(0, reported.OrphansDeleted);
        Assert.Equal(1, deleted.OrphansDeleted);
        Assert.False(bucket.Contains("erp/Sales/20260101T000000000Z-00000001/Sales.bak.enc"));
        Assert.True(bucket.Contains("erp/Sales/20260101T000000000Z-00000002/Sales.bak.enc"));
        Assert.True(bucket.Contains("erp/Sales/20260101T000000000Z-00000003/Sales.bak.enc"));
        Assert.Equal(["erp/Sales/20260101T000000000Z-00000002/Sales.bak.enc"], shortGrace.OrphanObjects.Select(o => o.Key));
        var audit = Assert.Single(_h.Audit.Events, e => e.Action == AuditActions.CatalogOrphanDeleted);
        Assert.Equal("local:admin", audit.ActorName);
        Assert.Equal("1", audit.Detail["orphansDeleted"]);
    }
}
