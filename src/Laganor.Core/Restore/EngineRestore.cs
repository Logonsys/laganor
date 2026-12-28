using Laganor.Core.Chains;
using Laganor.Core.Configuration;
using Laganor.Core.Staging;

namespace Laganor.Core.Restore;

public enum RestoreMode
{
    NewDatabase,
    Replace,
}

public enum RestoreFilePlacement
{
    ServerDefault,
    Original,
    Chosen,
}

public enum RestoreOption
{
    PointInTime,
    Replace,
    LeaveRestoring,
    ConsistencyCheck,
    FilePlacement,
    TargetDiskSpace,
}

public sealed record UnsupportedRestoreOption(RestoreOption Option, string ReasonCode);

public sealed record RestoreCapabilities
{
    public bool PointInTime { get; init; }

    public bool Replace { get; init; }

    public bool LeaveRestoring { get; init; }

    public bool ConsistencyCheck { get; init; }

    public string? ConsistencyCheckName { get; init; }

    public IReadOnlyList<RestoreFilePlacement> FilePlacements { get; init; } = [];

    public bool ReportsTargetDiskSpace { get; init; }

    public IReadOnlyList<UnsupportedRestoreOption> Unsupported { get; init; } = [];

    public bool Supports(RestoreOption option) => option switch
    {
        RestoreOption.PointInTime => PointInTime,
        RestoreOption.Replace => Replace,
        RestoreOption.LeaveRestoring => LeaveRestoring,
        RestoreOption.ConsistencyCheck => ConsistencyCheck,
        RestoreOption.FilePlacement => FilePlacements.Count > 0,
        RestoreOption.TargetDiskSpace => ReportsTargetDiskSpace,
        _ => false,
    };

    public string? ReasonFor(RestoreOption option)
        => Supports(option) ? null : Unsupported.FirstOrDefault(u => u.Option == option)?.ReasonCode ?? RestoreCodes.OptionNotDeclared;
}

public sealed record RestoreTargetQuery
{
    public required ServerProfile Server { get; init; }

    public required string Database { get; init; }

    public RestoreMode Mode { get; init; }

    public RestoreFilePlacement Placement { get; init; }

    public string? DataFolder { get; init; }

    public string? LogFolder { get; init; }

    public string? OriginalDatabase { get; init; }

    public bool OriginalOnTarget { get; init; }
}

public sealed record RestoreTargetFacts
{
    public bool Reachable { get; init; }

    public string? FailureCode { get; init; }

    public string? FailureDetail { get; init; }

    public string? LoginName { get; init; }

    public string? ServerName { get; init; }

    public bool DatabaseExists { get; init; }

    public string? DatabaseState { get; init; }

    public int? OtherSessions { get; init; }

    public bool CanRestore { get; init; }

    public string? PermissionCode { get; init; }

    public bool? CanCheckCopy { get; init; }

    public bool? CanRemoveCopy { get; init; }

    public long? DiskFreeBytes { get; init; }

    public string? DiskPath { get; init; }

    public string? DataFolder { get; init; }

    public string? LogFolder { get; init; }

    public string? MissingFolder { get; init; }

    public long? DatabaseBytes { get; init; }

    public static RestoreTargetFacts Unreachable(string code, string? detail) => new() { Reachable = false, FailureCode = code, FailureDetail = detail };
}

public sealed record EngineRestoreRequest
{
    public required ServerProfile Server { get; init; }

    public required StagingPathMap Staging { get; init; }

    public required IReadOnlyList<ChainRestoreStep> Steps { get; init; }

    public required string Database { get; init; }

    public string? SourceDatabase { get; init; }

    public RestoreMode Mode { get; init; }

    public DateTimeOffset? StopAtUtc { get; init; }

    public bool LeaveRestoring { get; init; }

    public RestoreFilePlacement Placement { get; init; }

    public string? DataFolder { get; init; }

    public string? LogFolder { get; init; }
}

public sealed record EngineRestoreProgress(int Step, int Percent);

public sealed record ConsistencyCheckResult(bool Passed, int Errors, string? Detail = null)
{
    public string? NotRunCode { get; init; }

    public static ConsistencyCheckResult NotRun(string code, string? detail) => new(false, 0, detail) { NotRunCode = code };
}

public enum RestoreTargetCondition
{
    Unchanged,
    Created,
    CreatedRestoring,
    Replaced,
    ReplacedRestoring,
    DrillRemoved,
    DrillLeft,
    NewDatabaseRemoved,
    NewDatabaseLeft,
    ExistingUnchanged,
    ExistingRestoring,
    ExistingRemoved,
    ExistingUnknown,
}

public interface IEngineRestore
{
    string? ValidateName(string name);

    Task<RestoreTargetFacts> InspectAsync(RestoreTargetQuery query, CancellationToken cancellationToken = default);

    Task RestoreAsync(EngineRestoreRequest request, IProgress<EngineRestoreProgress>? progress = null, CancellationToken cancellationToken = default);

    Task<ConsistencyCheckResult> CheckAsync(ServerProfile server, string database, CancellationToken cancellationToken = default);

    Task DropAsync(ServerProfile server, string database, CancellationToken cancellationToken = default);

    Task<bool> ExistsAsync(ServerProfile server, string database, CancellationToken cancellationToken = default);

    long? WorkBytes(ServerProfile server, IReadOnlyList<Chains.ChainArtifact> steps) => null;
}

public static class RestoreCodes
{
    public const string OptionNotDeclared = "core.restore-option-not-declared";
    public const string NameRequired = "core.restore-name-required";
    public const string NameInvalid = "core.restore-name-invalid";
    public const string NameExists = "core.restore-name-exists";
    public const string DatabaseMissing = "core.restore-database-missing";
    public const string NoBackups = "core.restore-no-backups";
    public const string NoLogBackups = "core.restore-no-log-backups";
    public const string PointBeforeEarliest = "core.restore-point-before-earliest";
    public const string PointAfterLatest = "core.restore-point-after-latest";
    public const string PointInGap = "core.restore-point-in-gap";
    public const string BackupNotRestorable = "core.restore-backup-not-restorable";
    public const string TargetIncomplete = "core.restore-target-incomplete";
    public const string BaseFailed = "core.restore-base-failed";
    public const string BaseMissing = "core.restore-base-missing";
    public const string BaseNotOnTarget = "core.restore-base-not-on-target";
    public const string BaseChainGap = "core.restore-base-chain-gap";
    public const string TargetUnreachable = "core.restore-target-unreachable";
    public const string PermissionMissing = "core.restore-permission-missing";
    public const string CheckFailed = "core.restore-check-failed";
    public const string CheckNotPermitted = "core.restore-check-not-permitted";
    public const string CheckNotRun = "core.restore-check-not-run";
    public const string RemovalNotPermitted = "core.restore-removal-not-permitted";
    public const string DrillDropFailed = "core.restore-drill-drop-failed";
    public const string Interrupted = "core.restore-interrupted";
    public const string EngineCannotRestore = "core.restore-engine-unsupported";
    public const string EngineMismatch = "core.restore-engine-mismatch";

    public static IReadOnlyList<string> All { get; } =
    [
        OptionNotDeclared, NameRequired, NameInvalid, NameExists, DatabaseMissing, NoBackups, NoLogBackups, PointBeforeEarliest,
        PointAfterLatest, PointInGap, BackupNotRestorable, TargetIncomplete, BaseFailed, BaseMissing, BaseNotOnTarget, BaseChainGap,
        TargetUnreachable, PermissionMissing, CheckFailed, CheckNotPermitted, CheckNotRun, RemovalNotPermitted, DrillDropFailed, Interrupted, EngineCannotRestore, EngineMismatch,
    ];
}
