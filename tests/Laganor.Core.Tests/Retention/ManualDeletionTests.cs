using Laganor.Core.Auditing;
using Laganor.Core.Catalog;
using Laganor.Core.Configuration;
using Laganor.Core.Retention;
using Laganor.Core.Storage;
using Laganor.Core.Tests.Fakes;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Laganor.Core.Tests.Retention;

public sealed class ManualDeletionTests : IDisposable
{
    private static readonly DeletionActor _actor = new("u1", "alice");
    private readonly StorageHarness _h = new();

    public ManualDeletionTests()
    {
        Directory.CreateDirectory(_h.StagingDirectory);
        _h.AddTarget("primary");
        _h.AddTarget("secondary");
    }

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public void Dispose() => _h.Dispose();

    private ManualDeletion Create() => new(_h.Catalog, _h.Targets, _h.Providers, _h.Audit, _h.Time, NullLogger<ManualDeletion>.Instance);

    [Fact]
    public async Task AnOlderArtifactIsDeletedFromEveryTargetAndAudited()
    {
        var old = await RetentionSeed.ArtifactAsync(_h, "Sales", 10, targets: ["primary", "secondary"]);
        await RetentionSeed.ArtifactAsync(_h, "Sales", 1, targets: ["primary", "secondary"]);
        var manifest = _h.Catalog.Copy(old.ArtifactId, "primary").ManifestKey;

        var result = await Create().DeleteAsync(old.ArtifactId, null, _actor, Token);

        Assert.Equal(ManualDeletionOutcome.Deleted, result.Outcome);
        Assert.Equal(["primary", "secondary"], result.DeletedTargets);
        Assert.Equal(CopyState.Deleted, _h.Catalog.Copy(old.ArtifactId, "primary").State);
        Assert.False(_h.Bucket("primary").Contains(manifest));
        var audit = _h.Audit.Events.Where(e => e.Action == AuditActions.CatalogCopyDeleted).ToList();
        Assert.Equal(2, audit.Count);
        Assert.All(audit, e => Assert.Equal("alice", e.ActorName));
    }

    [Fact]
    public async Task TheNewestArtifactOfAUnitKeepsItsLastCommittedCopy()
    {
        var newest = await RetentionSeed.ArtifactAsync(_h, "Sales", 1, targets: ["primary", "secondary"]);
        var deletion = Create();

        var whole = await deletion.DeleteAsync(newest.ArtifactId, null, _actor, Token);
        var one = await deletion.DeleteAsync(newest.ArtifactId, "secondary", _actor, Token);
        var last = await deletion.DeleteAsync(newest.ArtifactId, "primary", _actor, Token);

        Assert.Equal(ManualDeletionOutcome.NewestProtected, whole.Outcome);
        Assert.Equal(ManualDeletionOutcome.Deleted, one.Outcome);
        Assert.Equal(ManualDeletionOutcome.NewestProtected, last.Outcome);
        Assert.Equal(CopyState.Committed, _h.Catalog.Copy(newest.ArtifactId, "primary").State);
    }

    [Fact]
    public async Task ImmutableCopiesAreRefusedWithTheirRetainUntilDate()
    {
        var old = await RetentionSeed.ArtifactAsync(_h, "Sales", 10, targets: "primary");
        await RetentionSeed.ArtifactAsync(_h, "Sales", 1, targets: "primary");
        var until = _h.Time.GetUtcNow().AddDays(3);
        var copy = _h.Catalog.Copy(old.ArtifactId, "primary");
        _h.Bucket("primary").Lock(copy.ManifestKey, until);

        var refusedByStorage = await Create().DeleteAsync(old.ArtifactId, "primary", _actor, Token);
        var refusedByCatalog = await Create().DeleteAsync(old.ArtifactId, "primary", _actor, Token);

        Assert.Equal(ManualDeletionOutcome.Immutable, refusedByStorage.Outcome);
        Assert.Equal(until, refusedByStorage.RetainUntilUtc);
        Assert.Equal(ManualDeletionOutcome.Immutable, refusedByCatalog.Outcome);
        Assert.Equal(until, refusedByCatalog.RetainUntilUtc);
        Assert.Equal(CopyState.Committed, _h.Catalog.Copy(old.ArtifactId, "primary").State);
    }

    [Fact]
    public async Task UnknownArtifactsAndTargetsAreNotFound()
    {
        var old = await RetentionSeed.ArtifactAsync(_h, "Sales", 10, targets: "primary");

        Assert.Equal(ManualDeletionOutcome.NotFound, (await Create().DeleteAsync("missing", null, _actor, Token)).Outcome);
        Assert.Equal(ManualDeletionOutcome.NotFound, (await Create().DeleteAsync(old.ArtifactId, "elsewhere", _actor, Token)).Outcome);
    }

    [Fact]
    public async Task ACopyOnADeletedTargetIsOnlyMarkedInTheCatalog()
    {
        var old = await RetentionSeed.ArtifactAsync(_h, "Sales", 10, targets: ["primary", "secondary"]);
        await RetentionSeed.ArtifactAsync(_h, "Sales", 1, targets: "primary");
        _h.Targets.Targets.RemoveAll(t => t.Id == "secondary");

        var result = await Create().DeleteAsync(old.ArtifactId, "secondary", _actor, Token);

        Assert.Equal(ManualDeletionOutcome.Deleted, result.Outcome);
        Assert.Equal(CopyState.Deleted, _h.Catalog.Copy(old.ArtifactId, "secondary").State);
    }

    [Fact]
    public async Task RetentionCanBeLimitedToOneTarget()
    {
        _h.Options.Retention = new RetentionOptions { RemoteDays = 14, KeepLastPerDatabase = 1 };
        var old = await RetentionSeed.ArtifactAsync(_h, "Sales", 30, targets: ["primary", "secondary"]);
        await RetentionSeed.ArtifactAsync(_h, "Sales", 1, targets: ["primary", "secondary"]);

        var report = await _h.CreateRetention().ApplyToTargetAsync(_h.Server, "secondary", Token);

        Assert.Equal(1, report.Deleted);
        Assert.Equal(CopyState.Deleted, _h.Catalog.Copy(old.ArtifactId, "secondary").State);
        Assert.Equal(CopyState.Committed, _h.Catalog.Copy(old.ArtifactId, "primary").State);
    }
}
