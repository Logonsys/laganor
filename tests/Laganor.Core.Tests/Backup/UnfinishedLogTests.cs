using Laganor.Core.Backup;
using Laganor.Core.Catalog;
using Laganor.Core.Chains;
using Laganor.Core.Configuration;
using Laganor.Core.Engines;
using Laganor.Core.Internal;
using Laganor.Core.Jobs;
using Laganor.Core.Storage;
using Laganor.Core.Tests.Fakes;
using Laganor.Storage.Contract;
using Xunit;

namespace Laganor.Core.Tests.Backup;

public sealed class UnfinishedLogTests : IDisposable
{
    private readonly StorageHarness _h = new(FakeEngine.Chained(verifies: true));

    public UnfinishedLogTests()
    {
        _h.AddTarget("primary");
        _h.Engine.Databases.Add(FakeEngine.User("Sales"));
        _h.Server.Jobs = [Job("nightly", BackupKind.Full), Job("logs", BackupKind.Log)];
    }

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private string[] Staged => Directory.GetFiles(_h.StagingDirectory);

    private int LogsTaken => _h.Engine.Requests.Count(r => r.Method.Kind == BackupKind.Log);

    public void Dispose() => _h.Dispose();

    private static BackupJob Job(string id, BackupKind kind) => new() { Id = id, Name = id, Kind = kind };

    private async Task<BackupResult> RunAsync(string jobId, BackupKind kind = BackupKind.Log, Action<BackupJob>? change = null, IProgress<BackupProgress>? progress = null, CancellationToken? token = null)
    {
        _h.Time.Advance(TimeSpan.FromMinutes(15));
        var job = Job(jobId, kind);
        change?.Invoke(job);
        return Assert.Single((await _h.CreateOrchestrator().RunAsync(new BackupRunRequest { Server = _h.Server, Job = job, Trigger = RunTrigger.Scheduled }, progress, token ?? Token)).Results);
    }

    private CatalogArtifact ArtifactOf(string? artifactId) => _h.Catalog.Artifacts.Single(a => a.ArtifactId == artifactId);

    private PendingLog Waiting() => Assert.Single(PendingLogs.Read(_h.StagingDirectory));

    private void AssertStored(string artifactId)
    {
        var copy = _h.Catalog.Copy(artifactId, "primary");
        Assert.Equal(CopyState.Committed, copy.State);
        Assert.True(_h.Bucket("primary").Contains(copy.ManifestKey));
    }

    private void AssertContinues(BackupResult result, string parentId)
    {
        Assert.Equal((BackupStatus.Success, ArtifactNames.LogBackup, null), (result.Status, result.BackupKind, result.ChainCode));
        Assert.Equal(parentId, ArtifactOf(result.ArtifactId).ParentArtifactId);
        AssertStored(result.ArtifactId!);
        Assert.Equal(1, _h.Catalog.Artifacts.Count(a => a.BackupKind == ArtifactNames.FullBackup));
        Assert.Empty(Staged);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ALogThatFailsItsVerificationIsKeptAndTheNextRunVerifiesAndStoresIt(bool compression)
    {
        _h.Options.Backup.Compression = compression;
        var full = await RunAsync("nightly", BackupKind.Full);
        _h.Engine.FailVerifyFor.Add("Sales");

        var failed = await RunAsync("logs");

        Assert.Equal((BackupStatus.Failed, BackupPhase.Verifying), (failed.Status, failed.FailedPhase));
        Assert.EndsWith("the log backup is kept and the next run finishes it", failed.ErrorDetail, StringComparison.Ordinal);
        var waiting = Waiting();
        Assert.Equal(full.ArtifactId, waiting.ParentArtifactId);
        Assert.Equal(2, Staged.Length);

        _h.Engine.FailVerifyFor.Clear();
        AssertContinues(await RunAsync("logs"), waiting.ArtifactId);
        AssertStored(waiting.ArtifactId);
        Assert.Equal(waiting.TakenUtc, ArtifactOf(waiting.ArtifactId).FinishedUtc);
        Assert.Equal(compression, ContentCompression.IsCompressed(ArtifactOf(waiting.ArtifactId).Parts[0].Name));
    }

    [Fact]
    public async Task ALogThatNeverVerifiesMakesTheNextRunTakeAFullAndGoesAfterTheLocalDays()
    {
        _h.Options.Retention = new RetentionOptions { LocalDays = 3, RemoteDays = 0, KeepLastPerDatabase = 1 };
        await RunAsync("nightly", BackupKind.Full);
        _h.Engine.FailVerifyFor.Add("Sales");
        await RunAsync("logs");
        var path = Path.Combine(_h.StagingDirectory, Waiting().FileName);
        File.SetLastWriteTimeUtc(path, _h.Time.GetUtcNow().AddDays(-30).UtcDateTime);

        await _h.CreateRetention().ApplyAsync(_h.Server, Token);
        Assert.True(File.Exists(path));

        _h.Engine.FailVerifyFor.Clear();
        _h.Engine.FailVerifyWhen = p => p == path;
        var repaired = await RunAsync("logs");
        Assert.Equal((BackupStatus.Success, ArtifactNames.FullBackup, ChainCodes.BaseFailed), (repaired.Status, repaired.BackupKind, repaired.ChainCode));
        Assert.True(File.Exists(path));

        var next = await RunAsync("logs");
        Assert.Equal((BackupStatus.Success, ArtifactNames.LogBackup, null), (next.Status, next.BackupKind, next.ChainCode));
        Assert.True(File.Exists(path));

        _h.Time.Advance(TimeSpan.FromDays(4));
        await RunAsync("logs");
        Assert.Empty(Staged);
        Assert.Contains(path, _h.Engine.Released);
    }

    [Fact]
    public async Task ALogThatIsStillOnTheServerIsCollectedByTheNextRun()
    {
        await RunAsync("nightly", BackupKind.Full);
        byte[] content = [];
        _h.Engine.ReportTakenAs = artifact =>
        {
            content = File.ReadAllBytes(artifact.Path);
            File.Delete(artifact.Path);
            return artifact with { OnServer = true };
        };
        _h.Engine.FailureAfterTaken = new EngineOperationException("staging.access-denied", "the share is not reachable");

        var failed = await RunAsync("logs");

        Assert.Equal((BackupStatus.Failed, "staging.access-denied"), (failed.Status, failed.ErrorCode));
        var waiting = Waiting();
        Assert.True(waiting.Artifact!.OnServer);

        (_h.Engine.ReportTakenAs, _h.Engine.FailureAfterTaken) = (null, null);
        _h.Engine.Collect = (request, known) =>
        {
            Assert.Equal(waiting.FileName, request.FileName);
            File.WriteAllBytes(request.AgentPath, content);
            return known! with { OnServer = false };
        };
        AssertContinues(await RunAsync("logs"), waiting.ArtifactId);
        AssertStored(waiting.ArtifactId);
    }

    [Fact]
    public async Task ALogThatStaysUnreachableMakesTheNextRunTakeAFullAndIsStillStoredLater()
    {
        await RunAsync("nightly", BackupKind.Full);
        _h.Engine.ReportTakenAs = artifact => artifact with { OnServer = true };
        _h.Engine.FailureAfterTaken = new EngineOperationException("staging.access-denied", "the share is not reachable");
        await RunAsync("logs");
        var waiting = Waiting();
        (_h.Engine.ReportTakenAs, _h.Engine.FailureAfterTaken) = (null, null);

        _h.Engine.Collect = (_, _) => throw new EngineOperationException("staging.access-denied", "the share is not reachable");
        var repaired = await RunAsync("logs");
        Assert.Equal((ArtifactNames.FullBackup, ChainCodes.BaseFailed), (repaired.BackupKind, repaired.ChainCode));

        _h.Engine.Collect = (_, known) => known! with { OnServer = false };
        var next = await RunAsync("logs");
        Assert.Equal((BackupStatus.Success, ArtifactNames.LogBackup, null), (next.Status, next.BackupKind, next.ChainCode));
        AssertStored(waiting.ArtifactId);
        Assert.Empty(Staged);
    }

    [Fact]
    public async Task WhenTheServerNeverFinishedTheInterruptedLogANewOneIsTaken()
    {
        var full = await RunAsync("nightly", BackupKind.Full);
        await PendingLogs.SaveAsync(_h.StagingDirectory, new PendingLog
        {
            ArtifactId = ArtifactKeys.NewArtifactId(_h.Time.GetUtcNow()),
            SourceId = _h.Server.Id,
            EngineId = _h.Engine.Id,
            Unit = "Sales",
            FileName = "Sales_20260329_015000Z-aaaaaaaa.trn",
            JobId = "logs",
            StartedUtc = _h.Time.GetUtcNow(),
        });
        await File.WriteAllTextAsync(Path.Combine(_h.StagingDirectory, "Sales_20260329_015000Z-aaaaaaaa.trn"), "half", Token);

        AssertContinues(await RunAsync("logs"), full.ArtifactId!);
        Assert.Single(_h.Engine.Collected);
    }

    [Fact]
    public async Task ALogWhoseServiceDiedAfterTheServerFinishedIsStillStored()
    {
        var full = await RunAsync("nightly", BackupKind.Full);
        BackupArtifact? finished = null;
        _h.Engine.ReportTakenAs = artifact => finished = artifact;
        _h.Engine.FailureAfterTaken = new IOException("the service died");
        await RunAsync("logs");
        (_h.Engine.ReportTakenAs, _h.Engine.FailureAfterTaken) = (null, null);
        var waiting = Waiting();
        await PendingLogs.SaveAsync(_h.StagingDirectory, waiting with { Artifact = null, TakenUtc = null });
        _h.Engine.Collect = (_, known) => known is null ? finished : throw new InvalidOperationException("nothing was known");

        AssertContinues(await RunAsync("logs"), waiting.ArtifactId);
        AssertStored(waiting.ArtifactId);
        Assert.Equal(full.ArtifactId, ArtifactOf(waiting.ArtifactId).ParentArtifactId);
        Assert.True(ArtifactOf(waiting.ArtifactId).FinishedUtc > waiting.StartedUtc);
    }

    [Fact]
    public async Task ALogThatWasAlreadyCompressedWhenTheServiceDiedIsStored()
    {
        _h.Options.Backup.Compression = true;
        await RunAsync("nightly", BackupKind.Full);
        _h.Engine.FailVerifyFor.Add("Sales");
        await RunAsync("logs");
        var waiting = Waiting();
        var path = Path.Combine(_h.StagingDirectory, waiting.FileName);
        var size = new FileInfo(path).Length;
        await PendingLogs.SaveAsync(_h.StagingDirectory, waiting with { DecodedSize = size });
        await ContentCompression.CompressAsync(path, Token);
        _h.Engine.FailVerifyFor.Clear();

        AssertContinues(await RunAsync("logs"), waiting.ArtifactId);
        Assert.Equal(size, ArtifactOf(waiting.ArtifactId).Parts[0].DecodedSize);
    }

    [Fact]
    public async Task ARetryFinishesTheSameLogInsteadOfTakingAnother()
    {
        var full = await RunAsync("nightly", BackupKind.Full);
        _h.Engine.FailVerifyFor.Add("Sales");
        var progress = new InlineProgress<BackupProgress>(p =>
        {
            if (p.Code == BackupProgressCode.Retrying)
            {
                _h.Engine.FailVerifyFor.Clear();
            }
        });

        var result = await RunAsync("logs", change: j => j.Retry = new JobRetry { Attempts = 2, Delay = TimeSpan.Zero }, progress: progress);

        Assert.Equal(2, result.Attempts);
        AssertContinues(result, full.ArtifactId!);
        Assert.Equal(1, LogsTaken);
    }

    [Fact]
    public async Task ARunThatIsStoppedWhileTheServerTakesTheLogKeepsWhatTheServerFinished()
    {
        await RunAsync("nightly", BackupKind.Full);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(Token);
        _h.Engine.ReportTakenAs = artifact =>
        {
            cts.Cancel();
            return artifact with { OnServer = true };
        };
        _h.Engine.FailureAfterTaken = new OperationCanceledException(cts.Token);
        _h.Time.Advance(TimeSpan.FromMinutes(15));

        var stopped = await _h.CreateOrchestrator().RunAsync(new BackupRunRequest { Server = _h.Server, Job = Job("logs", BackupKind.Log) }, null, cts.Token);

        Assert.True(stopped.Cancelled);
        var waiting = Waiting();
        (_h.Engine.ReportTakenAs, _h.Engine.FailureAfterTaken) = (null, null);
        _h.Engine.Collect = (_, known) => known! with { OnServer = false };
        AssertContinues(await RunAsync("logs"), waiting.ArtifactId);
    }

    [Fact]
    public async Task ALogIsNotTakenWhenItsStateCannotBeSaved()
    {
        await RunAsync("nightly", BackupKind.Full);
        Directory.Delete(_h.StagingDirectory, recursive: true);
        await File.WriteAllTextAsync(_h.StagingDirectory, "a file where the folder should be", Token);

        Assert.Equal(BackupStatus.Failed, (await RunAsync("logs")).Status);
        Assert.Equal(0, LogsTaken);
    }

    [Fact]
    public async Task ALogWrittenStraightToTheTargetIsKeptUntilItsManifestIsWritten()
    {
        _h.Memory.ServerWriteLocation = new ObjectStoreLocation(new Uri("https:" + new string('/', 2) + "s3.lan"), "primary", "", "", "key") { SecretAccessKey = "secret" };
        _h.Engine.WriteToTarget = (key, data) => _h.Bucket("primary").Set(key, data, _h.Time.GetUtcNow());
        _h.Server.StorageTargets = ["primary"];
        _h.Server.DirectWrite = new DirectWriteSettings { TargetId = "primary" };
        await RunAsync("nightly", BackupKind.Full);
        _h.Faults("primary").FailAlways(StorageOperation.Put, _ => StorageFaults.Permanent());

        var failed = await RunAsync("logs");

        Assert.Equal((BackupStatus.Failed, BackupErrorCodes.CopyFailed), (failed.Status, failed.ErrorCode));
        var waiting = Waiting();
        Assert.True(_h.Bucket("primary").Contains(waiting.StoredKey!));

        _h.Time.Advance(TimeSpan.FromDays(3));
        var swept = await _h.CreateMaintenance().SweepAsync("primary", new CatalogSweepOptions { DeleteOrphans = true }, Token);
        Assert.Empty(swept.OrphanObjects);
        var second = await RunAsync("logs");
        Assert.Equal(waiting.ArtifactId, ArtifactOf(second.ArtifactId).ParentArtifactId);
        Assert.Equal(2, PendingLogs.Read(_h.StagingDirectory).Count);

        _h.Faults("primary").Clear(StorageOperation.Put);
        AssertContinues(await RunAsync("logs"), second.ArtifactId!);
        AssertStored(waiting.ArtifactId);
        AssertStored(second.ArtifactId!);
        Assert.Equal(3, LogsTaken);
    }

    [Fact]
    public async Task AWaitingLogOfAnotherSourceInTheSameFolderIsLeftAlone()
    {
        var full = await RunAsync("nightly", BackupKind.Full);
        var foreign = new PendingLog { ArtifactId = "other", SourceId = "crm", EngineId = _h.Engine.Id, Unit = "Sales", FileName = "Sales_20260329_010000Z-bbbbbbbb.trn", JobId = "logs" };
        await PendingLogs.SaveAsync(_h.StagingDirectory, foreign);

        Assert.Equal(full.ArtifactId, ArtifactOf((await RunAsync("logs")).ArtifactId).ParentArtifactId);

        Assert.Equal("other", Waiting().ArtifactId);
        Assert.Empty(_h.Engine.Collected);
        await File.WriteAllTextAsync(Path.Combine(_h.StagingDirectory, "broken" + PendingLogs.Suffix), "{", Token);
        Assert.Equal("other", Waiting().ArtifactId);
    }
}
