using Laganor.Core.Auditing;
using Laganor.Core.Backup;
using Laganor.Core.Catalog;
using Laganor.Core.Configuration;
using Laganor.Core.Retention;
using Laganor.Core.Storage;
using Laganor.Core.Tests.Fakes;
using Laganor.Storage.Contract;
using Xunit;

namespace Laganor.Core.Tests.Retention;

public sealed class RetentionServiceTests : IDisposable
{
    private readonly StorageHarness _h = new();

    public RetentionServiceTests()
    {
        Directory.CreateDirectory(_h.StagingDirectory);
        _h.Options.Retention = new RetentionOptions { LocalDays = 3, RemoteDays = 14, KeepLastPerDatabase = 1 };
        _h.AddTarget("primary");
    }

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private DateTimeOffset Now => _h.Time.GetUtcNow();

    public void Dispose() => _h.Dispose();

    private string LocalFile(string name, int ageDays)
    {
        var path = Path.Combine(_h.StagingDirectory, name);
        File.WriteAllText(path, "x");
        File.SetLastWriteTimeUtc(path, Now.AddDays(-ageDays).UtcDateTime);
        return path;
    }

    private CopyState StateOf(CatalogArtifact artifact, string target) => _h.Catalog.Copy(artifact.ArtifactId, target).State;

    [Fact]
    public async Task DeletesOldLocalBackupFilesOnly()
    {
        var oldBackup = LocalFile(BackupFileName.Create("Sales", Now.AddDays(-10), FakeEngine.ServerWritesExtension), ageDays: 10);
        var recent = LocalFile(BackupFileName.Create("Sales", Now, FakeEngine.ServerWritesExtension), ageDays: 1);
        var foreign = LocalFile("keep-me.bak", ageDays: 100);

        await _h.CreateRetention().ApplyAsync(_h.Server, Token);

        Assert.False(File.Exists(oldBackup));
        Assert.True(File.Exists(recent));
        Assert.True(File.Exists(foreign));
    }

    [Fact]
    public async Task ExpiredCopiesAreDeletedManifestFirstThenDataThenInTheCatalog()
    {
        var oldest = await RetentionSeed.ArtifactAsync(_h, "Sales", 30, targets: "primary");
        var old = await RetentionSeed.ArtifactAsync(_h, "Sales", 20, targets: "primary");
        var recent = await RetentionSeed.ArtifactAsync(_h, "Sales", 10, targets: "primary");
        var newest = await RetentionSeed.ArtifactAsync(_h, "Sales", 1, targets: "primary");
        var deletions = new List<string>();
        _h.Faults("primary").OnDelete = key =>
        {
            deletions.Add(key);
            Assert.Equal(CopyState.Committed, _h.Catalog.Copies.Single(c => key.Contains(c.ArtifactId, StringComparison.Ordinal)).State);
        };

        var report = await _h.CreateRetention().ApplyAsync(_h.Server, Token);

        Assert.Equal(new RetentionReport(2, 0, 0, 0), report);
        Assert.Equal(CopyState.Deleted, StateOf(oldest, "primary"));
        Assert.Equal(CopyState.Deleted, StateOf(old, "primary"));
        Assert.Equal(CopyState.Committed, StateOf(recent, "primary"));
        Assert.Equal(CopyState.Committed, StateOf(newest, "primary"));
        Assert.Equal(4, deletions.Count);
        Assert.EndsWith(ArtifactKeys.EncryptedManifestName, deletions[0], StringComparison.Ordinal);
        Assert.EndsWith(".bak.enc", deletions[1], StringComparison.Ordinal);
        Assert.Equal(4, _h.Bucket("primary").Count);
        var audits = _h.Audit.Events.Where(e => e.Action == AuditActions.RetentionCopyDeleted).ToList();
        Assert.Equal(2, audits.Count);
        Assert.All(audits, a => Assert.Equal(AuditTargetTypes.BackupCopy, a.TargetType));
        Assert.Contains(audits, a => a.TargetId == $"{oldest.ArtifactId}@primary");
    }

    [Fact]
    public async Task EveryTargetAppliesItsOwnPolicy()
    {
        var longTerm = _h.AddTarget("long-term");
        longTerm.Retention = new StorageRetentionPolicy { Days = 25, KeepLastPerUnit = 1 };
        var oldest = await RetentionSeed.ArtifactAsync(_h, "Sales", 30, targets: ["primary", "long-term"]);
        var old = await RetentionSeed.ArtifactAsync(_h, "Sales", 20, targets: ["primary", "long-term"]);
        await RetentionSeed.ArtifactAsync(_h, "Sales", 1, targets: ["primary", "long-term"]);

        var report = await _h.CreateRetention().ApplyAsync(_h.Server, Token);

        Assert.Equal(3, report.Deleted);
        Assert.Equal(CopyState.Deleted, StateOf(oldest, "long-term"));
        Assert.Equal(CopyState.Committed, StateOf(old, "long-term"));
        Assert.Equal(CopyState.Deleted, StateOf(old, "primary"));
    }

    [Fact]
    public async Task OtherSourcesAreLeftAlone()
    {
        var foreign = await RetentionSeed.ArtifactAsync(_h, "Sales", 40, sourceId: "crm", targets: "primary");
        await RetentionSeed.ArtifactAsync(_h, "Sales", 39, sourceId: "crm", targets: "primary");

        var report = await _h.CreateRetention().ApplyAsync(_h.Server, Token);

        Assert.Equal(0, report.Deleted);
        Assert.Equal(CopyState.Committed, StateOf(foreign, "primary"));
    }

    [Fact]
    public async Task AnImmutabilityRefusalIsRecordedAndRetriedAfterTheRetentionDate()
    {
        var old = await RetentionSeed.ArtifactAsync(_h, "Sales", 30, targets: "primary");
        await RetentionSeed.ArtifactAsync(_h, "Sales", 1, targets: "primary");
        var retainUntil = Now.AddDays(5);
        _h.Bucket("primary").Lock(_h.Catalog.Copy(old.ArtifactId, "primary").ManifestKey, retainUntil);

        var first = await _h.CreateRetention().ApplyAsync(_h.Server, Token);
        var copy = _h.Catalog.Copy(old.ArtifactId, "primary");
        var second = await _h.CreateRetention().ApplyAsync(_h.Server, Token);
        _h.Time.Advance(TimeSpan.FromDays(6));
        var third = await _h.CreateRetention().ApplyAsync(_h.Server, Token);

        Assert.Equal(new RetentionReport(0, 1, 0, 0), first);
        Assert.Equal(CopyState.Committed, copy.State);
        Assert.Equal(retainUntil, copy.RetainUntilUtc);
        Assert.Equal(StorageErrorCodes.ObjectImmutable, copy.ErrorCode);
        Assert.Equal(RetentionReport.Empty, second);
        Assert.Equal(1, third.Deleted);
        Assert.Equal(CopyState.Deleted, StateOf(old, "primary"));
        var refused = Assert.Single(_h.Audit.Events, e => e.Action == AuditActions.RetentionImmutableRefused);
        Assert.True(refused.Succeeded);
        Assert.NotNull(refused.Detail["retainUntilUtc"]);
    }

    [Fact]
    public async Task TheLastCommittedCopyOfTheNewestArtifactIsNeverDeleted()
    {
        _h.Options.Retention = new RetentionOptions { RemoteDays = 1, KeepLastPerDatabase = 0 };
        var only = await RetentionSeed.ArtifactAsync(_h, "Sales", 30, targets: "primary");

        var report = await _h.CreateRetention().ApplyAsync(_h.Server, Token);

        Assert.Equal(new RetentionReport(0, 0, 1, 0), report);
        Assert.Equal(CopyState.Committed, StateOf(only, "primary"));
    }

    [Fact]
    public async Task AnotherCopyOfTheNewestArtifactCanGoAsLongAsOneRemains()
    {
        _h.Options.Retention = new RetentionOptions { RemoteDays = 1, KeepLastPerDatabase = 0 };
        _h.AddTarget("secondary");
        var only = await RetentionSeed.ArtifactAsync(_h, "Sales", 30, targets: ["primary", "secondary"]);

        var report = await _h.CreateRetention().ApplyAsync(_h.Server, Token);

        Assert.Equal(new RetentionReport(1, 0, 1, 0), report);
        Assert.Equal(CopyState.Deleted, StateOf(only, "primary"));
        Assert.Equal(CopyState.Committed, StateOf(only, "secondary"));
    }

    [Fact]
    public async Task DisabledTargetsAreLeftAlone()
    {
        _h.Targets.Targets.Single().Enabled = false;
        var old = await RetentionSeed.ArtifactAsync(_h, "Sales", 30, targets: "primary");
        await RetentionSeed.ArtifactAsync(_h, "Sales", 1, targets: "primary");

        var report = await _h.CreateRetention().ApplyAsync(_h.Server, Token);

        Assert.Equal(RetentionReport.Empty, report);
        Assert.Equal(CopyState.Committed, StateOf(old, "primary"));
    }

    [Fact]
    public async Task AnUnusableTargetIsCountedNotThrown()
    {
        _h.Targets.Targets.Single().Settings.Remove(InMemoryStorageProvider.BucketSetting);
        await RetentionSeed.ArtifactAsync(_h, "Sales", 30, targets: "primary");
        await RetentionSeed.ArtifactAsync(_h, "Sales", 1, targets: "primary");

        var report = await _h.CreateRetention().ApplyAsync(_h.Server, Token);

        Assert.Equal(1, report.Failed);
    }

    [Fact]
    public async Task AFailedDeleteKeepsTheCopyAndIsRetriedOnTheNextRun()
    {
        var old = await RetentionSeed.ArtifactAsync(_h, "Sales", 30, targets: "primary");
        await RetentionSeed.ArtifactAsync(_h, "Sales", 1, targets: "primary");
        var data = _h.Catalog.Copy(old.ArtifactId, "primary").DataObjectKey!;
        _h.Faults("primary").FailAlways(StorageOperation.Delete, key => key == data ? StorageFaults.Transient() : null);

        var first = await _h.CreateRetention().ApplyAsync(_h.Server, Token);
        _h.Faults("primary").Clear(StorageOperation.Delete);
        var second = await _h.CreateRetention().ApplyAsync(_h.Server, Token);

        Assert.Equal(1, first.Failed);
        Assert.Equal(1, second.Deleted);
        Assert.Equal(CopyState.Deleted, StateOf(old, "primary"));
        Assert.False(_h.Bucket("primary").Contains(data));
    }

    [Fact]
    public async Task NonPositiveDaysDisablesStorageRetention()
    {
        _h.Options.Retention = new RetentionOptions { RemoteDays = 0, KeepLastPerDatabase = 0 };
        await RetentionSeed.ArtifactAsync(_h, "Sales", 300, targets: "primary");
        await RetentionSeed.ArtifactAsync(_h, "Sales", 200, targets: "primary");

        Assert.Equal(RetentionReport.Empty, await _h.CreateRetention().ApplyAsync(_h.Server, Token));
    }

    [Fact]
    public async Task CancellationPropagates()
    {
        await RetentionSeed.ArtifactAsync(_h, "Sales", 30, targets: "primary");
        await RetentionSeed.ArtifactAsync(_h, "Sales", 1, targets: "primary");
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _h.CreateRetention().ApplyAsync(_h.Server, cts.Token));
    }

    [Fact]
    public async Task MissingStagingDirectoryIsIgnored()
    {
        _h.Server.StagingDirectory = Path.Combine(_h.Temp.Path, "missing");

        await _h.CreateRetention().ApplyAsync(_h.Server, Token);

        Assert.False(Directory.Exists(_h.Server.StagingDirectory));
    }
}
