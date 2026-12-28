using Laganor.Core.Catalog;
using Laganor.Core.Configuration;
using Laganor.Core.Engines;
using Laganor.Core.Jobs;
using Laganor.Core.Storage;
using Laganor.Core.Tests.Fakes;
using Xunit;

namespace Laganor.Core.Tests.Jobs;

public sealed class JobPlannerTests
{
    private static readonly DateTimeOffset _now = new(2026, 12, 2, 10, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset _monday = new(2026, 11, 30, 0, 0, 0, TimeSpan.Zero);

    private static BackupJob Full() => new()
    {
        Id = "nightly",
        Name = "Nightly full",
        Kind = BackupKind.Full,
        Schedule = new JobSchedule { Repeat = ScheduleRepeat.OnDays, At = new TimeOnly(3, 0) },
    };

    private static BackupJob Differential() => new()
    {
        Id = "six-hourly",
        Name = "Six-hourly differential",
        Kind = BackupKind.Differential,
        Schedule = new JobSchedule { Repeat = ScheduleRepeat.EveryHours, Interval = 6, At = TimeOnly.MinValue },
    };

    private static BackupJob Log() => new()
    {
        Id = "logs",
        Name = "Log every 15 minutes",
        Kind = BackupKind.Log,
        Schedule = new JobSchedule { Repeat = ScheduleRepeat.EveryMinutes, Interval = 15, At = TimeOnly.MinValue },
        Scope = new JobScope { Mode = JobScopeMode.Eligible },
    };

    private static List<PlanUnit> Units()
    {
        var units = Enumerable.Range(1, 10).Select(i => new PlanUnit($"Db{i:00}", 2_000_000, new Dictionary<BackupKind, string>())).ToList();
        units.Add(new PlanUnit("Archive2019", 1_000_000, new Dictionary<BackupKind, string> { [BackupKind.Log] = FakeChain.SimpleCode }));
        units.Add(new PlanUnit("ReportingTemp", 1_000_000, new Dictionary<BackupKind, string> { [BackupKind.Log] = FakeChain.SimpleCode }));
        return units;
    }

    private static List<JobRunSample> FullRuns(string jobId, int hour, TimeSpan duration, int days = 30, long uploaded = 0)
        => [.. Enumerable.Range(0, days).Select(d =>
        {
            var started = _now.Date.AddDays(-d).AddHours(hour);
            var start = new DateTimeOffset(started, TimeSpan.Zero);
            return new JobRunSample(jobId, start, start + duration, true, uploaded);
        })];

    private static PlanInput Input(
        IReadOnlyList<BackupJob>? jobs = null,
        IReadOnlyList<JobRunSample>? runs = null,
        IReadOnlyList<OtherSourcePlan>? sharing = null,
        IReadOnlyList<CatalogEntry>? committed = null,
        IReadOnlyList<PlanTarget>? targets = null)
    {
        var source = new ServerProfile
        {
            Id = "erp",
            Name = "ERP production",
            Window = new BackupWindow { From = new TimeOnly(22, 0), To = new TimeOnly(6, 0) },
            Objective = new RecoveryObjective { MaxDataLossMinutes = 15, MaxDowntimeMinutes = 60 },
        };
        var list = jobs ?? [Full(), Differential(), Log()];
        source.Jobs = [.. list];
        return new PlanInput
        {
            Source = source,
            Jobs = list,
            Units = Units(),
            UnitsLive = true,
            Runs = runs ?? FullRuns("nightly", 3, TimeSpan.FromMinutes(102)),
            Committed = committed ?? [],
            Targets = targets ?? [new PlanTarget("azure", "Azure cold", "azure-blob", true, new StorageRetentionPolicy { Days = 7, KeepLastPerUnit = 0 }, false, new StorageLockFacts(StorageLockKind.ImmutabilityPolicy, "locked", 30))],
            SharingStaging = sharing ?? [],
            Zone = TimeZoneInfo.Utc,
            NowUtc = _now,
        };
    }

    [Fact]
    public void AWeekOfTheScheduleHasEveryStartTheWindowAndTheTypicalDurations()
    {
        var week = JobPlanner.WeekOf(Input());

        Assert.Equal(_monday, week.FromUtc);
        Assert.Equal(_monday.AddDays(7), week.ToUtc);
        Assert.Equal([7, 28, 672], week.Lanes.Select(l => l.Starts.Count));
        var full = week.Lanes[0];
        Assert.Equal(TimeSpan.FromMinutes(102), full.AverageDuration);
        Assert.Equal(30, full.RunsAveraged);
        Assert.Equal(PlanBasis.History, full.DurationBasis);
        Assert.Null(week.Lanes[2].AverageDuration);
        Assert.Equal(PlanBasis.None, week.Lanes[2].DurationBasis);
        Assert.Equal(8, week.Window.Count);
        var facts = Assert.Single(week.Fulls);
        Assert.Equal(new TimeOnly(3, 0), facts.TypicalStart);
        Assert.Equal(new TimeOnly(4, 42), facts.TypicalEnd);
        Assert.Equal(TimeSpan.FromMinutes(78), facts.MarginBeforeWindowCloses);
        Assert.True(facts.StartsInsideWindow);
        Assert.True(facts.EndsInsideWindow);
    }

    [Fact]
    public void TheAverageUsesTheLastThirtySuccessfulRunsOnly()
    {
        var runs = FullRuns("nightly", 3, TimeSpan.FromMinutes(60), days: 40)
            .Select((r, i) => i < 30 ? r : r with { FinishedUtc = r.StartedUtc + TimeSpan.FromHours(10) })
            .Append(new JobRunSample("nightly", _now.AddHours(-1), _now, false, 0))
            .ToList();

        var (average, count) = JobPlanner.AverageDuration(runs, "nightly");

        Assert.Equal(TimeSpan.FromMinutes(60), average);
        Assert.Equal(30, count);
    }

    [Fact]
    public void OtherSourcesOnTheSameStagingVolumeAreShownWithTheirOverlaps()
    {
        var warehouse = new BackupJob { Id = "full", Name = "Warehouse full", Schedule = new JobSchedule { At = new TimeOnly(1, 0) } };
        var quiet = new OtherSourcePlan("warehouse", "Warehouse", [warehouse], FullRuns("full", 1, TimeSpan.FromMinutes(70)));

        var separate = JobPlanner.WeekOf(Input(sharing: [quiet]));
        var late = new BackupJob { Id = "full", Name = "Warehouse full", Schedule = new JobSchedule { At = new TimeOnly(4, 0) } };
        var overlapping = JobPlanner.WeekOf(Input(sharing: [new OtherSourcePlan("warehouse", "Warehouse", [late], FullRuns("full", 4, TimeSpan.FromMinutes(70)))]));

        var use = Assert.Single(separate.SharedStaging);
        Assert.Equal((new TimeOnly(1, 0), (TimeOnly?)new TimeOnly(2, 10)), (use.TypicalStart, use.TypicalEnd));
        Assert.Empty(separate.Overlaps);
        Assert.Equal(7, Assert.Single(separate.OtherSources).Starts.Count);
        var overlap = overlapping.Overlaps.Single(o => o.JobId == "nightly");
        Assert.Equal("warehouse", overlap.OtherSourceId);
        Assert.Equal(_monday.AddHours(4), overlap.StartUtc);
        Assert.Equal(_monday.AddHours(4).AddMinutes(42), overlap.EndUtc);
    }

    [Fact]
    public void WhatTheJobsGiveFollowsTheSchedulesAndTheRecoveryModels()
    {
        var give = JobPlanner.GiveOf(Input());

        Assert.Equal(15, give.Objective!.MaxDataLossMinutes);
        var fifteen = give.Loss.Single(g => g.WorstCaseLoss == TimeSpan.FromMinutes(15));
        Assert.Equal(10, fifteen.Databases.Count);
        var sixHours = give.Loss.Single(g => g.WorstCaseLoss == TimeSpan.FromHours(6));
        Assert.Equal(["Archive2019", "ReportingTemp"], sixHours.Databases);
        Assert.Equal(2, give.OutsideObjective.Count);
        Assert.All(give.OutsideObjective, d => Assert.Equal(FakeChain.SimpleCode, d.ReasonCode));
        Assert.Equal(new LongestRestore(1, 1, 24, "Db01"), give.LongestRestore);
        Assert.Equal(7, give.RunsPerWeek[BackupKind.Full]);
        Assert.Equal(28, give.RunsPerWeek[BackupKind.Differential]);
        Assert.Equal(672, give.RunsPerWeek[BackupKind.Log]);
    }

    [Fact]
    public void DatabasesWithoutAFullJobAreNotProtectedByDependentJobs()
    {
        var give = JobPlanner.GiveOf(Input(jobs: [Log()]));

        Assert.All(give.Databases, d => Assert.Null(d.WorstCaseLoss));
        Assert.Equal(JobPlanCodes.NoFullBase, give.Databases.First(d => d.Database == "Db01").ReasonCode);
        Assert.Equal(JobPlanCodes.NoJobCovers, give.Databases.First(d => d.Database == "Archive2019").ReasonCode);
        Assert.Null(give.LongestRestore);
    }

    [Fact]
    public void AWholeServerJobCoversEveryDatabaseAndItsLogsNeedAWholeServerFull()
    {
        var clusterFull = Full();
        clusterFull.Id = "cluster";
        clusterFull.Unit = BackupUnit.Instance;
        var clusterLog = Log();
        clusterLog.Id = "wal";
        clusterLog.Unit = BackupUnit.Instance;
        clusterLog.Scope = new JobScope { Mode = JobScopeMode.Chosen, Databases = ["Db01"] };

        var withBase = JobPlanner.GiveOf(Input(jobs: [clusterFull, clusterLog]));
        var withoutBase = JobPlanner.GiveOf(Input(jobs: [Full(), clusterLog]));

        Assert.All(withBase.Databases, d => Assert.Equal([BackupKind.Full, BackupKind.Log], d.CoveredBy));
        Assert.All(withBase.Databases, d => Assert.Equal(TimeSpan.FromMinutes(15), d.WorstCaseLoss));
        Assert.Contains(withBase.Databases, d => d.Database == "Archive2019");
        Assert.All(withoutBase.Databases, d => Assert.Equal([BackupKind.Full], d.CoveredBy));
    }

    [Fact]
    public void UploadPerWeekComesFromHistoryWhenAWeekOfItExistsAndIsAnEstimateOtherwise()
    {
        var runs = FullRuns("nightly", 3, TimeSpan.FromMinutes(102), days: 10, uploaded: 100_000);

        var give = JobPlanner.GiveOf(Input(runs: runs));

        var full = give.UploadByJob.Single(u => u.JobId == "nightly");
        Assert.Equal(PlanBasis.History, full.Basis);
        Assert.Equal(7 * 100_000, full.Bytes);
        var log = give.UploadByJob.Single(u => u.JobId == "logs");
        Assert.Equal(PlanBasis.Estimate, log.Basis);
        Assert.True(log.Bytes > 0);
        Assert.Equal(PlanBasis.Estimate, give.UploadBasis);
        Assert.Equal(give.UploadByJob.Sum(u => u.Bytes), give.UploadBytesPerWeek);
        Assert.Equal(1.0, give.UploadByJob.Sum(u => u.Share), 3);
    }

    [Fact]
    public void KeepShowsTheLockTheStoredSizeAndAProjectionFromHistory()
    {
        var committed = Units().Select((u, i) =>
        {
            var started = _now.AddDays(-1).AddMinutes(i);
            var id = ArtifactKeys.NewArtifactId(started);
            return new CatalogEntry(
                new CatalogArtifact { ArtifactId = id, SourceId = "erp", EngineId = "e", Unit = u.Name, JobId = "nightly", StartedUtc = started },
                new CatalogCopy { ArtifactId = id, TargetId = "azure", State = CopyState.Committed, CiphertextSize = 1000 });
        }).ToList();
        var targets = new List<PlanTarget>
        {
            new("azure", "Azure cold", "azure-blob", true, new StorageRetentionPolicy { Days = 7, KeepLastPerUnit = 0 }, false, new StorageLockFacts(StorageLockKind.ImmutabilityPolicy, "locked", 30)),
            new("s3", "Archive S3", "s3", true, StorageRetentionPolicy.Tiered(0, 0, 12, 0), false, null),
        };
        var full = Full();
        full.Targets = [new JobTarget { TargetId = "azure" }, new JobTarget { TargetId = "s3", Enabled = false }];

        var keep = JobPlanner.KeepOf(Input(jobs: [full], committed: committed, targets: targets), full);

        var azure = keep.Targets.Single(t => t.TargetId == "azure");
        Assert.True(azure.WriteHere);
        Assert.Equal(12_000, azure.StoredBytes);
        Assert.Equal(7, azure.ProjectedRestorePoints);
        Assert.Equal(7 * 12_000, azure.ProjectedBytes);
        Assert.Equal(PlanBasis.HistoryAverage, azure.ProjectionBasis);
        Assert.Equal(30, azure.Lock!.Days);
        Assert.Equal(_now.AddDays(-1), azure.OldestPointUtc);
        var s3 = keep.Targets.Single(t => t.TargetId == "s3");
        Assert.True(s3.UsedByJob);
        Assert.False(s3.WriteHere);
        Assert.Null(s3.ProjectedBytes);
        Assert.Equal(0, s3.StoredBytes);
    }

    [Fact]
    public void KeepNamesTheTargetsOwnRuleNextToTheRuleOfTheJob()
    {
        var targets = new List<PlanTarget>
        {
            new("drive", "Google Drive", "google-drive", true, new StorageRetentionPolicy { Days = 30, KeepLastPerUnit = 1 }, false, null),
            new("nas", "NAS", "folder", true, new StorageRetentionPolicy { Days = 7, KeepLastPerUnit = 1 }, false, null),
        };
        var full = Full();
        full.Targets = [new JobTarget { TargetId = "drive", Retention = new StorageRetentionPolicy { Days = 60, KeepLastPerUnit = 1 } }, new JobTarget { TargetId = "nas" }];

        var keep = JobPlanner.KeepOf(Input(jobs: [full], targets: targets), full);

        var drive = keep.Targets.Single(t => t.TargetId == "drive");
        Assert.Equal("job", drive.PolicySource);
        Assert.Equal(60, drive.Policy!.Days);
        Assert.Equal(30, drive.TargetPolicy!.Days);
        var nas = keep.Targets.Single(t => t.TargetId == "nas");
        Assert.Equal("target", nas.PolicySource);
        Assert.Equal(7, nas.TargetPolicy!.Days);
    }

    [Fact]
    public void ADependentJobIsProjectedPerKeptFullOfItsTarget()
    {
        var full = Full();
        var log = Log();

        var keep = JobPlanner.KeepOf(Input(jobs: [full, log]), log);

        var azure = Assert.Single(keep.Targets);
        Assert.Equal(7 * 96, azure.ProjectedRestorePoints);
        Assert.Equal(PlanBasis.Estimate, azure.ProjectionBasis);
        Assert.True(azure.ProjectedBytes > 0);
    }

    [Fact]
    public void FullsThatKeptLogsStillNeedAreCounted()
    {
        var weekly = new JobSchedule { Repeat = ScheduleRepeat.OnDays, Days = [DayOfWeek.Sunday], At = new TimeOnly(3, 0) };
        var policy = new StorageRetentionPolicy { Days = 3, KeepLastPerUnit = 1 };
        var logs = new DependentStarts(Log().Schedule, new StorageRetentionPolicy { Days = 14, KeepLastPerUnit = 1 });

        Assert.Equal(1, JobPlanner.KeptCount(weekly, policy, TimeZoneInfo.Utc, _now));
        Assert.Equal(3, JobPlanner.KeptCount(weekly, policy, TimeZoneInfo.Utc, _now, [logs]));
    }

    [Fact]
    public void AChosenDatabaseIsNotMistakenForOneThatDiffersOnlyInLetterCase()
    {
        List<PlanUnit> units = [new("Orders", 1, new Dictionary<BackupKind, string>()), new("orders", 1, new Dictionary<BackupKind, string>())];
        var job = Full();
        job.Scope = new JobScope { Mode = JobScopeMode.Chosen, Databases = ["orders"] };

        Assert.Equal(["orders"], JobPlanner.UnitsFor(job, units).Select(u => u.Name));
        job.Scope.Databases = ["ORDERS"];
        Assert.Equal(2, JobPlanner.UnitsFor(job, units).Count);
    }

    [Fact]
    public void TieredPoliciesKeepOnePointPerBucket()
    {
        var kept = JobPlanner.KeptCount(Full().Schedule, StorageRetentionPolicy.Tiered(7, 5, 12, 0), TimeZoneInfo.Utc, _now);

        Assert.InRange(kept, 7 + 3, 7 + 5 + 12);
    }

    [Theory]
    [InlineData(1, 7)]
    [InlineData(2, 14)]
    [InlineData(4, 28)]
    [InlineData(6, 28)]
    public void TheDailyRowCountsItsBackupsPerDayAndTheWholeOfToday(int perDay, int expected)
    {
        var schedule = new JobSchedule { Repeat = ScheduleRepeat.EveryHours, Interval = 6, At = TimeOnly.MinValue };

        Assert.Equal(expected, JobPlanner.KeptCount(schedule, StorageRetentionPolicy.Tiered(7, 0, 0, 0, perDay), TimeZoneInfo.Utc, _now));
    }

    [Fact]
    public void AnAlertIsRaisedOnlyWhenTheThresholdPassedSinceTheLastSuccessOrTheCreation()
    {
        var job = Full();
        job.AlertAfter = TimeSpan.FromHours(26);

        Assert.Null(JobAlerts.Evaluate(job, _now.AddHours(-25), _now.AddDays(-10), _now));
        Assert.Equal(JobAlerts.NoRecentSuccess, JobAlerts.Evaluate(job, _now.AddHours(-27), _now.AddDays(-10), _now)!.Code);
        Assert.Null(JobAlerts.Evaluate(job, null, _now.AddHours(-1), _now));
        Assert.NotNull(JobAlerts.Evaluate(job, null, _now.AddDays(-2), _now));
        job.Enabled = false;
        Assert.Null(JobAlerts.Evaluate(job, null, _now.AddDays(-2), _now));
    }

    [Fact]
    public void AMissedStartStaysOpenUntilABackupThatStartedAfterItSucceeds()
    {
        var job = Full();
        var skipped = _now.AddHours(-2);

        Assert.Null(JobAlerts.MissedStart(job, null, null, null));
        Assert.Equal((JobAlerts.StartTooLate, skipped), (JobAlerts.MissedStart(job, skipped, JobAlerts.StartTooLate, null)!.Code, JobAlerts.MissedStart(job, skipped, JobAlerts.StartTooLate, null)!.ScheduledUtc));
        Assert.NotNull(JobAlerts.MissedStart(job, skipped, JobAlerts.PreviousRunRunning, skipped.AddMinutes(-1)));
        Assert.Null(JobAlerts.MissedStart(job, skipped, JobAlerts.StartTooLate, skipped));
        Assert.Null(JobAlerts.MissedStart(job, skipped, JobAlerts.StartTooLate, skipped.AddMinutes(5)));
        Assert.Null(JobAlerts.MissedStart(job, skipped, JobAlerts.StartTooLate, null, sourceEnabled: false));
        job.Enabled = false;
        Assert.Null(JobAlerts.MissedStart(job, skipped, JobAlerts.StartTooLate, null));
    }
}
