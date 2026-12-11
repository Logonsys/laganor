using Laganor.Core.Backup;
using Laganor.Core.Catalog;
using Laganor.Core.Chains;
using Laganor.Core.Engines;
using Laganor.Core.Jobs;
using Laganor.Core.Tests.Fakes;
using Xunit;

namespace Laganor.Core.Tests.Backup;

public sealed class JobOrchestratorTests : IDisposable
{
    private readonly StorageHarness _h = new(FakeEngine.Chained());

    public JobOrchestratorTests()
    {
        _h.AddTarget("primary");
        _h.Engine.Databases.Add(FakeEngine.User("Sales"));
    }

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private FakeChain Chain => _h.Engine.Chains!;

    public void Dispose() => _h.Dispose();

    private static BackupJob Job(string id, BackupKind kind, Action<BackupJob>? change = null)
    {
        var job = new BackupJob { Id = id, Name = id, Kind = kind };
        change?.Invoke(job);
        return job;
    }

    private Task<BackupRunReport> RunAsync(BackupJob job, IProgress<BackupProgress>? progress = null, RunTrigger trigger = RunTrigger.Scheduled)
        => _h.CreateOrchestrator().RunAsync(new BackupRunRequest { Server = _h.Server, Job = job, Trigger = trigger }, progress, Token);

    private CatalogArtifact ArtifactOf(BackupRunReport report, string database = "Sales")
        => _h.Catalog.Artifacts.Single(a => a.ArtifactId == report.Results.Single(r => r.Database == database).ArtifactId);

    [Fact]
    public async Task ADifferentialRecordsTheFullItIsBasedOn()
    {
        var full = await RunAsync(Job("nightly", BackupKind.Full));
        var differential = await RunAsync(Job("six-hourly", BackupKind.Differential));

        var fullArtifact = ArtifactOf(full);
        var differentialArtifact = ArtifactOf(differential);
        Assert.Equal(ArtifactNames.FullBackup, fullArtifact.BackupKind);
        Assert.Equal("nightly", fullArtifact.JobId);
        Assert.False(fullArtifact.CopyOnly);
        Assert.Null(fullArtifact.ParentArtifactId);
        Assert.Equal(ArtifactNames.DifferentialBackup, differentialArtifact.BackupKind);
        Assert.Equal(fullArtifact.ArtifactId, differentialArtifact.ParentArtifactId);
        Assert.Equal("six-hourly", differentialArtifact.JobId);
        Assert.Equal(("six-hourly", "differential"), (differential.JobId, differential.JobKind));
        var result = Assert.Single(differential.Results);
        Assert.Equal(ArtifactNames.DifferentialBackup, result.BackupKind);
        Assert.Null(result.ChainCode);
        Assert.Contains(FakeChain.BaseKey, ChainArtifact.MetadataOf(differentialArtifact.EngineMetadata).Keys);
    }

    [Fact]
    public async Task ALogContinuesThePreviousLogAndTheManifestCarriesTheChain()
    {
        var full = await RunAsync(Job("nightly", BackupKind.Full));
        var log1 = await RunAsync(Job("logs", BackupKind.Log));
        var log2 = await RunAsync(Job("logs", BackupKind.Log));

        Assert.Equal(ArtifactOf(full).ArtifactId, ArtifactOf(log1).ParentArtifactId);
        Assert.Equal(ArtifactOf(log1).ArtifactId, ArtifactOf(log2).ParentArtifactId);
        var manifestKey = _h.Catalog.Copy(ArtifactOf(log2).ArtifactId, "primary").ManifestKey;
        Assert.True(_h.Bucket("primary").Contains(manifestKey));
        var check = Assert.Single(Chain.Checks, c => c.Kind == BackupKind.Log && c.Candidates.Count == 2);
        Assert.All(check.Candidates, c => Assert.True(c.Stored));
    }

    [Fact]
    public async Task ABrokenChainTakesAFullFirstWhenTheJobSaysSo()
    {
        var report = await RunAsync(Job("logs", BackupKind.Log));

        var result = Assert.Single(report.Results);
        Assert.Equal(BackupStatus.Success, result.Status);
        Assert.Equal(ArtifactNames.FullBackup, result.BackupKind);
        Assert.Equal(ChainCodes.NoBase, result.ChainCode);
        var artifact = ArtifactOf(report);
        Assert.Equal(ArtifactNames.FullBackup, artifact.BackupKind);
        Assert.False(artifact.CopyOnly);
        Assert.Equal("logs", artifact.JobId);

        var next = await RunAsync(Job("logs", BackupKind.Log));
        Assert.Equal(ArtifactNames.LogBackup, Assert.Single(next.Results).BackupKind);
        Assert.Equal(artifact.ArtifactId, ArtifactOf(next).ParentArtifactId);
    }

    [Fact]
    public async Task ABrokenChainFailsWithTheReasonWhenTheJobDoesNotTakeAFull()
    {
        var report = await RunAsync(Job("logs", BackupKind.Log, j => j.Rules.FullWhenChainBroken = false));

        var result = Assert.Single(report.Results);
        Assert.Equal(BackupStatus.Failed, result.Status);
        Assert.Equal(ChainCodes.Broken, result.ErrorCode);
        Assert.Equal(ChainCodes.NoBase, result.ChainCode);
        Assert.Empty(_h.Catalog.Artifacts);
        Assert.True(report.AnyFailed);
    }

    [Fact]
    public async Task AFullTakenOutsideLaganorBreaksTheDifferentialChain()
    {
        await RunAsync(Job("nightly", BackupKind.Full));
        Chain.TakeOutsideFull("Sales");

        var report = await RunAsync(Job("six-hourly", BackupKind.Differential));

        var result = Assert.Single(report.Results);
        Assert.Equal(ChainCodes.ForeignBackup, result.ChainCode);
        Assert.Equal(ArtifactNames.FullBackup, result.BackupKind);
    }

    [Fact]
    public async Task ALogTakenOutsideLaganorBreaksTheLogChain()
    {
        await RunAsync(Job("nightly", BackupKind.Full));
        await RunAsync(Job("logs", BackupKind.Log));
        Chain.TakeOutsideLog("Sales");

        var report = await RunAsync(Job("logs", BackupKind.Log, j => j.Rules.FullWhenChainBroken = false));

        Assert.Equal(ChainCodes.ForeignBackup, Assert.Single(report.Results).ChainCode);
    }

    [Fact]
    public async Task ADatabaseThatCannotTakeTheKindFailsUnlessTheScopeLeavesItOut()
    {
        _h.Engine.Databases.Add(FakeEngine.Simple("Temp"));
        await RunAsync(Job("nightly", BackupKind.Full));

        var all = await RunAsync(Job("logs", BackupKind.Log));
        var eligible = await RunAsync(Job("logs", BackupKind.Log, j => j.Scope = new JobScope { Mode = JobScopeMode.Eligible }));

        var temp = all.Results.Single(r => r.Database == "Temp");
        Assert.Equal(BackupStatus.Failed, temp.Status);
        Assert.Equal(BackupErrorCodes.KindNotEligible, temp.ErrorCode);
        Assert.Equal(FakeChain.SimpleCode, temp.ChainCode);
        Assert.Equal(BackupStatus.Success, all.Results.Single(r => r.Database == "Sales").Status);
        Assert.Equal(["Sales"], eligible.Results.Select(r => r.Database));
    }

    [Fact]
    public async Task ChosenDatabasesAreBackedUpEvenWhenTheSourceSelectionLeavesThemOut()
    {
        _h.Engine.Databases.Add(FakeEngine.User("Stock"));
        _h.Server.Databases.Exclude.Add("Stock");

        var report = await RunAsync(Job("stock", BackupKind.Full, j => j.Scope = new JobScope { Mode = JobScopeMode.Chosen, Databases = ["Stock"] }));

        Assert.Equal(["Stock"], report.Results.Select(r => r.Database));
    }

    [Fact]
    public async Task AFailedDatabaseIsRetriedAndTheAttemptsAreRecorded()
    {
        var calls = 0;
        _h.Engine.OnBackup = (_, _) => Interlocked.Increment(ref calls) == 1 ? throw new InvalidOperationException("first attempt fails") : Task.CompletedTask;
        var progress = new RecordingProgress<BackupProgress>();

        var report = await RunAsync(Job("nightly", BackupKind.Full, j => j.Retry = new JobRetry { Attempts = 2, Delay = TimeSpan.Zero }), progress);

        var result = Assert.Single(report.Results);
        Assert.Equal(BackupStatus.Success, result.Status);
        Assert.Equal(2, result.Attempts);
        Assert.Contains(progress.Items, p => p.Code == BackupProgressCode.Retrying && p.Attempt == 2);
    }

    [Fact]
    public async Task WithoutRetriesAFailureIsFinal()
    {
        _h.Engine.FailBackupFor.Add("Sales");

        var report = await RunAsync(Job("nightly", BackupKind.Full));

        Assert.Equal(1, Assert.Single(report.Results).Attempts);
        Assert.Single(_h.Engine.Requests);
    }

    [Fact]
    public async Task TheStopAfterLimitCancelsTheRunAndSaysWhy()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _h.Engine.OnBackup = async (_, ct) =>
        {
            started.TrySetResult();
            await Task.Delay(Timeout.Infinite, ct);
        };

        var run = RunAsync(Job("nightly", BackupKind.Full, j => j.StopAfter = TimeSpan.FromMinutes(5)));
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10), Token);
        _h.Time.Advance(TimeSpan.FromMinutes(5));
        var report = await run.WaitAsync(TimeSpan.FromSeconds(10), Token);

        Assert.True(report.Cancelled);
        Assert.Equal(BackupErrorCodes.StopAfterReached, report.StopReason);
        Assert.Equal(report.StopReason, Assert.Single(_h.History.Reports).StopReason);
    }

    [Fact]
    public async Task DatabasesRunInParallelUpToTheJobsLimit()
    {
        foreach (var name in new[] { "B", "C", "D" })
        {
            _h.Engine.Databases.Add(FakeEngine.User(name));
        }

        var running = 0;
        var peak = 0;
        var pair = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _h.Engine.OnBackup = async (_, ct) =>
        {
            var now = Interlocked.Increment(ref running);
            InterlockedMax(ref peak, now);
            if (now >= 2)
            {
                pair.TrySetResult();
            }

            await pair.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
            Interlocked.Decrement(ref running);
        };

        var report = await RunAsync(Job("nightly", BackupKind.Full, j => j.Parallelism = 2));

        Assert.Equal(4, report.SuccessCount);
        Assert.Equal(2, peak);
        Assert.Equal(["B", "C", "D", "Sales"], report.Results.Select(r => r.Database));
    }

    [Fact]
    public async Task AJobWritesOnlyToItsEnabledTargets()
    {
        _h.AddTarget("secondary");

        var report = await RunAsync(Job("nightly", BackupKind.Full, j => j.Targets =
        [
            new JobTarget { TargetId = "primary", Enabled = false },
            new JobTarget { TargetId = "secondary" },
        ]));

        Assert.Equal(["secondary"], Assert.Single(report.Results).Copies.Select(c => c.TargetId));
    }

    [Fact]
    public async Task ACopyOnlyFullDoesNotBecomeTheDifferentialBase()
    {
        var copyOnly = await RunAsync(Job("adhoc", BackupKind.Full, j => j.Rules.CopyOnly = true));
        var differential = await RunAsync(Job("six-hourly", BackupKind.Differential));

        Assert.True(ArtifactOf(copyOnly).CopyOnly);
        Assert.True(Assert.Single(_h.Engine.Requests, r => r.Method.Kind == BackupKind.Full && r.CopyOnly == true).CopyOnly);
        Assert.Equal(ChainCodes.NoBase, Assert.Single(differential.Results).ChainCode);
    }

    [Fact]
    public async Task ProgressCarriesTheJobAndTheKind()
    {
        var progress = new RecordingProgress<BackupProgress>();

        await RunAsync(Job("nightly", BackupKind.Full), progress);

        Assert.All(progress.Items, p => Assert.Equal(("nightly", "nightly"), (p.JobId, p.JobName)));
        Assert.Contains(progress.Items, p => p.Kind == ArtifactNames.FullBackup && p.Phase == BackupPhase.BackingUp);
    }

    [Fact]
    public async Task AnEngineWithoutTheKindRefusesTheJobWithItsReason()
    {
        using var plain = new StorageHarness(FakeEngine.ServerWrites());
        plain.AddTarget("primary");
        plain.Engine.Databases.Add(FakeEngine.User("Sales"));

        var report = await plain.CreateOrchestrator().RunAsync(new BackupRunRequest { Server = plain.Server, Job = Job("logs", BackupKind.Log) }, cancellationToken: Token);

        Assert.Equal(BackupRunFailure.BackupMethodUnsupported, report.Failure);
        Assert.StartsWith(EngineErrorCodes.BackupKindNotDeclared, report.FailureDetail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TwoRunsOfTheSameJobNeverOverlapButDifferentJobsMay()
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        _h.Engine.OnBackup = async (_, ct) =>
        {
            if (Interlocked.Increment(ref calls) == 1)
            {
                started.TrySetResult();
                await gate.Task.WaitAsync(ct);
            }
        };
        var first = RunAsync(Job("nightly", BackupKind.Full));
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10), Token);

        var same = await RunAsync(Job("nightly", BackupKind.Full));
        var other = await RunAsync(Job("weekly", BackupKind.Full));
        gate.TrySetResult();
        var firstReport = await first;

        Assert.Equal(BackupRunFailure.RunAlreadyInProgress, same.Failure);
        Assert.Null(other.Failure);
        Assert.Equal(1, other.SuccessCount);
        Assert.Equal(1, firstReport.SuccessCount);
    }

    private static void InterlockedMax(ref int target, int value)
    {
        int current;
        while ((current = Volatile.Read(ref target)) < value && Interlocked.CompareExchange(ref target, value, current) != current)
        {
        }
    }
}
