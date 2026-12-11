using Laganor.Core.Engines;
using Laganor.Core.Restore;
using Laganor.Core.Storage;

namespace Laganor.Server.Api;

public static class RestoreApiCodes
{
    public const string Blocked = "restore.blocked";
    public const string AcknowledgementRequired = "restore.acknowledgement-required";
    public const string ReplaceNeedsAdministrator = "restore.replace-needs-administrator";
    public const string FolderMissing = "restore.folder-missing";
    public const string FolderRequired = "restore.folder-required";
    public const string CheckWhileRestoring = "restore.check-while-restoring";
    public const string DrillNeedsNewDatabase = "restore.drill-needs-new-database";
    public const string OptionUnsupported = "restore.option-unsupported";
    public const string TargetBusy = "restore.target-busy";
    public const string NotPossible = "restore.not-possible";

    public static IReadOnlyList<string> ProblemCodes { get; } = [Blocked, AcknowledgementRequired, ReplaceNeedsAdministrator, TargetBusy, NotPossible];

    public static IReadOnlyList<string> FieldCodes { get; } =
    [
        ReplaceNeedsAdministrator, FolderMissing, FolderRequired, CheckWhileRestoring, DrillNeedsNewDatabase, OptionUnsupported,
        .. RestoreCodes.All, .. RestoreDrillCodes.All, RestoreFailures.Cancelled,
    ];
}

public sealed record RestoreCapabilitiesDto(
    bool PointInTime,
    ReasonDto? PointInTimeReason,
    bool Replace,
    ReasonDto? ReplaceReason,
    bool LeaveRestoring,
    ReasonDto? LeaveRestoringReason,
    bool ConsistencyCheck,
    string? ConsistencyCheckName,
    ReasonDto? ConsistencyCheckReason,
    IReadOnlyList<RestoreFilePlacement> FilePlacements,
    ReasonDto? FilePlacementReason,
    bool TargetDiskSpace,
    ReasonDto? TargetDiskSpaceReason);

public sealed record RestoreBackupDto(string ArtifactId, BackupKind Kind, DateTimeOffset StartedUtc, DateTimeOffset FinishedUtc, DateTimeOffset PointUtc, long PlaintextSize);

public sealed record RestoreDatabaseDto(
    string Name,
    long? SizeBytes,
    bool SizeLive,
    DateTimeOffset? EarliestUtc,
    DateTimeOffset? LatestUtc,
    bool PointInTime,
    ReasonDto? PointInTimeReason,
    IReadOnlyList<RestoreBackupDto> Backups);

public sealed record RestoreServerDto(string Id, string Name, string Host, bool Current, bool Enabled);

public sealed record RestoreStorageDto(string Id, string Name, string Kind, StorageReadCost ReadCost);

public sealed record RestoreOptionsDto(
    string SourceId,
    string Engine,
    bool Restorable,
    ReasonDto? NotRestorableReason,
    RestoreCapabilitiesDto? Capabilities,
    IReadOnlyList<RestoreDatabaseDto> Databases,
    IReadOnlyList<RestoreServerDto> Servers,
    IReadOnlyList<RestoreStorageDto> StorageTargets,
    bool CanReplace);

public sealed record RestoreTimelineItemDto(BackupKind Kind, DateTimeOffset StartedUtc, DateTimeOffset FinishedUtc, string State, string? ArtifactId, bool Continues);

public sealed record RestoreTimelineDto(string Database, DateTimeOffset FromUtc, DateTimeOffset ToUtc, IReadOnlyList<RestoreTimelineItemDto> Items);

public sealed record RestorePointChoiceDto(RestorePointKind Kind, DateTimeOffset? Utc, string? ArtifactId);

public sealed record RestoreRequestDto
{
    public string? Database { get; init; }

    public RestorePointChoiceDto? Point { get; init; }

    public string? ReadFrom { get; init; }

    public string? TargetSourceId { get; init; }

    public RestoreMode? Mode { get; init; }

    public string? NewName { get; init; }

    public RestoreFilePlacement? Placement { get; init; }

    public string? DataFolder { get; init; }

    public string? LogFolder { get; init; }

    public bool? Check { get; init; }

    public bool? LeaveRestoring { get; init; }

    public bool? Drill { get; init; }

    public bool? Notify { get; init; }

    public string? Confirmation { get; init; }

    public IReadOnlyList<string>? Acknowledged { get; init; }
}

public sealed record RestoreIntegrityDto(string Kind, DateTimeOffset? AtUtc);

public sealed record RestorePlanStepDto(
    int Step,
    string ArtifactId,
    BackupKind Kind,
    DateTimeOffset StartedUtc,
    DateTimeOffset FinishedUtc,
    long PlaintextSize,
    long DownloadBytes,
    string TargetId,
    string TargetName,
    string? KeyId,
    bool Encrypted,
    RestoreIntegrityDto Integrity);

public sealed record RestorePlanViewDto(
    DateTimeOffset PointUtc,
    bool StopsAtPoint,
    long DownloadBytes,
    int Files,
    long PlaintextBytes,
    IReadOnlyList<RestorePlanStepDto> Steps);

public sealed record RestoreFallbackDto(
    ReasonDto Reason,
    DateTimeOffset NaturalBaseUtc,
    DateTimeOffset UsedBaseUtc,
    int ExtraDifferentials,
    int ExtraLogs,
    long ExtraBytes,
    double? ExtraSeconds);

public sealed record RestoreReadOptionDto(string TargetId, string TargetName, StorageReadCost ReadCost, long DownloadBytes, int Files, bool Complete);

public sealed record RestoreDownloadDto(string TargetId, string TargetName, long Bytes, int Files);

public sealed record RestoreKeyDto(string KeyId, bool Available);

public sealed record RestoreRateBasisDto(bool Drill, string Database, DateTimeOffset FinishedUtc);

public sealed record RestoreCheckDto(string Code, RestoreCheckStatus Status, string Variant)
{
    public long? NeededBytes { get; init; }

    public long? FreeBytes { get; init; }

    public string? Path { get; init; }

    public int? Files { get; init; }

    public IReadOnlyList<RestoreDownloadDto>? Downloads { get; init; }

    public DateTimeOffset? PointUtc { get; init; }

    public string? Database { get; init; }

    public string? Server { get; init; }

    public string? Login { get; init; }

    public ReasonDto? Reason { get; init; }

    public string? Detail { get; init; }

    public IReadOnlyList<RestoreKeyDto>? Keys { get; init; }

    public int? Sessions { get; init; }

    public double? Seconds { get; init; }

    public double? DownloadSeconds { get; init; }

    public double? RestoreSeconds { get; init; }

    public double? CheckSeconds { get; init; }

    public RestoreRateBasisDto? Basis { get; init; }

    public bool Blocks { get; init; }

    public bool NeedsAcknowledgement { get; init; }
}

public sealed record RestoreFieldErrorDto(string Field, string Code, string Message);

public sealed record RestoreEvaluationDto(
    string SourceId,
    string Database,
    RestorePlanViewDto? Plan,
    ReasonDto? Problem,
    RestoreFallbackDto? Fallback,
    IReadOnlyList<RestoreReadOptionDto> ReadOptions,
    string? CheapestTargetId,
    DateTimeOffset? EarliestUtc,
    DateTimeOffset? LatestUtc,
    bool PointInTimeAllowed,
    ReasonDto? PointInTimeReason,
    string TargetSourceId,
    string TargetServer,
    string TargetDatabase,
    RestoreMode Mode,
    string? DataFolder,
    string? LogFolder,
    IReadOnlyList<RestoreFieldErrorDto> FieldErrors,
    IReadOnlyList<RestoreCheckDto> Checks,
    IReadOnlyList<string> AcknowledgementsNeeded,
    string? ConfirmationNeeded,
    bool CanStart);

public sealed record RestoreRunProgressDto(RestoreRunPhase Phase, int Step, int Steps, long Completed, long Total, int Percent, string? TargetId);

public sealed record RestoreRunResultDto(
    long RestoreId,
    string Outcome,
    RestoreTargetCondition Condition,
    string Database,
    string TargetSourceId,
    string TargetDatabase,
    DateTimeOffset? PointUtc,
    bool Drill,
    string? CheckOutcome,
    int? CheckErrors,
    RestoreRunPhase? FailedPhase,
    int? FailedStep,
    string? ErrorCode,
    bool StagingRemoved)
{
    public bool ServerRead { get; init; }
}

public sealed record RestoreRunDto(
    long Id,
    string? OperationId,
    string SourceId,
    string SourceName,
    string Database,
    string TargetSourceId,
    string TargetSourceName,
    string TargetDatabase,
    RestoreMode Mode,
    RestorePointKind PointKind,
    DateTimeOffset? RestoredPointUtc,
    bool StopsAtPoint,
    bool Drill,
    bool CheckRequested,
    bool LeaveRestoring,
    string Outcome,
    RestoreTargetCondition? Condition,
    string? CheckOutcome,
    int? CheckErrors,
    RestoreRunPhase? FailedPhase,
    int? FailedStep,
    ReasonDto? Error,
    string? ErrorDetail,
    int Steps,
    long DownloadBytes,
    string StartedBy,
    DateTimeOffset StartedUtc,
    DateTimeOffset? FinishedUtc);
