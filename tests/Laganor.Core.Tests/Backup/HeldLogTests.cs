using System.Security.Cryptography;
using Laganor.Core.Backup;
using Laganor.Core.Catalog;
using Laganor.Core.Chains;
using Laganor.Core.Configuration;
using Laganor.Core.Crypto;
using Laganor.Core.Engines;
using Laganor.Core.Internal;
using Laganor.Core.Jobs;
using Laganor.Core.Storage;
using Laganor.Core.Tests.Fakes;
using Laganor.Storage.Contract;
using Xunit;

namespace Laganor.Core.Tests.Backup;

public sealed class HeldLogTests : IDisposable
{
    private readonly StorageHarness _h = new(FakeEngine.Chained());

    public HeldLogTests()
    {
        _h.AddTarget("primary");
        _h.Engine.Databases.Add(FakeEngine.User("Sales"));
        _h.Server.Jobs = [Job("nightly", BackupKind.Full), Job("logs", BackupKind.Log)];
    }

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private string[] Staged => Directory.GetFiles(_h.StagingDirectory);

    private StorageFaults Primary => _h.Faults("primary");

    public void Dispose() => _h.Dispose();

    private static BackupJob Job(string id, BackupKind kind) => new() { Id = id, Name = id, Kind = kind };

    private async Task<BackupRunReport> RunAsync(string jobId, BackupKind kind = BackupKind.Log, Action<BackupJob>? change = null, CancellationToken? token = null)
    {
        _h.Time.Advance(TimeSpan.FromMinutes(15));
        var job = Job(jobId, kind);
        change?.Invoke(job);
        return await _h.CreateOrchestrator().RunAsync(new BackupRunRequest { Server = _h.Server, Job = job, Trigger = RunTrigger.Scheduled }, null, token ?? Token);
    }

    private CatalogArtifact ArtifactOf(BackupRunReport report) => _h.Catalog.Artifacts.Single(a => a.ArtifactId == Assert.Single(report.Results).ArtifactId);

    private CopyState StateOf(CatalogArtifact artifact, string target = "primary") => _h.Catalog.Copy(artifact.ArtifactId, target).State;

    private void TargetIsDown() => Primary.FailAlways(StorageOperation.Put, _ => StorageFaults.Permanent());

    private void TargetIsBack() => Primary.Clear(StorageOperation.Put);

    private async Task<CatalogArtifact> HeldLogAsync()
    {
        TargetIsDown();
        var report = await RunAsync("logs");
        TargetIsBack();
        return ArtifactOf(report);
    }

    private void AssertIntact(CatalogArtifact artifact)
    {
        Assert.Equal(CopyState.Committed, StateOf(artifact));
        Assert.True(_h.Bucket("primary").Contains(_h.Catalog.Copy(artifact.ArtifactId, "primary").ManifestKey));
    }

    [Fact]
    public async Task ALogThatNoTargetAcceptedWaitsInStagingAndTheNextRunUploadsItBeforeTheChainGoesOn()
    {
        var full = ArtifactOf(await RunAsync("nightly", BackupKind.Full));
        TargetIsDown();
        var failed = await RunAsync("logs");
        var held = ArtifactOf(failed);

        var result = Assert.Single(failed.Results);
        Assert.Equal(BackupStatus.Failed, result.Status);
        Assert.Equal(BackupErrorCodes.CopyFailed, result.ErrorCode);
        Assert.EndsWith("the log backup stays in the staging folder and the next run uploads it", result.ErrorDetail, StringComparison.Ordinal);
        Assert.Equal(CopyState.Failed, StateOf(held));
        var content = await File.ReadAllBytesAsync(Assert.Single(Staged), Token);

        TargetIsBack();
        var next = await RunAsync("logs");

        Assert.Equal(BackupStatus.Success, Assert.Single(next.Results).Status);
        AssertIntact(held);
        Assert.Equal(full.ArtifactId, held.ParentArtifactId);
        Assert.Equal(held.ArtifactId, ArtifactOf(next).ParentArtifactId);
        Assert.Equal(ArtifactNames.LogBackup, ArtifactOf(next).BackupKind);
        Assert.Empty(Staged);
        Assert.Equal(Convert.ToHexString(SHA256.HashData(content)), _h.Catalog.Artifacts.Single(a => a.ArtifactId == held.ArtifactId).PlaintextSha256);
    }

    [Fact]
    public async Task WhileTheTargetStaysDownTheLogsGoOnAndAreAllStoredLater()
    {
        await RunAsync("nightly", BackupKind.Full);
        TargetIsDown();
        var first = ArtifactOf(await RunAsync("logs"));
        var second = ArtifactOf(await RunAsync("logs"));
        Assert.Equal(first.ArtifactId, second.ParentArtifactId);
        Assert.Equal(2, Staged.Length);

        TargetIsBack();
        var third = ArtifactOf(await RunAsync("logs"));

        Assert.Equal(second.ArtifactId, third.ParentArtifactId);
        Assert.All([first, second, third], AssertIntact);
        Assert.Empty(Staged);
        Assert.Equal(1, _h.Catalog.Artifacts.Count(a => a.BackupKind == ArtifactNames.FullBackup));
    }

    [Fact]
    public async Task ARetryUploadsTheSameLogInsteadOfTakingAnother()
    {
        await RunAsync("nightly", BackupKind.Full);
        Primary.FailNext(StorageOperation.Put, StorageFaults.Permanent());

        var report = await RunAsync("logs", change: j => j.Retry = new JobRetry { Attempts = 2, Delay = TimeSpan.Zero });

        var result = Assert.Single(report.Results);
        Assert.Equal((BackupStatus.Success, 2), (result.Status, result.Attempts));
        AssertIntact(ArtifactOf(report));
        Assert.Equal(1, _h.Engine.Requests.Count(r => r.Method.Kind == BackupKind.Log));
        Assert.Empty(Staged);
    }

    [Fact]
    public async Task ALogWhoseUploadWasStoppedIsNotLost()
    {
        await RunAsync("nightly", BackupKind.Full);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(Token);
        Primary.DuringPut = (_, _, _) =>
        {
            cts.Cancel();
            return Task.CompletedTask;
        };

        var stopped = await RunAsync("logs", token: cts.Token);

        Assert.True(stopped.Cancelled);
        var held = Assert.Single(_h.Catalog.Artifacts, a => a.BackupKind == ArtifactNames.LogBackup);
        Assert.Equal(CopyState.Failed, StateOf(held));
        Assert.Single(Staged);

        Primary.DuringPut = null;
        Assert.Equal(held.ArtifactId, ArtifactOf(await RunAsync("logs")).ParentArtifactId);
        AssertIntact(held);
        Assert.Empty(Staged);
    }

    [Fact]
    public async Task ALogStoppedBeforeItsUploadIsStillFinishedAndKept()
    {
        await RunAsync("nightly", BackupKind.Full);
        _h.Options.Backup.Compression = true;
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var progress = new InlineProgress<BackupProgress>(p =>
        {
            if (p.Phase == BackupPhase.Compressing)
            {
                cts.Cancel();
            }
        });
        _h.Time.Advance(TimeSpan.FromMinutes(15));

        var stopped = await _h.CreateOrchestrator().RunAsync(new BackupRunRequest { Server = _h.Server, Job = Job("logs", BackupKind.Log) }, progress, cts.Token);

        Assert.True(stopped.Cancelled);
        var held = Assert.Single(_h.Catalog.Artifacts, a => a.BackupKind == ArtifactNames.LogBackup);
        Assert.EndsWith(ContentCompression.ZstdSuffix, Assert.Single(Staged), StringComparison.Ordinal);

        Assert.Equal(held.ArtifactId, ArtifactOf(await RunAsync("logs")).ParentArtifactId);
        AssertIntact(held);
        Assert.Empty(Staged);
    }

    [Fact]
    public async Task ALogLeftByAServiceThatDiedDuringTheUploadIsStoredByTheNextRun()
    {
        await RunAsync("nightly", BackupKind.Full);
        var held = await HeldLogAsync();
        await _h.Catalog.UpsertCopyAsync(_h.Catalog.Copy(held.ArtifactId, "primary") with { State = CopyState.Uploading, ErrorCode = null }, Token);

        await RunAsync("logs");

        AssertIntact(held);
        Assert.Empty(Staged);
    }

    [Fact]
    public async Task ALogThatOneTargetTookDoesNotStayInStaging()
    {
        _h.AddTarget("second");
        await RunAsync("nightly", BackupKind.Full);
        TargetIsDown();

        var report = await RunAsync("logs");

        Assert.Equal(BackupStatus.Partial, Assert.Single(report.Results).Status);
        Assert.Equal(CopyState.Committed, StateOf(ArtifactOf(report), "second"));
        Assert.Empty(Staged);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task AnotherJobUploadsTheLogsOnlyOfAJobThatNoLongerRuns(bool enabled, bool stored)
    {
        await RunAsync("nightly", BackupKind.Full);
        var held = await HeldLogAsync();
        _h.Server.Jobs.Single(j => j.Id == "logs").Enabled = enabled;

        await RunAsync("nightly", BackupKind.Full);

        Assert.Equal(stored ? CopyState.Committed : CopyState.Failed, StateOf(held));
        Assert.Equal(stored ? 0 : 1, Staged.Length);
    }

    [Fact]
    public async Task AHeldLogWhoseFileIsGoneMakesTheNextRunTakeAFull()
    {
        await RunAsync("nightly", BackupKind.Full);
        await HeldLogAsync();
        File.Delete(Assert.Single(Staged));

        var next = Assert.Single((await RunAsync("logs")).Results);

        Assert.Equal((ArtifactNames.FullBackup, ChainCodes.BaseFailed), (next.BackupKind, next.ChainCode));
    }

    [Fact]
    public async Task AGapFurtherBackInTheChainMakesTheNextRunTakeAFull()
    {
        await RunAsync("nightly", BackupKind.Full);
        TargetIsDown();
        var lost = ArtifactOf(await RunAsync("logs"));
        await RunAsync("logs");
        TargetIsBack();
        File.Delete(Path.Combine(_h.StagingDirectory, lost.Parts[0].Name));

        var next = Assert.Single((await RunAsync("logs")).Results);
        Assert.Equal((ArtifactNames.FullBackup, ChainCodes.BaseFailed), (next.BackupKind, next.ChainCode));

        var after = Assert.Single((await RunAsync("logs")).Results);
        Assert.Equal((ArtifactNames.LogBackup, (string?)null), (after.BackupKind, after.ChainCode));
    }

    [Fact]
    public async Task AHeldLogThatChangedOnDiskIsNeverUploaded()
    {
        await RunAsync("nightly", BackupKind.Full);
        var held = await HeldLogAsync();
        var path = Assert.Single(Staged);
        var bytes = await File.ReadAllBytesAsync(path, Token);
        bytes[0] ^= 0xFF;
        await File.WriteAllBytesAsync(path, bytes, Token);

        var next = Assert.Single((await RunAsync("logs")).Results);

        Assert.Equal(CopyState.Failed, StateOf(held));
        Assert.Equal(ChainCodes.BaseFailed, next.ChainCode);
        Assert.True(File.Exists(path));
    }

    [Fact]
    public async Task AHeldLogIsEncryptedWithTheKeyThatIsActiveWhenItIsUploaded()
    {
        await RunAsync("nightly", BackupKind.Full);
        var held = await HeldLogAsync();
        var rotated = _h.Keyring.Rotate().Id.ToString();
        Assert.NotEqual(rotated, held.KeyId);

        await RunAsync("logs");

        AssertIntact(held);
        Assert.Equal(rotated, _h.Catalog.Artifacts.Single(a => a.ArtifactId == held.ArtifactId).KeyId);
    }

    [Fact]
    public async Task WithoutAnActiveKeyTheLogStaysOnTheServer()
    {
        await RunAsync("nightly", BackupKind.Full);
        var encryptor = new BackupEncryptor(new Keyring(new InMemorySecretStore(), _h.Time), new StaticOptionsMonitor<LaganorOptions>(_h.Options));

        var report = await _h.CreateOrchestrator(encryptor: encryptor).RunAsync(new BackupRunRequest { Server = _h.Server, Job = Job("logs", BackupKind.Log) }, null, Token);

        Assert.Equal(BackupEncryptionErrors.NoActiveKey, Assert.Single(report.Results).ErrorCode);
        Assert.DoesNotContain(_h.Engine.Requests, r => r.Method.Kind == BackupKind.Log);
    }

    [Fact]
    public async Task LocalRetentionKeepsAHeldLogUntilANewerFullIsStored()
    {
        _h.Options.Retention = new RetentionOptions { LocalDays = 3, RemoteDays = 0, KeepLastPerDatabase = 1 };
        await RunAsync("nightly", BackupKind.Full);
        await HeldLogAsync();
        var path = Assert.Single(Staged);
        File.SetLastWriteTimeUtc(path, _h.Time.GetUtcNow().AddDays(-30).UtcDateTime);

        var other = _h.Server.Clone();
        other.Id = "other";
        await _h.CreateRetention().ApplyAsync(other, Token);
        await _h.CreateRetention().ApplyAsync(_h.Server, Token);
        Assert.True(File.Exists(path));

        await RunAsync("nightly", BackupKind.Full);
        await _h.CreateRetention().ApplyAsync(_h.Server, Token);
        Assert.False(File.Exists(path));
    }

    [Fact]
    public async Task TwoJobsThatStartInTheSameSecondWriteTwoFiles()
    {
        var full = await _h.CreateOrchestrator().RunAsync(new BackupRunRequest { Server = _h.Server, Job = Job("nightly", BackupKind.Full) }, null, Token);
        var weekly = await _h.CreateOrchestrator().RunAsync(new BackupRunRequest { Server = _h.Server, Job = Job("weekly", BackupKind.Full) }, null, Token);

        var names = _h.Engine.Requests.Select(r => r.FileName).ToList();
        Assert.Equal(2, names.Distinct(StringComparer.Ordinal).Count());
        Assert.Equal(names.Select(n => n[..n.IndexOf('-', StringComparison.Ordinal)]).Distinct(StringComparer.Ordinal), ["Sales_20260329_013000Z"]);
        Assert.All(new[] { full, weekly }.Select(ArtifactOf), a => Assert.Contains(a.ArtifactId[^9..], a.Parts[0].Name, StringComparison.Ordinal));
    }

    [Fact]
    public async Task DatabasesWhoseNamesDifferOnlyInLetterCaseAreBothBackedUp()
    {
        _h.Engine.Databases.Add(FakeEngine.User("SALES"));

        var all = await RunAsync("nightly", BackupKind.Full);
        var chosen = await RunAsync("nightly", BackupKind.Full, j => j.Scope = new JobScope { Mode = JobScopeMode.Chosen, Databases = ["SALES"] });

        Assert.Equal(["SALES", "Sales"], all.Results.Select(r => r.Database).Order(StringComparer.Ordinal));
        Assert.Equal("SALES", Assert.Single(chosen.Results).Database);
        Assert.Equal(["Sales"], DatabaseNames.Resolve(["sales", "gone"], ["Sales", "Hr"]));
    }
}
