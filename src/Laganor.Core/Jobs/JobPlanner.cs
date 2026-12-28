using Laganor.Core.Catalog;
using Laganor.Core.Configuration;
using Laganor.Core.Engines;
using Laganor.Core.Retention;
using Laganor.Core.Storage;

namespace Laganor.Core.Jobs;

public enum PlanBasis
{
    History,
    HistoryAverage,
    Estimate,
    None,
}

public sealed record PlanUnit(string Name, long SizeBytes, IReadOnlyDictionary<BackupKind, string> Ineligible)
{
    public string? IneligibleReason(BackupKind kind) => Ineligible.TryGetValue(kind, out var reason) ? reason : null;
}

public sealed record JobRunSample(string JobId, DateTimeOffset StartedUtc, DateTimeOffset? FinishedUtc, bool Succeeded, long UploadedBytes);

public sealed record DependentStarts(JobSchedule Schedule, StorageRetentionPolicy Policy);

public sealed record PlanTarget(
    string Id,
    string Name,
    string Kind,
    bool Enabled,
    StorageRetentionPolicy Policy,
    bool PolicyIsDefault,
    StorageLockFacts? Lock);

public sealed record StorageLockFacts(StorageLockKind Kind, string Mode, int Days);

public sealed record OtherSourcePlan(string SourceId, string SourceName, IReadOnlyList<BackupJob> Jobs, IReadOnlyList<JobRunSample> Runs);

public sealed record PlanInput
{
    public required ServerProfile Source { get; init; }

    public required IReadOnlyList<BackupJob> Jobs { get; init; }

    public required IReadOnlyList<PlanUnit> Units { get; init; }

    public bool UnitsLive { get; init; }

    public IReadOnlyList<JobRunSample> Runs { get; init; } = [];

    public IReadOnlyList<CatalogEntry> Committed { get; init; } = [];

    public IReadOnlyList<PlanTarget> Targets { get; init; } = [];

    public IReadOnlyList<string> SourceTargetIds { get; init; } = [];

    public IReadOnlyList<OtherSourcePlan> SharingStaging { get; init; } = [];

    public required TimeZoneInfo Zone { get; init; }

    public required DateTimeOffset NowUtc { get; init; }

    public bool ScheduleEnabled { get; init; } = true;
}

public sealed record WeekLane(
    string SourceId,
    string SourceName,
    string JobId,
    string JobName,
    BackupKind Kind,
    IReadOnlyList<DateTimeOffset> Starts,
    TimeSpan? AverageDuration,
    int RunsAveraged,
    PlanBasis DurationBasis);

public sealed record FullJobFacts(
    string JobId,
    string JobName,
    TimeOnly? TypicalStart,
    TimeOnly? TypicalEnd,
    TimeSpan? MarginBeforeWindowCloses,
    bool? StartsInsideWindow,
    bool? EndsInsideWindow);

public sealed record StagingUse(string SourceId, string SourceName, string JobId, string JobName, TimeOnly TypicalStart, TimeOnly? TypicalEnd);

public sealed record LaneOverlap(
    string JobId,
    string JobName,
    string OtherSourceId,
    string OtherSourceName,
    string OtherJobId,
    string OtherJobName,
    DateTimeOffset StartUtc,
    DateTimeOffset EndUtc);

public sealed record WeekPlan(
    DateTimeOffset FromUtc,
    DateTimeOffset ToUtc,
    IReadOnlyList<WeekLane> Lanes,
    IReadOnlyList<TimeRange> Window,
    IReadOnlyList<WeekLane> OtherSources,
    IReadOnlyList<FullJobFacts> Fulls,
    IReadOnlyList<StagingUse> SharedStaging,
    IReadOnlyList<LaneOverlap> Overlaps);

public sealed record TargetKeepPlan(
    string TargetId,
    string TargetName,
    string Kind,
    bool TargetEnabled,
    bool UsedByJob,
    bool WriteHere,
    StorageRetentionPolicy? Policy,
    string PolicySource,
    StorageRetentionPolicy? TargetPolicy,
    StorageLockFacts? Lock,
    long StoredBytes,
    long? ProjectedBytes,
    PlanBasis ProjectionBasis,
    int? ProjectedRestorePoints,
    DateTimeOffset? OldestPointUtc);

public sealed record JobKeepPlan(string JobId, IReadOnlyList<TargetKeepPlan> Targets);

public sealed record DatabaseLoss(
    string Database,
    TimeSpan? WorstCaseLoss,
    IReadOnlyList<BackupKind> CoveredBy,
    bool? WithinObjective,
    string? ReasonCode);

public sealed record LossGroup(TimeSpan? WorstCaseLoss, IReadOnlyList<string> Databases);

public sealed record LongestRestore(int Fulls, int Differentials, int Logs, string? Database);

public sealed record JobUpload(string JobId, string JobName, BackupKind Kind, long Bytes, PlanBasis Basis, double Share);

public sealed record GivePlan(
    RecoveryObjective? Objective,
    IReadOnlyList<DatabaseLoss> Databases,
    IReadOnlyList<LossGroup> Loss,
    IReadOnlyList<DatabaseLoss> OutsideObjective,
    LongestRestore? LongestRestore,
    IReadOnlyDictionary<BackupKind, int> RunsPerWeek,
    long UploadBytesPerWeek,
    PlanBasis UploadBasis,
    IReadOnlyList<JobUpload> UploadByJob,
    bool UnitsLive);

public sealed record SchedulePlan(WeekPlan Week, IReadOnlyList<JobKeepPlan> Keep, GivePlan Give);

public static class JobPlanCodes
{
    public const string NoJobCovers = "job.no-job-covers";
    public const string ScheduleTooSparse = "job.schedule-too-sparse";
    public const string NoFullBase = "job.no-full-base";
    public const string JobDisabled = "job.disabled";
}

public static class JobPlanner
{
    public const int DurationSampleSize = 30;
    public const double FullCompressionEstimate = 0.5;
    public const double DifferentialShareEstimate = 0.1;
    public const double LogShareEstimatePerHour = 0.005;
    public const int MaxSimulationDays = 3660;
    private const int FullLookbackDays = 62;
    public static readonly TimeSpan Week = TimeSpan.FromDays(7);

    public static SchedulePlan Evaluate(PlanInput input)
    {
        ArgumentNullException.ThrowIfNull(input);
        return new SchedulePlan(WeekOf(input), [.. input.Jobs.Select(j => KeepOf(input, j))], GiveOf(input));
    }

    public static (TimeSpan? Average, int Count) AverageDuration(IEnumerable<JobRunSample> runs, string jobId)
    {
        ArgumentNullException.ThrowIfNull(runs);
        var durations = runs
            .Where(r => string.Equals(r.JobId, jobId, StringComparison.Ordinal) && r.FinishedUtc is not null && r.Succeeded)
            .OrderByDescending(r => r.StartedUtc)
            .Take(DurationSampleSize)
            .Select(r => r.FinishedUtc!.Value - r.StartedUtc)
            .ToList();
        return durations.Count == 0 ? (null, 0) : (TimeSpan.FromTicks((long)durations.Average(d => d.Ticks)), durations.Count);
    }

    public static WeekPlan WeekOf(PlanInput input)
    {
        ArgumentNullException.ThrowIfNull(input);
        var from = LocalTime.StartOfWeek(input.NowUtc, input.Zone);
        var to = from + Week;
        var lanes = input.Jobs.Select(j => Lane(input.Source.Id, input.Source.DisplayName, j, input.Runs, input.Zone, from, to, input.ScheduleEnabled)).ToList();
        var others = input.SharingStaging
            .SelectMany(o => o.Jobs.Select(j => Lane(o.SourceId, o.SourceName, j, o.Runs, input.Zone, from, to, input.ScheduleEnabled)))
            .Where(l => l.Starts.Count > 0)
            .ToList();
        var window = input.Source.Window?.Spans(from, to, input.Zone) ?? [];
        var fulls = new List<FullJobFacts>();
        foreach (var lane in lanes.Where(l => l.Kind == BackupKind.Full))
        {
            if (lane.Starts.Count == 0)
            {
                fulls.Add(new FullJobFacts(lane.JobId, lane.JobName, null, null, null, null, null));
                continue;
            }

            var first = lane.Starts[0];
            var start = TimeOnly.FromDateTime(LocalTime.ToLocal(first, input.Zone));
            TimeOnly? end = lane.AverageDuration is { } duration ? TimeOnly.FromDateTime(LocalTime.ToLocal(first + duration, input.Zone)) : null;
            TimeSpan? margin = null;
            bool? startsInside = null;
            bool? endsInside = null;
            if (input.Source.Window is { IsValid: true } backupWindow)
            {
                startsInside = backupWindow.Contains(first, input.Zone);
                if (lane.AverageDuration is { } length)
                {
                    var closes = backupWindow.ClosesAfter(first, input.Zone);
                    endsInside = closes is { } close && first + length <= close;
                    margin = closes is { } closing ? closing - (first + length) : null;
                }
            }

            fulls.Add(new FullJobFacts(lane.JobId, lane.JobName, start, end, margin, startsInside, endsInside));
        }

        var shared = others
            .Select(l => new StagingUse(
                l.SourceId,
                l.SourceName,
                l.JobId,
                l.JobName,
                TimeOnly.FromDateTime(LocalTime.ToLocal(l.Starts[0], input.Zone)),
                l.AverageDuration is { } d ? TimeOnly.FromDateTime(LocalTime.ToLocal(l.Starts[0] + d, input.Zone)) : null))
            .ToList();
        var overlaps = new List<LaneOverlap>();
        foreach (var lane in lanes.Where(l => l.AverageDuration is not null))
        {
            foreach (var other in others.Where(o => o.AverageDuration is not null))
            {
                var hit = FirstOverlap(lane, other);
                if (hit is not null)
                {
                    overlaps.Add(new LaneOverlap(lane.JobId, lane.JobName, other.SourceId, other.SourceName, other.JobId, other.JobName, hit.Start, hit.End));
                }
            }
        }

        return new WeekPlan(from, to, lanes, window, others, fulls, shared, overlaps);
    }

    public static JobKeepPlan KeepOf(PlanInput input, BackupJob job)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(job);
        var targets = new List<TargetKeepPlan>();
        var usedIds = job.Targets.Count > 0
            ? job.Targets.Select(t => t.TargetId).ToHashSet(StringComparer.Ordinal)
            : input.SourceTargetIds.Count > 0
                ? input.SourceTargetIds.ToHashSet(StringComparer.Ordinal)
                : input.Targets.Where(t => t.Enabled).Select(t => t.Id).ToHashSet(StringComparer.Ordinal);
        foreach (var target in input.Targets)
        {
            var jobTarget = job.TargetFor(target.Id);
            var used = usedIds.Contains(target.Id);
            var writeHere = used && target.Enabled && (jobTarget?.Enabled ?? true);
            var policy = jobTarget?.Retention ?? target.Policy;
            var policySource = jobTarget?.Retention is not null ? "job" : target.PolicyIsDefault ? "default" : "target";
            var mine = input.Committed
                .Where(e => string.Equals(e.Copy.TargetId, target.Id, StringComparison.Ordinal)
                            && string.Equals(e.Artifact.JobId, job.Id, StringComparison.Ordinal))
                .ToList();
            var stored = mine.Sum(e => e.Copy.CiphertextSize);
            DateTimeOffset? oldest = mine.Count == 0 ? null : mine.Min(e => e.Artifact.StartedUtc);
            long? projected = null;
            int? points = null;
            var basis = PlanBasis.None;
            if (writeHere)
            {
                (projected, points, basis) = Project(input, job, target.Id, policy);
            }

            targets.Add(new TargetKeepPlan(
                target.Id,
                target.Name,
                target.Kind,
                target.Enabled,
                used,
                writeHere,
                used ? policy : null,
                policySource,
                used ? target.Policy : null,
                target.Lock,
                stored,
                projected,
                basis,
                points,
                oldest));
        }

        return new JobKeepPlan(job.Id, targets);
    }

    public static GivePlan GiveOf(PlanInput input)
    {
        ArgumentNullException.ThrowIfNull(input);
        var from = LocalTime.StartOfWeek(input.NowUtc, input.Zone);
        var to = from + Week;
        var enabled = input.ScheduleEnabled ? input.Jobs.Where(j => j.Enabled).ToList() : [];
        var starts = enabled.ToDictionary(j => j.Id, j => JobScheduleEvaluator.Between(j.Schedule, input.Zone, from, to + Week), StringComparer.Ordinal);
        var scopes = enabled.ToDictionary(j => j.Id, j => ScopeOf(j, input.Units), StringComparer.Ordinal);
        var databases = new List<DatabaseLoss>();
        LongestRestore? longest = null;
        var objective = input.Source.Objective?.MaxDataLossMinutes is { } minutes ? TimeSpan.FromMinutes(minutes) : (TimeSpan?)null;
        foreach (var unit in input.Units.OrderBy(u => u.Name, StringComparer.OrdinalIgnoreCase))
        {
            var covering = enabled.Where(j => Covers(j, unit, scopes[j.Id])).ToList();
            var fullJobs = covering.Where(j => j.Kind == BackupKind.Full).ToList();
            var dependents = covering.Where(j => j.Kind != BackupKind.Full && fullJobs.Any(f => f.Unit == j.Unit)).ToList();
            var useful = fullJobs.Concat(dependents).ToList();
            var instants = useful.SelectMany(j => starts[j.Id]).Distinct().Order().ToList();
            TimeSpan? loss = MaxGap(instants, from, to);
            string? reason = null;
            if (useful.Count == 0)
            {
                reason = covering.Count > 0 ? JobPlanCodes.NoFullBase : JobPlanCodes.NoJobCovers;
            }
            else
            {
                var blocked = enabled
                    .Where(j => j.Kind != BackupKind.Full && j.Unit == BackupUnit.Database && InScope(unit, scopes[j.Id]) && unit.IneligibleReason(j.Kind) is not null)
                    .Select(j => unit.IneligibleReason(j.Kind))
                    .FirstOrDefault();
                reason = blocked;
            }

            bool? within = objective is { } limit ? loss is { } value && value <= limit : null;
            if (within == false && reason is null)
            {
                reason = loss is null ? JobPlanCodes.NoJobCovers : JobPlanCodes.ScheduleTooSparse;
            }

            databases.Add(new DatabaseLoss(unit.Name, loss, [.. useful.Select(j => j.Kind).Distinct().Order()], within, within == false || loss is null ? reason : null));

            if (fullJobs.Count > 0)
            {
                var restore = RestoreCounts(fullJobs, dependents, starts, from, to);
                if (longest is null || restore.Total > longest.Fulls + longest.Differentials + longest.Logs)
                {
                    longest = new LongestRestore(restore.Fulls, restore.Differentials, restore.Logs, unit.Name);
                }
            }
        }

        var groups = databases
            .GroupBy(d => d.WorstCaseLoss)
            .OrderBy(g => g.Key ?? TimeSpan.MaxValue)
            .Select(g => new LossGroup(g.Key, [.. g.Select(d => d.Database)]))
            .ToList();
        var outside = databases.Where(d => d.WithinObjective == false || (objective is not null && d.WorstCaseLoss is null)).ToList();
        var runs = new Dictionary<BackupKind, int> { [BackupKind.Full] = 0, [BackupKind.Differential] = 0, [BackupKind.Log] = 0 };
        foreach (var job in enabled)
        {
            runs[job.Kind] = runs.GetValueOrDefault(job.Kind) + starts[job.Id].Count(s => s < to);
        }

        var uploads = enabled.Select(j => UploadOf(input, j, starts[j.Id].Count(s => s < to))).ToList();
        var total = uploads.Sum(u => u.Bytes);
        uploads = [.. uploads.Select(u => u with { Share = total == 0 ? 0 : (double)u.Bytes / total })];
        var basis = uploads.Count == 0
            ? PlanBasis.None
            : uploads.All(u => u.Basis == PlanBasis.History) ? PlanBasis.History : uploads.Any(u => u.Basis == PlanBasis.Estimate) ? PlanBasis.Estimate : PlanBasis.HistoryAverage;
        return new GivePlan(input.Source.Objective, databases, groups, outside, longest, runs, total, basis, uploads, input.UnitsLive);
    }

    private static IReadOnlySet<string>? ScopeOf(BackupJob job, IReadOnlyList<PlanUnit> units)
        => job.Unit != BackupUnit.Instance && job.Scope.Mode == JobScopeMode.Chosen
            ? DatabaseNames.Resolve(job.Scope.Databases, units.Select(u => u.Name))
            : null;

    private static bool InScope(PlanUnit unit, IReadOnlySet<string>? scope) => scope is null || scope.Contains(unit.Name);

    private static bool Covers(BackupJob job, PlanUnit unit, IReadOnlySet<string>? scope)
        => InScope(unit, scope) && (job.Unit == BackupUnit.Instance || unit.IneligibleReason(job.Kind) is null);

    public static IReadOnlyList<PlanUnit> UnitsFor(BackupJob job, IReadOnlyList<PlanUnit> units)
    {
        ArgumentNullException.ThrowIfNull(job);
        ArgumentNullException.ThrowIfNull(units);
        var scope = ScopeOf(job, units);
        return job.Scope.Mode == JobScopeMode.All ? units : [.. units.Where(u => Covers(job, u, scope))];
    }

    private static WeekLane Lane(string sourceId, string sourceName, BackupJob job, IReadOnlyList<JobRunSample> runs, TimeZoneInfo zone, DateTimeOffset from, DateTimeOffset to, bool scheduleEnabled)
    {
        var starts = job.Enabled && scheduleEnabled ? JobScheduleEvaluator.Between(job.Schedule, zone, from, to) : [];
        var (average, count) = AverageDuration(runs, job.Id);
        return new WeekLane(sourceId, sourceName, job.Id, job.DisplayName, job.Kind, starts, average, count, average is null ? PlanBasis.None : PlanBasis.History);
    }

    private static TimeRange? FirstOverlap(WeekLane lane, WeekLane other)
    {
        var mine = lane.Starts.Select(s => new TimeRange(s, s + (lane.AverageDuration ?? TimeSpan.FromMinutes(1)))).ToList();
        foreach (var range in other.Starts.Select(s => new TimeRange(s, s + (other.AverageDuration ?? TimeSpan.FromMinutes(1)))))
        {
            var hit = mine.FirstOrDefault(m => m.Overlaps(range));
            if (hit is not null)
            {
                var start = hit.Start > range.Start ? hit.Start : range.Start;
                var end = hit.End < range.End ? hit.End : range.End;
                return new TimeRange(start, end);
            }
        }

        return null;
    }

    private static TimeSpan? MaxGap(List<DateTimeOffset> instants, DateTimeOffset from, DateTimeOffset to)
    {
        var inWeek = instants.Where(i => i >= from && i < to).ToList();
        if (inWeek.Count == 0)
        {
            return null;
        }

        var next = instants.FirstOrDefault(i => i >= to);
        var wrap = next == default ? inWeek[0] + Week : next;
        var gaps = inWeek.Zip(inWeek.Skip(1).Append(wrap), (a, b) => b - a);
        return gaps.Max();
    }

    private static (int Fulls, int Differentials, int Logs, int Total) RestoreCounts(
        List<BackupJob> fulls,
        List<BackupJob> dependents,
        Dictionary<string, IReadOnlyList<DateTimeOffset>> starts,
        DateTimeOffset from,
        DateTimeOffset to)
    {
        var fullStarts = fulls.SelectMany(j => starts[j.Id]).Distinct().Order().ToList();
        var differentialStarts = dependents.Where(j => j.Kind == BackupKind.Differential).SelectMany(j => starts[j.Id]).Distinct().Order().ToList();
        var logStarts = dependents.Where(j => j.Kind == BackupKind.Log).SelectMany(j => starts[j.Id]).Distinct().Order().ToList();
        var bases = fullStarts.Concat(differentialStarts).Distinct().Order().ToList();
        var maxLogs = 0;
        for (var i = 0; i < bases.Count; i++)
        {
            if (bases[i] >= to)
            {
                break;
            }

            var end = i + 1 < bases.Count ? bases[i + 1] : bases[i] + Week;
            var between = logStarts.Count(l => l > bases[i] && l <= end);
            maxLogs = Math.Max(maxLogs, between);
        }

        var differentials = differentialStarts.Any(d => d >= from && d < to) ? 1 : 0;
        return (1, differentials, maxLogs, 1 + differentials + maxLogs);
    }

    private static (long? Bytes, int? Points, PlanBasis Basis) Project(PlanInput input, BackupJob job, string targetId, StorageRetentionPolicy policy)
    {
        var units = UnitsFor(job, input.Units);
        var (perRun, sizeBasis) = PerRunBytes(input, job, units);
        if (job.Kind == BackupKind.Full)
        {
            var kept = KeptCount(job.Schedule, policy, input.Zone, input.NowUtc, DependentsOf(input, job, targetId));
            return (kept * perRun, kept, sizeBasis == PlanBasis.History ? PlanBasis.HistoryAverage : PlanBasis.Estimate);
        }

        var root = RootJob(input, targetId);
        if (root is null)
        {
            var alone = KeptCount(job.Schedule, policy, input.Zone, input.NowUtc);
            return (alone * perRun, alone, PlanBasis.Estimate);
        }

        var segments = KeptCount(root.Schedule, PolicyOf(input, root, targetId), input.Zone, input.NowUtc, DependentsOf(input, root, targetId));
        var rootRuns = Math.Max(1, JobScheduleEvaluator.Between(root.Schedule, input.Zone, input.NowUtc, input.NowUtc + Week).Count);
        var mineRuns = JobScheduleEvaluator.Between(job.Schedule, input.Zone, input.NowUtc, input.NowUtc + Week).Count;
        var perSegment = (double)mineRuns / rootRuns;
        var count = (int)Math.Round(segments * perSegment, MidpointRounding.AwayFromZero);
        return ((long)(segments * perSegment * perRun), count, sizeBasis == PlanBasis.History ? PlanBasis.HistoryAverage : PlanBasis.Estimate);
    }

    private static BackupJob? RootJob(PlanInput input, string targetId)
        => input.Jobs
            .Where(j => j.Enabled && j.Kind == BackupKind.Full && WritesTo(input, j, targetId))
            .OrderByDescending(j => JobScheduleEvaluator.Between(j.Schedule, input.Zone, input.NowUtc, input.NowUtc + Week).Count)
            .FirstOrDefault();

    private static StorageRetentionPolicy PolicyOf(PlanInput input, BackupJob job, string targetId)
        => job.TargetFor(targetId)?.Retention ?? input.Targets.First(t => t.Id == targetId).Policy;

    private static List<DependentStarts> DependentsOf(PlanInput input, BackupJob full, string targetId)
        => RootJob(input, targetId)?.Id != full.Id
            ? []
            : [.. input.Jobs
                .Where(j => j.Enabled && j.Kind != BackupKind.Full && j.Unit == full.Unit && WritesTo(input, j, targetId))
                .Select(j => new DependentStarts(j.Schedule, PolicyOf(input, j, targetId)))];

    private static bool WritesTo(PlanInput input, BackupJob job, string targetId)
    {
        if (job.Targets.Count > 0)
        {
            return job.Targets.Any(t => t.Enabled && string.Equals(t.TargetId, targetId, StringComparison.Ordinal));
        }

        return input.SourceTargetIds.Count == 0 || input.SourceTargetIds.Contains(targetId, StringComparer.Ordinal);
    }

    private static (long Bytes, PlanBasis Basis) PerRunBytes(PlanInput input, BackupJob job, IReadOnlyList<PlanUnit> units)
    {
        var history = input.Committed
            .Where(e => string.Equals(e.Artifact.JobId, job.Id, StringComparison.Ordinal))
            .GroupBy(e => e.Artifact.ArtifactId, StringComparer.Ordinal)
            .Select(g => g.First())
            .GroupBy(e => e.Artifact.Unit, StringComparer.Ordinal)
            .ToDictionary(
                g => g.Key,
                g => (long)g.OrderByDescending(e => e.Artifact.StartedUtc).Take(DurationSampleSize).Average(e => e.Copy.CiphertextSize),
                StringComparer.Ordinal);
        long total = 0;
        var estimated = false;
        foreach (var unit in units)
        {
            if (history.TryGetValue(unit.Name, out var average))
            {
                total += average;
                continue;
            }

            estimated = true;
            total += EstimateBytes(job, unit.SizeBytes);
        }

        return (total, estimated || units.Count == 0 ? PlanBasis.Estimate : PlanBasis.History);
    }

    private static long EstimateBytes(BackupJob job, long databaseBytes) => job.Kind switch
    {
        BackupKind.Full => (long)(databaseBytes * FullCompressionEstimate),
        BackupKind.Differential => (long)(databaseBytes * FullCompressionEstimate * DifferentialShareEstimate),
        _ => (long)(databaseBytes * FullCompressionEstimate * LogShareEstimatePerHour * Math.Max(job.Schedule.Step.TotalHours, 1.0 / 60)),
    };

    private static JobUpload UploadOf(PlanInput input, BackupJob job, int runsPerWeek)
    {
        var recent = input.Runs
            .Where(r => string.Equals(r.JobId, job.Id, StringComparison.Ordinal))
            .OrderByDescending(r => r.StartedUtc)
            .ToList();
        var weekAgo = input.NowUtc - Week;
        var oldest = recent.Count == 0 ? (DateTimeOffset?)null : recent.Min(r => r.StartedUtc);
        if (oldest is { } first && first <= weekAgo)
        {
            var bytes = recent.Where(r => r.StartedUtc > weekAgo).Sum(r => r.UploadedBytes);
            return new JobUpload(job.Id, job.DisplayName, job.Kind, bytes, PlanBasis.History, 0);
        }

        var sample = recent.Where(r => r.UploadedBytes > 0).Take(DurationSampleSize).ToList();
        if (sample.Count > 0)
        {
            var average = (long)sample.Average(r => r.UploadedBytes);
            return new JobUpload(job.Id, job.DisplayName, job.Kind, average * runsPerWeek, PlanBasis.HistoryAverage, 0);
        }

        var units = UnitsFor(job, input.Units);
        var perRun = units.Sum(u => EstimateBytes(job, u.SizeBytes));
        var targetCount = Math.Max(1, CountTargets(input, job));
        return new JobUpload(job.Id, job.DisplayName, job.Kind, perRun * runsPerWeek * targetCount, PlanBasis.Estimate, 0);
    }

    private static int CountTargets(PlanInput input, BackupJob job)
        => input.Targets.Count(t => t.Enabled && WritesTo(input, job, t.Id));

    public static int KeptCount(
        JobSchedule schedule,
        StorageRetentionPolicy policy,
        TimeZoneInfo zone,
        DateTimeOffset nowUtc,
        IReadOnlyList<DependentStarts>? dependents = null)
    {
        ArgumentNullException.ThrowIfNull(schedule);
        ArgumentNullException.ThrowIfNull(policy);
        var days = Math.Max(SpanDays(policy), (dependents ?? []).Select(d => OwnDays(d.Policy) + FullLookbackDays).DefaultIfEmpty().Max());
        var extraYears = 0;
        if (days > MaxSimulationDays)
        {
            extraYears = Math.Max(0, (policy.KeepYearly ?? 0) - (MaxSimulationDays / 366));
            days = MaxSimulationDays;
        }

        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(nowUtc, zone).DateTime);
        var endOfToday = RetentionPlanner.StartOfDay(today.AddDays(1), zone).AddTicks(-1);
        var from = endOfToday.AddDays(-days);
        var occurrences = JobScheduleEvaluator.Between(schedule, zone, from, endOfToday.AddTicks(1));
        if (KeepsForever(policy) || (dependents ?? []).Any(d => KeepsForever(d.Policy)))
        {
            return occurrences.Count;
        }

        var fulls = occurrences.Select(o => Planned(o, null)).ToList();
        var policies = new Dictionary<string, StorageRetentionPolicy>(StringComparer.Ordinal);
        var entries = new List<CatalogEntry>(fulls);
        foreach (var dependent in dependents ?? [])
        {
            var since = endOfToday.AddDays(-Math.Min(OwnDays(dependent.Policy), MaxSimulationDays));
            foreach (var start in JobScheduleEvaluator.Between(LastOfEachDay(dependent.Schedule), zone, since, endOfToday.AddTicks(1)))
            {
                if (fulls.FindLast(f => f.Artifact.StartedUtc < start) is { } full)
                {
                    var entry = Planned(start, full.Artifact.ArtifactId);
                    policies[entry.Artifact.ArtifactId] = dependent.Policy;
                    entries.Add(entry);
                }
            }
        }

        var reasons = RetentionPlanner.Explain(entries, a => policies.GetValueOrDefault(a.ArtifactId, policy), endOfToday, zone);
        return fulls.Count(f => reasons.ContainsKey(f.Artifact.ArtifactId)) + extraYears;
    }

    private static CatalogEntry Planned(DateTimeOffset start, string? parent)
        => new(
            new CatalogArtifact { ArtifactId = ArtifactKeys.NewArtifactId(start), SourceId = "plan", EngineId = "plan", Unit = "plan", StartedUtc = start, ParentArtifactId = parent },
            new CatalogCopy { ArtifactId = "", TargetId = "plan", State = CopyState.Committed });

    private static JobSchedule LastOfEachDay(JobSchedule schedule)
        => schedule.Repeat != ScheduleRepeat.Cron && JobScheduleEvaluator.TimesOfDay(schedule) is [.., var last]
            ? new JobSchedule { Repeat = ScheduleRepeat.OnDays, Days = [.. schedule.Days], At = last }
            : schedule;

    private static bool KeepsForever(StorageRetentionPolicy policy) => !policy.IsTiered && policy.Days <= 0;

    private static int OwnDays(StorageRetentionPolicy policy) => policy.IsTiered ? SpanDays(policy) : Math.Max(policy.Days, 0) + 1;

    private static int SpanDays(StorageRetentionPolicy policy)
    {
        if (!policy.IsTiered)
        {
            return Math.Max(policy.Days, 0) + 1 + (policy.KeepLastPerUnit > 0 ? 400 : 0);
        }

        return new[]
        {
            (policy.KeepDaily ?? 0) + 1,
            ((policy.KeepWeekly ?? 0) + 1) * 7,
            ((policy.KeepMonthly ?? 0) + 1) * 31,
            ((policy.KeepYearly ?? 0) + 1) * 366,
        }.Max();
    }
}
