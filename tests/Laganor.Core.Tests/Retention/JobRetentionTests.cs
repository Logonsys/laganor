using Laganor.Core.Catalog;
using Laganor.Core.Configuration;
using Laganor.Core.Jobs;
using Laganor.Core.Retention;
using Laganor.Core.Storage;
using Laganor.Core.Tests.Fakes;
using Xunit;

namespace Laganor.Core.Tests.Retention;

public sealed class JobRetentionTests : IDisposable
{
    private readonly StorageHarness _h = new();
    private readonly StorageTarget _target;

    public JobRetentionTests()
    {
        Directory.CreateDirectory(_h.StagingDirectory);
        _h.Options.Retention = new RetentionOptions { LocalDays = 3, RemoteDays = 14, KeepLastPerDatabase = 1 };
        _target = _h.AddTarget("primary");
        _target.Retention = StorageRetentionPolicy.Tiered(7, 0, 0, 0);
    }

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public void Dispose() => _h.Dispose();

    private async Task<CatalogArtifact> SeedAsync(int daysAgo, string? jobId = null, CatalogArtifact? parent = null, string kind = ArtifactNames.FullBackup, double hoursLater = 0)
    {
        var artifact = await RetentionSeed.ArtifactAsync(_h, "Sales", daysAgo, targets: "primary");
        var changed = artifact with
        {
            JobId = jobId,
            ParentArtifactId = parent?.ArtifactId,
            BackupKind = kind,
            StartedUtc = artifact.StartedUtc.AddHours(hoursLater),
        };
        await _h.Catalog.UpsertArtifactAsync(changed);
        return changed;
    }

    [Fact]
    public async Task AJobsOwnRetentionOnATargetOverridesTheTargetsRule()
    {
        var monthly = new BackupJob { Id = "monthly", Name = "Monthly", Targets = [new JobTarget { TargetId = "primary", Retention = StorageRetentionPolicy.Tiered(0, 0, 12, 0) }] };
        _h.Server.Jobs = [new BackupJob { Id = "nightly", Name = "Nightly" }, monthly];
        await SeedAsync(1, "nightly");
        var oldNightly = await SeedAsync(40, "nightly");
        var oldMonthly = await SeedAsync(45, "monthly");

        var report = await _h.CreateRetention().ApplyAsync(_h.Server, Token);

        Assert.Equal(1, report.Deleted);
        Assert.Equal(CopyState.Deleted, _h.Catalog.Copy(oldNightly.ArtifactId, "primary").State);
        Assert.Equal(CopyState.Committed, _h.Catalog.Copy(oldMonthly.ArtifactId, "primary").State);
    }

    [Fact]
    public async Task TheNewestBackupKeepsTheChainItDependsOnEvenWhenTheRulesExpiredIt()
    {
        var full = await SeedAsync(30, "nightly");
        var log1 = await SeedAsync(29, "logs", full, ArtifactNames.LogBackup);
        var log2 = await SeedAsync(28, "logs", log1, ArtifactNames.LogBackup);

        var report = await _h.CreateRetention().ApplyAsync(_h.Server, Token);

        Assert.Equal(0, report.Deleted);
        Assert.Equal(3, report.Protected);
        Assert.All([full, log1, log2], a => Assert.Equal(CopyState.Committed, _h.Catalog.Copy(a.ArtifactId, "primary").State));
    }

    [Fact]
    public async Task ALockedLogKeepsItsChainButAnUnlockedExpiredChainGoes()
    {
        await SeedAsync(1, "nightly");
        var lockedFull = await SeedAsync(30, "nightly");
        var lockedLog = await SeedAsync(30, "logs", lockedFull, ArtifactNames.LogBackup, hoursLater: 2);
        var copy = _h.Catalog.Copy(lockedLog.ArtifactId, "primary");
        await _h.Catalog.UpsertCopyAsync(copy with { RetainUntilUtc = _h.Time.GetUtcNow().AddDays(10) }, Token);
        var freeFull = await SeedAsync(20, "nightly");
        var freeLog = await SeedAsync(20, "logs", freeFull, ArtifactNames.LogBackup, hoursLater: 2);

        var report = await _h.CreateRetention().ApplyAsync(_h.Server, Token);

        Assert.Equal(2, report.Deleted);
        Assert.Equal(CopyState.Committed, _h.Catalog.Copy(lockedFull.ArtifactId, "primary").State);
        Assert.Equal(CopyState.Committed, _h.Catalog.Copy(lockedLog.ArtifactId, "primary").State);
        Assert.Equal(CopyState.Deleted, _h.Catalog.Copy(freeFull.ArtifactId, "primary").State);
        Assert.Equal(CopyState.Deleted, _h.Catalog.Copy(freeLog.ArtifactId, "primary").State);
        var order = _h.Catalog.CopyHistory.Where(c => c.State == CopyState.Deleted).Select(c => c.ArtifactId).ToList();
        Assert.Equal([freeLog.ArtifactId, freeFull.ArtifactId], order);
    }

    [Fact]
    public void PoliciesResolvePerJobAndFallBackToTheTarget()
    {
        var targetPolicy = StorageRetentionPolicy.Tiered(7, 0, 0, 0);
        var jobPolicy = StorageRetentionPolicy.Tiered(0, 0, 12, 0);
        var server = new ServerProfile { Jobs = [new BackupJob { Id = "monthly", Targets = [new JobTarget { TargetId = "t", Retention = jobPolicy }] }] };

        var resolve = RetentionPolicies.For(server, "t", targetPolicy);

        Assert.Same(jobPolicy, resolve(new CatalogArtifact { ArtifactId = "a", SourceId = "s", EngineId = "e", Unit = "u", JobId = "monthly" }));
        Assert.Same(targetPolicy, resolve(new CatalogArtifact { ArtifactId = "a", SourceId = "s", EngineId = "e", Unit = "u", JobId = "nightly" }));
        Assert.Same(targetPolicy, resolve(new CatalogArtifact { ArtifactId = "a", SourceId = "s", EngineId = "e", Unit = "u" }));
        Assert.Same(targetPolicy, RetentionPolicies.For(server, "other", targetPolicy)(new CatalogArtifact { ArtifactId = "a", SourceId = "s", EngineId = "e", Unit = "u", JobId = "monthly" }));
    }
}
