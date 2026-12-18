using Laganor.Core.Backup;
using Laganor.Core.Engines;
using Laganor.Core.Jobs;
using Laganor.Persistence.History;

namespace Laganor.Server.Api;

public static class JobCodes
{
    public const string OutsideWindow = "job.outside-window";
    public const string KindUnsupported = "job.kind-unsupported";
    public const string UnitUnsupported = "job.unit-unsupported";
    public const string CopyOnlyUnsupported = "job.copy-only-unsupported";
    public const string CopyOnlyFullOnly = "job.copy-only-full-only";
    public const string TargetUnknown = "job.target-unknown";
    public const string NoRecentSuccess = JobAlerts.NoRecentSuccess;
    public const string NoJobCovers = JobPlanCodes.NoJobCovers;
    public const string ScheduleTooSparse = JobPlanCodes.ScheduleTooSparse;
    public const string NoFullBase = JobPlanCodes.NoFullBase;
    public const string NoRestoreDrill = "job.no-restore-drill";
    public const string PauseInPast = "job.pause-in-past";
    public const string KindMeaningFull = "job.kind-meaning-full";
    public const string KindMeaningDifferential = "job.kind-meaning-differential";
    public const string KindMeaningLog = "job.kind-meaning-log";
    public const string ScopeAll = "job.scope-all";
    public const string UnitNotFound = "chain.unit-not-found";

    public static IReadOnlyList<string> ProblemCodes { get; } = [KindUnsupported, CopyOnlyUnsupported, UnitNotFound];

    public static IReadOnlyList<string> FieldCodes { get; } = [CopyOnlyFullOnly, TargetUnknown, PauseInPast, KindUnsupported, UnitUnsupported, CopyOnlyUnsupported];

    public static IReadOnlyList<string> TextCodes { get; } =
    [
        OutsideWindow, NoRecentSuccess, NoJobCovers, ScheduleTooSparse, NoFullBase, NoRestoreDrill, KindMeaningFull,
        KindMeaningDifferential, KindMeaningLog, ScopeAll,
    ];
}

public sealed record JobScheduleDto(ScheduleRepeat Repeat, IReadOnlyList<DayOfWeek> Days, string At, int Interval, string? Cron, string Canonical)
{
    public IReadOnlyList<string> Times { get; init; } = [];
}

public sealed record JobScopeDto(JobScopeMode Mode, IReadOnlyList<string> Databases);

public sealed record JobRulesDto(bool OnlyInWindow, bool VerifyAfterBackup, bool FullWhenChainBroken, bool RunMissedStart, bool? CopyOnly);

public sealed record JobRetryDto(int Attempts, int DelayMinutes);

public sealed record JobTargetDto(string TargetId, string? TargetName, bool Enabled, RetentionPolicyDto? Retention);

public sealed record TargetRefDto(string Id, string Name);

public sealed record JobRunSummaryDto(
    long Id,
    RunOutcome Outcome,
    RunTrigger Trigger,
    DateTimeOffset StartedUtc,
    DateTimeOffset? FinishedUtc,
    long? DurationMilliseconds,
    int Succeeded,
    int Failed,
    int Partial,
    int Total,
    IReadOnlyList<string> FailedUnits,
    ReasonDto? Reason)
{
    public int FullInstead { get; init; }

    public ReasonDto? ChainReason { get; init; }
}

public sealed record JobAlertDto(string Code, string Message, DateTimeOffset SinceUtc, int ThresholdMinutes);

public sealed record JobMissedStartDto(string Code, string Message, string? Fix, DateTimeOffset ScheduledUtc);

public sealed record JobDto(
    string Id,
    string SourceId,
    string Name,
    BackupKind Kind,
    bool Enabled,
    JobScheduleDto Schedule,
    JobScopeDto Scope,
    int Parallelism,
    JobRulesDto Rules,
    JobRetryDto Retry,
    int? StopAfterMinutes,
    int? AlertAfterMinutes,
    IReadOnlyList<JobTargetDto> Targets,
    IReadOnlyList<TargetRefDto> StoredIn,
    int? DatabaseCount,
    JobRunSummaryDto? LastRun,
    JobRunSummaryDto? LastSuccess,
    DateTimeOffset? NextRunUtc,
    string? RunningOperationId,
    JobAlertDto? Alert,
    DateTimeOffset CreatedUtc,
    DateTimeOffset UpdatedUtc,
    long Version)
{
    public JobMissedStartDto? MissedStart { get; init; }

    public BackupUnit Unit { get; init; } = BackupUnit.Database;
}

public sealed record BackupWindowDto(IReadOnlyList<DayOfWeek> Days, string From, string To);

public sealed record ObjectiveDto(int? MaxDataLossMinutes, int? MaxDowntimeMinutes);

public sealed record JobListDto(
    string SourceId,
    string TimeZone,
    int UtcOffsetMinutes,
    DateTimeOffset? PausedUntilUtc,
    BackupWindowDto? Window,
    ObjectiveDto? Objective,
    long SourceVersion,
    IReadOnlyList<JobDto> Jobs);

public sealed record KindEligibilityDto(string Code, string Text, int? EligibleCount, int? TotalCount);

public sealed record JobKindOptionDto(BackupKind Kind, bool Supported, string Meaning, ReasonDto? Reason, KindEligibilityDto? Eligibility)
{
    public IReadOnlyList<BackupUnit> Units { get; init; } = [];
}

public sealed record UnitIneligibilityDto(BackupKind Kind, ReasonDto Reason);

public sealed record JobUnitDto(string Name, long SizeBytes, IReadOnlyList<UnitIneligibilityDto> Ineligible);

public sealed record JobOptionsDto(
    string SourceId,
    string Engine,
    bool SupportsCopyOnly,
    bool UnitsLive,
    int? UnitCount,
    IReadOnlyList<JobKindOptionDto> Kinds,
    IReadOnlyList<JobUnitDto> Units,
    IReadOnlyList<TargetRefDto> Targets,
    int MaxParallelism);

public sealed record ScheduleOccurrenceDto(DateTimeOffset Utc, string Local);

public sealed record SchedulePreviewDto(string TimeZone, string Canonical, IReadOnlyList<ScheduleOccurrenceDto> Occurrences);

public sealed record TimeRangeDto(DateTimeOffset StartUtc, DateTimeOffset EndUtc);

public sealed record WeekLaneDto(
    string SourceId,
    string SourceName,
    string JobId,
    string JobName,
    BackupKind Kind,
    IReadOnlyList<DateTimeOffset> Starts,
    double? AverageDurationSeconds,
    int RunsAveraged,
    PlanBasis DurationBasis);

public sealed record FullJobFactsDto(
    string JobId,
    string JobName,
    string? TypicalStart,
    string? TypicalEnd,
    double? MarginBeforeWindowClosesMinutes,
    bool? StartsInsideWindow,
    bool? EndsInsideWindow);

public sealed record StagingUseDto(string SourceId, string SourceName, string JobId, string JobName, string TypicalStart, string? TypicalEnd);

public sealed record LaneOverlapDto(
    string JobId,
    string JobName,
    string OtherSourceId,
    string OtherSourceName,
    string OtherJobId,
    string OtherJobName,
    DateTimeOffset StartUtc,
    DateTimeOffset EndUtc);

public sealed record WeekPlanDto(
    DateTimeOffset FromUtc,
    DateTimeOffset ToUtc,
    IReadOnlyList<WeekLaneDto> Lanes,
    IReadOnlyList<TimeRangeDto> Window,
    IReadOnlyList<WeekLaneDto> OtherSources,
    IReadOnlyList<FullJobFactsDto> Fulls,
    IReadOnlyList<StagingUseDto> SharedStaging,
    IReadOnlyList<LaneOverlapDto> Overlaps);

public sealed record LockDto(bool Supported, string Kind, string? Mode, int? Days, bool Active);

public sealed record TargetKeepDto(
    string TargetId,
    string TargetName,
    string Kind,
    bool TargetEnabled,
    bool UsedByJob,
    bool WriteHere,
    RetentionPolicyDto? Retention,
    string RetentionSource,
    RetentionPolicyDto? TargetRetention,
    LockDto Lock,
    long StoredBytes,
    long? ProjectedBytes,
    PlanBasis ProjectionBasis,
    bool ProjectionIsEstimate,
    int? ProjectedRestorePoints,
    DateTimeOffset? OldestPointUtc);

public sealed record JobKeepDto(string JobId, IReadOnlyList<TargetKeepDto> Targets);

public sealed record DatabaseLossDto(string Database, double? WorstCaseLossSeconds, IReadOnlyList<BackupKind> CoveredBy, bool? WithinObjective, ReasonDto? Reason);

public sealed record LossGroupDto(double? WorstCaseLossSeconds, IReadOnlyList<string> Databases);

public sealed record LongestRestoreDto(int Fulls, int Differentials, int Logs, string? Database);

public sealed record RestoreDurationDto(double? Seconds, string? Database, ReasonDto? Reason);

public sealed record RunsPerWeekDto(int Full, int Differential, int Log);

public sealed record JobUploadDto(string JobId, string JobName, BackupKind Kind, long Bytes, PlanBasis Basis, double Share);

public sealed record GiveDto(
    ObjectiveDto? Objective,
    IReadOnlyList<DatabaseLossDto> Databases,
    IReadOnlyList<LossGroupDto> Loss,
    IReadOnlyList<DatabaseLossDto> OutsideObjective,
    LongestRestoreDto? LongestRestore,
    RestoreDurationDto RestoreDuration,
    RunsPerWeekDto RunsPerWeek,
    long UploadBytesPerWeek,
    PlanBasis UploadBasis,
    bool UploadIsEstimate,
    IReadOnlyList<JobUploadDto> UploadByJob,
    bool UnitsLive);

public sealed record SchedulePlanDto(
    string SourceId,
    DateTimeOffset GeneratedUtc,
    string TimeZone,
    bool Unsaved,
    WeekPlanDto Week,
    IReadOnlyList<JobKeepDto> Keep,
    GiveDto Give);

public sealed record RestoreStepDto(
    int Step,
    string ArtifactId,
    BackupKind Kind,
    DateTimeOffset StartedUtc,
    DateTimeOffset FinishedUtc,
    long PlaintextSize,
    long? DownloadBytes,
    string TargetId,
    string? TargetName,
    string? KeyId,
    bool Encrypted,
    string? JobId);

public sealed record RestorePlanDto(
    string SourceId,
    string Unit,
    DateTimeOffset? RequestedPointUtc,
    DateTimeOffset PointUtc,
    bool StopsAtPoint,
    int Fulls,
    int Differentials,
    int Logs,
    long DownloadBytes,
    IReadOnlyList<RestoreStepDto> Steps);

public sealed record ChainBreakDto(string Code, string Message, string? ArtifactId, DateTimeOffset? AtUtc);

public sealed record TargetChainDto(string TargetId, string? TargetName, bool Complete, DateTimeOffset? LatestRestorableUtc, string? MissingArtifactId);

public sealed record ChainMemberDto(string ArtifactId, BackupKind Kind, DateTimeOffset StartedUtc, DateTimeOffset FinishedUtc, string? ParentArtifactId, bool CopyOnly, string? JobId);

public sealed record UnitChainDto(
    string Unit,
    bool Intact,
    IReadOnlyList<ChainBreakDto> Breaks,
    ChainMemberDto? Base,
    IReadOnlyList<ChainMemberDto> Members,
    DateTimeOffset? EarliestRestorableUtc,
    DateTimeOffset? LatestRestorableUtc,
    IReadOnlyList<TargetChainDto> Targets);

public sealed record SourceChainsDto(string SourceId, string Engine, bool ChainsSupported, IReadOnlyList<UnitChainDto> Units);

public sealed class JobScheduleRequest
{
    public ScheduleRepeat? Repeat { get; set; }

    public List<DayOfWeek>? Days { get; set; }

    public string? At { get; set; }

    public List<string>? Times { get; set; }

    public int? Interval { get; set; }

    public string? Cron { get; set; }
}

public sealed class JobScopeRequest
{
    public JobScopeMode? Mode { get; set; }

    public List<string>? Databases { get; set; }
}

public sealed class JobRulesRequest
{
    public bool? OnlyInWindow { get; set; }

    public bool? VerifyAfterBackup { get; set; }

    public bool? FullWhenChainBroken { get; set; }

    public bool? RunMissedStart { get; set; }

    public bool? CopyOnly { get; set; }
}

public sealed class JobRetryRequest
{
    public int? Attempts { get; set; }

    public int? DelayMinutes { get; set; }
}

public sealed class JobTargetRequest
{
    public string? TargetId { get; set; }

    public bool? Enabled { get; set; }

    public RetentionPolicyRequest? Retention { get; set; }
}

public sealed class JobRequest
{
    public string? Id { get; set; }

    public string? Name { get; set; }

    public BackupKind? Kind { get; set; }

    public BackupUnit? Unit { get; set; }

    public bool? Enabled { get; set; }

    public JobScheduleRequest? Schedule { get; set; }

    public JobScopeRequest? Scope { get; set; }

    public int? Parallelism { get; set; }

    public JobRulesRequest? Rules { get; set; }

    public JobRetryRequest? Retry { get; set; }

    public int? StopAfterMinutes { get; set; }

    public bool? ClearStopAfter { get; set; }

    public int? AlertAfterMinutes { get; set; }

    public bool? ClearAlertAfter { get; set; }

    public List<JobTargetRequest>? Targets { get; set; }
}

public sealed class SchedulePreviewRequest
{
    public JobScheduleRequest? Schedule { get; set; }

    public int? Count { get; set; }
}

public sealed class PlanEvaluationRequest
{
    public List<JobRequest>? Jobs { get; set; }

    public ObjectiveRequest? Objective { get; set; }

    public BandwidthWindowRequest? Window { get; set; }
}

public sealed class ObjectiveRequest
{
    public int? MaxDataLossMinutes { get; set; }

    public int? MaxDowntimeMinutes { get; set; }
}

public sealed class PauseRequest
{
    public DateTimeOffset? UntilUtc { get; set; }
}

public sealed class JobRunRequest
{
    public List<string>? Units { get; set; }
}
