using System.Text.Json.Nodes;
using Laganor.Core.Backup;
using Laganor.Core.Catalog;
using Laganor.Core.Configuration;
using Laganor.Core.Diagnostics;
using Laganor.Core.Engines;
using Laganor.Core.Restore;
using Laganor.Core.Storage;
using Laganor.Persistence.Audit;
using Laganor.Persistence.History;
using Laganor.Server.Operations;

namespace Laganor.Server.Api;

public sealed record SecretStateDto(string Name, bool Set)
{
    public ExternalSecretReferenceDto? Reference { get; init; }
}

public sealed record SettingDescriptorDto(
    string Name,
    SettingType Type,
    bool Required,
    string? Default,
    IReadOnlyList<string> AllowedValues,
    long? Minimum,
    long? Maximum,
    bool RestoreOption)
{
    public static SettingDescriptorDto From(SettingDescriptor setting)
    {
        ArgumentNullException.ThrowIfNull(setting);
        return new SettingDescriptorDto(
            setting.Name,
            setting.Type,
            setting.Required,
            setting.Default,
            setting.AllowedValues,
            setting.Minimum,
            setting.Maximum,
            setting.RestoreOption);
    }
}

public sealed record BackupMethodDto(BackupKind Kind, BackupUnit Unit, string ArtifactExtension);

public sealed record EngineDto(
    string Id,
    IReadOnlyList<BackupMethodDto> BackupMethods,
    bool RequiresSharedStaging,
    bool SupportsNativeVerify,
    bool SupportsProvisioning,
    bool SupportsGlobalsRestore,
    IReadOnlyList<SettingDescriptorDto> Settings,
    string DisplayName,
    int? DefaultPort,
    IReadOnlyList<SignInMode> SignInModes,
    bool SupportsEncryptionChoice,
    string? CertificateAuthoritySetting,
    bool CertificateAuthorityRequiredForVerification,
    string? DatabaseDetailLabel,
    string? PasswordSignInLabel)
{
    public bool SupportsDirectWrite { get; init; }

    public string? PermissionsHint { get; init; }
}

public sealed record StorageCapabilitiesDto(
    bool AtomicPublish,
    bool SupportsImmutability,
    long? MaxObjectSizeBytes,
    bool StronglyConsistentListing,
    bool SupportsRangedReads,
    bool ReportsChecksum,
    string? ChecksumAlgorithm);

public sealed record StorageKindDto(
    string Kind,
    StorageCapabilitiesDto Capabilities,
    IReadOnlyList<SettingDescriptorDto> Settings,
    IReadOnlyList<string> SecretNames,
    StorageKindDescriptionDto Description);

public sealed record StorageFieldDto(
    string Name,
    StorageFieldKind Kind,
    string Label,
    string? Hint,
    bool Required,
    string? Default,
    IReadOnlyList<StorageChoiceDto> Choices,
    bool Monospace,
    bool Advanced,
    string? VisibleWhen,
    bool Secret);

public sealed record StorageChoiceDto(string Value, string Label, string? Hint = null);

public sealed record StorageProtectionDescriptionDto(
    StorageLockKind Kind,
    string? Label,
    string? ModeSetting,
    string OffMode,
    IReadOnlyList<StorageChoiceDto> Modes,
    string? DaysSetting,
    int MaxDays,
    IReadOnlyList<int> SuggestedDays,
    string? Text,
    string? Alternative);

public sealed record StorageTransferDescriptionDto(
    string? ParallelUploadsSetting,
    IReadOnlyList<int> ParallelUploadChoices,
    int? DefaultParallelUploads,
    string? StorageClassSetting,
    IReadOnlyList<StorageChoiceDto> StorageClasses);

public sealed record StorageKindDescriptionDto(
    string DisplayName,
    int DisplayOrder,
    IReadOnlyList<StorageFieldDto> Fields,
    StorageProtectionDescriptionDto Protection,
    StorageTransferDescriptionDto Transfer,
    bool VerifiesHostKey,
    bool HasAccessPolicy)
{
    public string? Summary { get; init; }
}

public sealed record ConnectionDto(string Host, int? Port, string? UserName, int ConnectTimeoutSeconds);

public sealed record DatabaseSelectionDto(DatabaseSelectionMode Mode, IReadOnlyList<string> Include, IReadOnlyList<string> Exclude, bool IncludeSystemDatabases);

public sealed record SourceDto(
    string Id,
    string Name,
    bool Enabled,
    string Engine,
    ConnectionDto Connection,
    JsonObject EngineSettings,
    DatabaseSelectionDto Databases,
    string? StagingDirectory,
    string? ServerStagingDirectory,
    string? StoragePrefix,
    IReadOnlyList<string> StorageTargets,
    IReadOnlyList<SecretStateDto> Secrets,
    DateTimeOffset CreatedUtc,
    DateTimeOffset UpdatedUtc,
    long Version)
{
    public int JobCount { get; init; }

    public BackupWindowDto? Window { get; init; }

    public ObjectiveDto? Objective { get; init; }

    public DateTimeOffset? PausedUntilUtc { get; init; }

    public DirectWriteDto? DirectWrite { get; init; }

    public StagingShareDto? StagingShare { get; init; }
}

public sealed class ConnectionRequest
{
    public string? Host { get; set; }

    public int? Port { get; set; }

    public string? UserName { get; set; }

    public int? ConnectTimeoutSeconds { get; set; }
}

public sealed class DatabaseSelectionRequest
{
    public DatabaseSelectionMode? Mode { get; set; }

    public List<string>? Include { get; set; }

    public List<string>? Exclude { get; set; }

    public bool? IncludeSystemDatabases { get; set; }
}

public sealed class SourceRequest
{
    public string? Id { get; set; }

    public string? Name { get; set; }

    public bool? Enabled { get; set; }

    public string? Engine { get; set; }

    public ConnectionRequest? Connection { get; set; }

    public Dictionary<string, string>? EngineSettings { get; set; }

    public DatabaseSelectionRequest? Databases { get; set; }

    public string? StagingDirectory { get; set; }

    public string? ServerStagingDirectory { get; set; }

    public string? StoragePrefix { get; set; }

    public string? Cron { get; set; }

    public List<string>? StorageTargets { get; set; }

    public string? Password { get; set; }

    public IReadOnlyDictionary<string, ExternalSecretReferenceRequest>? SecretReferences { get; set; }

    public StagingShareRequest? StagingShare { get; set; }
}

public sealed class ProvisionRequest
{
    public bool? IntegratedAuthentication { get; set; }

    public string? AdminUserName { get; set; }

    public string? AdminPassword { get; set; }

    public string? LoginName { get; set; }

    public bool? LoginIsIntegratedAccount { get; set; }

    public string? NewLoginPassword { get; set; }

    public List<string>? Databases { get; set; }
}

public sealed record ConnectionTestDto(bool Success, string? ProductVersion, string? Edition, long ElapsedMilliseconds, DiagnosticDto? Diagnostic);

public sealed record UnitDto(string Name, string Kind, long SizeBytes, bool Online, bool System, string? State, bool Selected, string? DetailText = null);

public sealed record EnvironmentDto(string ProductVersion, string? Edition, string MachineName, string LoginName, bool IsAdministrator, JsonObject Details);

public sealed record UnitListDto(EnvironmentDto Environment, IReadOnlyList<UnitDto> Units, string? DetailLabel = null);

public sealed record ProvisionFailureDto(string Database, string Error);

public sealed record ProvisionResultDto(bool Success, bool LoginCreated, IReadOnlyList<string> Granted, IReadOnlyList<ProvisionFailureDto> Failed);

public sealed record PreflightCheckDto(
    string Kind,
    string Finding,
    DiagnosticSeverity Severity,
    string Status,
    string Message,
    string? Fix,
    JsonObject? Arguments,
    string Name,
    string Detail,
    string? TechnicalDetail)
{
    public bool Acknowledgeable { get; init; } = true;
}

public sealed record PreflightResultDto(bool Ready, int Errors, int Warnings, IReadOnlyList<PreflightCheckDto> Checks);

public sealed record RetentionPolicyDto(int Days, int KeepLastPerUnit, int? KeepDaily, int? KeepWeekly, int? KeepMonthly, int? KeepYearly, int? KeepPerDay);

public sealed record BandwidthWindowDto(IReadOnlyList<DayOfWeek> Days, string From, string To);

public sealed record RetryDto(int MaxAttempts, double InitialDelaySeconds, double MaxDelaySeconds);

public sealed record StorageTargetDto(
    string Id,
    string Name,
    string Kind,
    bool Enabled,
    JsonObject Settings,
    RetentionPolicyDto? Retention,
    long? BandwidthLimitBytesPerSecond,
    BandwidthWindowDto? BandwidthWindow,
    RetryDto Retry,
    IReadOnlyList<SecretStateDto> Secrets,
    IReadOnlyList<DiagnosticDto> Diagnostics,
    DateTimeOffset CreatedUtc,
    DateTimeOffset UpdatedUtc,
    long Version)
{
    public bool DatabaseServerCanWrite { get; init; }
}

public sealed class RetentionPolicyRequest
{
    public int? Days { get; set; }

    public int? KeepLastPerUnit { get; set; }

    public int? KeepDaily { get; set; }

    public int? KeepPerDay { get; set; }

    public int? KeepWeekly { get; set; }

    public int? KeepMonthly { get; set; }

    public int? KeepYearly { get; set; }
}

public sealed class BandwidthWindowRequest
{
    public List<DayOfWeek>? Days { get; set; }

    public string? From { get; set; }

    public string? To { get; set; }
}

public sealed class RetryRequest
{
    public int? MaxAttempts { get; set; }

    public double? InitialDelaySeconds { get; set; }

    public double? MaxDelaySeconds { get; set; }
}

public sealed class StorageTargetRequest
{
    public string? Id { get; set; }

    public string? Name { get; set; }

    public string? Kind { get; set; }

    public bool? Enabled { get; set; }

    public JsonObject? Settings { get; set; }

    public RetentionPolicyRequest? Retention { get; set; }

    public long? BandwidthLimitBytesPerSecond { get; set; }

    public BandwidthWindowRequest? BandwidthWindow { get; set; }

    public RetryRequest? Retry { get; set; }

    public Dictionary<string, string?>? Secrets { get; set; }

    public IReadOnlyDictionary<string, ExternalSecretReferenceRequest>? SecretReferences { get; set; }
}

public sealed record ValidationResultDto(bool Valid, IReadOnlyList<DiagnosticDto> Diagnostics);

public sealed record ProbeResultDto(bool Succeeded, bool Reachable, bool CanWrite, bool CanRead, bool CanDelete, long? FreeBytes, DiagnosticDto? Diagnostic);

public sealed record SettingsSectionInfoDto(string Name, long Version, DateTimeOffset? UpdatedUtc);

public sealed record OperationDto(
    string Id,
    OperationKind Kind,
    OperationState State,
    string? SourceId,
    string? TargetId,
    string? ArtifactId,
    string StartedBy,
    DateTimeOffset CreatedUtc,
    DateTimeOffset? FinishedUtc,
    bool CancelRequested,
    string? ErrorCode,
    string? ErrorMessage,
    long? RunId,
    JsonNode? Progress,
    JsonNode? Result)
{
    public string? JobId { get; init; }

    public string? JobName { get; init; }

    public static OperationDto From(Operation operation)
    {
        ArgumentNullException.ThrowIfNull(operation);
        return new OperationDto(
            operation.Id,
            operation.Kind,
            operation.State,
            operation.Scope.SourceId,
            operation.Scope.TargetId,
            operation.Scope.ArtifactId,
            operation.Actor.Name,
            operation.CreatedUtc,
            operation.FinishedUtc,
            operation.CancelRequested,
            operation.ErrorCode,
            operation.ErrorCode is { } code ? DiagnosticText.Message(code) : null,
            operation.RunId,
            operation.Progress,
            operation.Result?.DeepClone())
        {
            JobId = operation.Scope.JobId,
            JobName = operation.Scope.JobName,
        };
    }
}

public sealed class StartRunRequest
{
    public List<string>? Units { get; set; }

    public string? JobId { get; set; }
}

public sealed record BackupProgressDto(
    BackupPhase Phase,
    string? Unit,
    int Index,
    int Total,
    long SizeBytes,
    long TransferredBytes,
    int? Percent,
    BackupProgressCode Code,
    string? TargetId,
    int RunPercent)
{
    public string? JobId { get; init; }

    public string? JobName { get; init; }

    public string? Kind { get; init; }

    public int Attempt { get; init; }

    public string? Detail { get; init; }
}

public sealed record ReasonDto(string Code, string Message, string? Fix, string? Detail)
{
    public static ReasonDto? Of(string? code, string? detail = null, string? engineId = null)
        => code is null
            ? null
            : new ReasonDto(code, DiagnosticText.Message(code, engineId), DiagnosticText.Fix(code, engineId), detail is null ? null : Logging.LogRedactor.Redact(detail));
}

public sealed record CopyResultDto(string TargetId, BackupCopyStatus Status, int Attempts, long CiphertextSize, string? ErrorCode, ReasonDto? Reason);

public sealed record UnitResultDto(
    string Unit,
    BackupStatus Status,
    string? ArtifactId,
    long SizeBytes,
    long DurationMilliseconds,
    BackupPhase? FailedPhase,
    string? ErrorCode,
    ReasonDto? Reason,
    IReadOnlyList<CopyResultDto> Copies)
{
    public string BackupKind { get; init; } = Laganor.Core.Catalog.ArtifactNames.FullBackup;

    public int Attempts { get; init; } = 1;

    public ReasonDto? Chain { get; init; }
}

public sealed record RunDto(
    long Id,
    string SourceId,
    string SourceName,
    string Engine,
    RunTrigger Trigger,
    RunOutcome Outcome,
    DateTimeOffset StartedUtc,
    DateTimeOffset? FinishedUtc,
    bool Cancelled,
    BackupRunFailure? Failure,
    int Succeeded,
    int Failed,
    int Partial,
    string? StartedBy,
    ReasonDto? FailureReason,
    ReasonDto? RetentionError,
    IReadOnlyList<UnitResultDto> Units)
{
    public string? JobId { get; init; }

    public string? JobName { get; init; }

    public string? JobKind { get; init; }

    public ReasonDto? StopReason { get; init; }

    public static string? FailureCode(BackupRunFailure? failure) => failure switch
    {
        null => null,
        BackupRunFailure.ConnectionFailed => Laganor.Core.Preflight.PreflightFindings.ConnectionFailed,
        BackupRunFailure.NoStorageTarget => BackupErrorCodes.NoStorageTarget,
        BackupRunFailure.DirectWriteUnavailable => BackupErrorCodes.DirectWriteUnavailable,
        BackupRunFailure.UnknownEngine => Laganor.Core.Preflight.PreflightFindings.UnknownEngine,
        BackupRunFailure.BackupMethodUnsupported => Laganor.Core.Engines.EngineErrorCodes.CapabilityNotSupported,
        BackupRunFailure.NothingSelected => BackupErrorCodes.NothingSelected,
        BackupRunFailure.SecretUnavailable => BackupErrorCodes.SecretUnavailable,
        BackupRunFailure.RunAlreadyInProgress => ApiCodes.RunAlreadyRunning,
        _ => ApiCodes.InternalError,
    };

    public static string? FirstErrorCode(BackupRunReport report)
    {
        ArgumentNullException.ThrowIfNull(report);
        if (FailureCode(report.Failure) is { } failure)
        {
            return failure;
        }

        var unit = report.Results.FirstOrDefault(r => r.Status is not (BackupStatus.Success or BackupStatus.Skipped));
        if (unit is null)
        {
            return null;
        }

        return unit.Copies.FirstOrDefault(c => c.Status == BackupCopyStatus.Failed)?.ErrorCode ?? unit.ErrorCode ?? ApiCodes.EngineFailed;
    }

    public static RunDto From(RunHistoryEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        var report = entry.Report;
        return new RunDto(
            entry.Id,
            report.ServerId,
            report.ServerName,
            report.EngineId,
            report.Trigger,
            entry.Outcome,
            report.StartedUtc,
            report.FinishedUtc,
            report.Cancelled,
            report.Failure,
            report.SuccessCount,
            report.FailedCount,
            report.PartialCount,
            report.StartedBy,
            ReasonDto.Of(FailureCode(report.Failure), report.FailureDetail, report.EngineId),
            ReasonDto.Of(report.RetentionErrorCode, null, report.EngineId),
            [.. report.Results.Select(r => UnitResult(r, report.EngineId))])
        {
            JobId = report.JobId,
            JobName = report.JobName,
            JobKind = report.JobKind,
            StopReason = ReasonDto.Of(report.StopReason, null, report.EngineId),
        };
    }

    public static UnitResultDto UnitResult(BackupResult result, string? engineId = null)
    {
        ArgumentNullException.ThrowIfNull(result);
        return new UnitResultDto(
            result.Database,
            result.Status,
            result.ArtifactId,
            result.SizeBytes,
            (long)result.Duration.TotalMilliseconds,
            result.FailedPhase,
            result.ErrorCode,
            ReasonDto.Of(result.ErrorCode, result.ErrorDetail, engineId),
            [.. result.Copies.Select(c => new CopyResultDto(c.TargetId, c.Status, c.Attempts, c.CiphertextSize, c.ErrorCode, ReasonDto.Of(c.ErrorCode, c.ErrorDetail, engineId)))])
        {
            BackupKind = result.BackupKind,
            Attempts = result.Attempts,
            Chain = ReasonDto.Of(result.ChainCode, null, engineId),
        };
    }
}

public sealed record RunResultDto(
    long? RunId,
    RunOutcome Outcome,
    BackupRunFailure? Failure,
    string? ErrorCode,
    int Succeeded,
    int Failed,
    int Partial,
    string? RetentionErrorCode,
    IReadOnlyList<UnitResultDto> Units)
{
    public string? JobId { get; init; }

    public string? JobName { get; init; }

    public string? JobKind { get; init; }

    public ReasonDto? StopReason { get; init; }
}

public sealed record CopyDto(
    string TargetId,
    CopyState State,
    long CiphertextSize,
    string? CiphertextSha256,
    DateTimeOffset CreatedUtc,
    DateTimeOffset? CommittedUtc,
    DateTimeOffset StateChangedUtc,
    string? ErrorCode,
    DateTimeOffset? RetainUntilUtc)
{
    public DateTimeOffset? VerifiedUtc { get; init; }

    public static CopyDto From(CatalogCopy copy)
    {
        ArgumentNullException.ThrowIfNull(copy);
        return new CopyDto(
            copy.TargetId,
            copy.State,
            copy.CiphertextSize,
            copy.CiphertextSha256,
            copy.CreatedUtc,
            copy.CommittedUtc,
            copy.StateChangedUtc,
            copy.ErrorCode,
            copy.RetainUntilUtc)
        {
            VerifiedUtc = copy.VerifiedUtc,
        };
    }
}

public sealed record ArtifactDto(
    string Id,
    string SourceId,
    string Engine,
    string Unit,
    string UnitKind,
    string BackupKind,
    DateTimeOffset StartedUtc,
    DateTimeOffset FinishedUtc,
    long PlaintextSize,
    string? PlaintextSha256,
    bool Encrypted,
    string? KeyId,
    string ProductVersion,
    IReadOnlyList<CopyDto> Copies,
    JsonNode? EngineMetadata)
{
    public static ArtifactDto From(CatalogArtifact artifact, IReadOnlyList<CatalogCopy> copies, bool includeMetadata)
    {
        ArgumentNullException.ThrowIfNull(artifact);
        ArgumentNullException.ThrowIfNull(copies);
        JsonNode? metadata = null;
        if (includeMetadata)
        {
            try
            {
                metadata = JsonNode.Parse(artifact.EngineMetadata);
            }
            catch (System.Text.Json.JsonException)
            {
                metadata = null;
            }
        }

        return new ArtifactDto(
            artifact.ArtifactId,
            artifact.SourceId,
            artifact.EngineId,
            artifact.Unit,
            artifact.UnitKind,
            artifact.BackupKind,
            artifact.StartedUtc,
            artifact.FinishedUtc,
            artifact.PlaintextSize,
            artifact.PlaintextSha256,
            artifact.Encrypted,
            artifact.KeyId,
            artifact.ProductVersion,
            [.. copies.Select(CopyDto.From)],
            metadata)
        {
            HeldUtc = artifact.HeldUtc,
            HeldBy = artifact.HeldBy,
            Compression = artifact.Parts is [var part] && Laganor.Core.Backup.ContentCompression.IsCompressed(part.Name) ? "zstd" : null,
            DecodedSize = artifact.Parts is [var only] ? only.DecodedSize : null,
        };
    }

    public string? Compression { get; init; }

    public long? DecodedSize { get; init; }

    public DateTimeOffset? HeldUtc { get; init; }

    public string? HeldBy { get; init; }
}

public sealed record DeletionResultDto(string ArtifactId, IReadOnlyList<string> DeletedTargets);

public sealed record VerifyResultDto(bool Passed, string TargetId, string? UsedTargetId, VerificationOutcome Verification, string? FailureCode);

public sealed class SweepRequest
{
    public bool? DeleteOrphans { get; set; }

    public int? GracePeriodHours { get; set; }
}

public sealed record RetentionResultDto(int Sources, int Deleted, int ImmutableRefused, int Protected, int Failed);

public sealed record SweepResultDto(string TargetId, int MissingCopies, int OrphanObjects, int OrphansDeleted);

public sealed record RebuildResultDto(string TargetId, int ObjectsListed, int ManifestsRead, int ArtifactsRecorded, int CopiesCommitted, int CopiesMissingData, int Problems);

public sealed class RestoreRequestBody
{
    public string? ArtifactId { get; set; }

    public string? SourceId { get; set; }

    public string? NewDatabaseName { get; set; }

    public string? PreferredTargetId { get; set; }

    public bool? Verify { get; set; }

    public Dictionary<string, string>? Options { get; set; }
}

public sealed class GlobalsRestoreRequestBody
{
    public string? ArtifactId { get; set; }

    public string? SourceId { get; set; }

    public string? PreferredTargetId { get; set; }

    public string? Confirmation { get; set; }
}

public sealed record RestoreProgressDto(RestorePhase Phase, long Completed, long Total, string? TargetId);

public sealed record RestoreAttemptDto(string TargetId, bool Succeeded, string? FailureCode);

public sealed record RestoreResultDto(string? RestoredDatabase, VerificationOutcome Verification, string? UsedTargetId, IReadOnlyList<RestoreAttemptDto> Attempts);

public sealed record GlobalsRestoreResultDto(string Engine, int Applied, int AlreadyExisted, int Errors, string? UsedTargetId);

public sealed record KeyEscrowDto(DateTimeOffset? ExportedUtc, string? ExportedBy, DateTimeOffset? ConfirmedUtc, string? ConfirmedBy);

public sealed record KeyDto(string Id, string State, DateTimeOffset CreatedUtc, int Artifacts, KeyEscrowDto Escrow);

public sealed class EscrowExportRequest
{
    public string? Passphrase { get; set; }
}

public sealed class EscrowImportRequest
{
    public string? Document { get; set; }

    public string? Passphrase { get; set; }

    public bool? Activate { get; set; }
}

public sealed record AuditRecordDto(
    long Sequence,
    DateTimeOffset OccurredUtc,
    string? ActorId,
    string ActorName,
    string Action,
    string? TargetType,
    string? TargetId,
    AuditOutcome Outcome,
    JsonNode? Detail,
    string? SourceAddress)
{
    public static AuditRecordDto From(AuditRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);
        return new AuditRecordDto(
            record.Sequence,
            record.OccurredUtc,
            record.Actor.Id,
            record.Actor.Name,
            record.Action,
            record.TargetType,
            record.TargetId,
            record.Outcome,
            record.Detail is null ? null : JsonNode.Parse(record.Detail),
            record.SourceAddress);
    }
}

public sealed record AuditVerificationDto(bool Intact, long RecordsVerified, long? BrokenAtSequence, AuditChainFailure? Failure);

public sealed record UntrackedDto(string Field, string Reason);

public sealed record KindStatusDto(
    string BackupKind,
    long? LastSuccessRunId,
    DateTimeOffset? LastSuccessUtc,
    long? LastFailureRunId,
    DateTimeOffset? LastFailureUtc);

public sealed record SourceOverviewDto(
    string Id,
    string Name,
    string Engine,
    bool Enabled,
    bool Running,
    IReadOnlyList<KindStatusDto> BackupKinds,
    DateTimeOffset? NextRunUtc,
    long? ExposureSeconds,
    int Artifacts,
    long StoredPlaintextBytes,
    IReadOnlyList<UntrackedDto> Untracked);

public sealed record TargetOverviewDto(string Id, string Name, string Kind, bool Enabled, int CommittedCopies, int FailedCopies, int MissingCopies, long StoredBytes);

public sealed record KeyOverviewDto(bool KeyringAvailable, string? ActiveKeyId, int Keys, IReadOnlyList<string> UnconfirmedEscrow);

public sealed record OverviewWarningDto(string Code, DiagnosticSeverity Severity, string Message, string? Subject);

public sealed record OverviewDto(
    DateTimeOffset GeneratedUtc,
    IReadOnlyList<SourceOverviewDto> Sources,
    IReadOnlyList<TargetOverviewDto> Targets,
    KeyOverviewDto Keys,
    IReadOnlyList<OverviewWarningDto> Warnings,
    IReadOnlyList<UntrackedDto> Untracked);
