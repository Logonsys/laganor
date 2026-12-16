namespace Laganor.Persistence.Storage;

internal sealed class ServerProfileEntity
{
    public string Id { get; set; } = "";

    public string Name { get; set; } = "";

    public string NormalizedName { get; set; } = "";

    public bool Enabled { get; set; }

    public string Engine { get; set; } = "";

    public string ConnectionHost { get; set; } = "";

    public int? ConnectionPort { get; set; }

    public string? ConnectionUserName { get; set; }

    public string? ConnectionPasswordSecretName { get; set; }

    public int ConnectionTimeoutSeconds { get; set; }

    public string DatabaseSelection { get; set; } = "{}";

    public string EngineSettings { get; set; } = "{}";

    public string? StagingDirectory { get; set; }

    public string? ServerStagingDirectory { get; set; }

    public string? StoragePrefix { get; set; }

    public string StorageTargetIds { get; set; } = "[]";

    public string? BackupWindow { get; set; }

    public string? RestoreDrill { get; set; }

    public string? DirectWrite { get; set; }

    public string? StagingShare { get; set; }

    public int? ObjectiveMaxDataLossMinutes { get; set; }

    public int? ObjectiveMaxDowntimeMinutes { get; set; }

    public DateTimeOffset? PausedUntilUtc { get; set; }

    public DateTimeOffset CreatedUtc { get; set; }

    public DateTimeOffset UpdatedUtc { get; set; }

    public long Version { get; set; }
}

internal sealed class BackupJobEntity
{
    public string SourceId { get; set; } = "";

    public string Id { get; set; } = "";

    public string Name { get; set; } = "";

    public string NormalizedName { get; set; } = "";

    public string Kind { get; set; } = "";

    public string Unit { get; set; } = "database";

    public bool Enabled { get; set; }

    public string Schedule { get; set; } = "{}";

    public string Scope { get; set; } = "{}";

    public int Parallelism { get; set; }

    public string Rules { get; set; } = "{}";

    public string Retry { get; set; } = "{}";

    public long? StopAfterSeconds { get; set; }

    public long? AlertAfterSeconds { get; set; }

    public string Targets { get; set; } = "[]";

    public DateTimeOffset CreatedUtc { get; set; }

    public DateTimeOffset UpdatedUtc { get; set; }

    public long Version { get; set; }
}

internal sealed class BackupJobStateEntity
{
    public string SourceId { get; set; } = "";

    public string JobId { get; set; } = "";

    public DateTimeOffset? LastScheduledUtc { get; set; }

    public DateTimeOffset? LastStartedUtc { get; set; }

    public DateTimeOffset? LastSkippedUtc { get; set; }

    public string? LastSkipReason { get; set; }

    public DateTimeOffset? AlertedUtc { get; set; }

    public long Version { get; set; }
}

internal sealed class CheckAcknowledgementEntity
{
    public long Id { get; set; }

    public string SourceId { get; set; } = "";

    public string Kind { get; set; } = "";

    public string Finding { get; set; } = "";

    public string AcknowledgedBy { get; set; } = "";

    public DateTimeOffset AcknowledgedUtc { get; set; }

    public long Version { get; set; }
}

internal sealed class SourceCheckRunEntity
{
    public string SourceId { get; set; } = "";

    public DateTimeOffset RunUtc { get; set; }

    public string StartedBy { get; set; } = "";

    public string Checks { get; set; } = "[]";

    public int Errors { get; set; }

    public int Warnings { get; set; }

    public long Version { get; set; }
}

internal sealed class ImportedSecretEntity
{
    public string SecretName { get; set; } = "";

    public DateTimeOffset ImportedUtc { get; set; }
}

internal sealed class SettingEntity
{
    public string Section { get; set; } = "";

    public int SchemaVersion { get; set; }

    public string Document { get; set; } = "{}";

    public DateTimeOffset UpdatedUtc { get; set; }

    public long Version { get; set; }
}

internal sealed class BackupRunEntity
{
    public long Id { get; set; }

    public string ServerId { get; set; } = "";

    public string ServerName { get; set; } = "";

    public string EngineId { get; set; } = "";

    public string Trigger { get; set; } = "";

    public string Outcome { get; set; } = "";

    public DateTimeOffset StartedUtc { get; set; }

    public DateTimeOffset? FinishedUtc { get; set; }

    public bool Cancelled { get; set; }

    public string? Failure { get; set; }

    public string? FailureDetail { get; set; }

    public int SucceededCount { get; set; }

    public int FailedCount { get; set; }

    public string? StartedBy { get; set; }

    public string? RetentionError { get; set; }

    public string? JobId { get; set; }

    public string? JobName { get; set; }

    public string? JobKind { get; set; }

    public string? StopReason { get; set; }

    public List<BackupRunDatabaseEntity> Databases { get; set; } = [];
}

internal sealed class BackupRunDatabaseEntity
{
    public long Id { get; set; }

    public long RunId { get; set; }

    public int Ordinal { get; set; }

    public string DatabaseName { get; set; } = "";

    public string Status { get; set; } = "";

    public string? BackupPath { get; set; }

    public string? EncryptedPath { get; set; }

    public string? PlainSha256 { get; set; }

    public string? StorageObjectId { get; set; }

    public string? StorageObjectName { get; set; }

    public long SizeBytes { get; set; }

    public long DurationMs { get; set; }

    public string? FailedPhase { get; set; }

    public string? ErrorCode { get; set; }

    public string? ErrorDetail { get; set; }

    public string? ArtifactId { get; set; }

    public string? Copies { get; set; }

    public string BackupKind { get; set; } = "full";

    public int Attempts { get; set; } = 1;

    public string? ChainCode { get; set; }
}

internal sealed class StorageTargetEntity
{
    public string Id { get; set; } = "";

    public string Name { get; set; } = "";

    public string NormalizedName { get; set; } = "";

    public string Kind { get; set; } = "";

    public string Settings { get; set; } = "{}";

    public bool Enabled { get; set; }

    public string? Retention { get; set; }

    public long? BandwidthLimitBytesPerSecond { get; set; }

    public string? BandwidthWindow { get; set; }

    public string Retry { get; set; } = "{}";

    public DateTimeOffset CreatedUtc { get; set; }

    public DateTimeOffset UpdatedUtc { get; set; }

    public long Version { get; set; }
}

internal sealed class NotificationChannelEntity
{
    public string Id { get; set; } = "";

    public string Name { get; set; } = "";

    public string NormalizedName { get; set; } = "";

    public string Kind { get; set; } = "";

    public string Settings { get; set; } = "{}";

    public bool Enabled { get; set; }

    public string Language { get; set; } = "en";

    public string Events { get; set; } = "[]";

    public string? SourceIds { get; set; }

    public DateTimeOffset CreatedUtc { get; set; }

    public DateTimeOffset UpdatedUtc { get; set; }

    public long Version { get; set; }
}

internal sealed class SecretSourceEntity
{
    public string Id { get; set; } = "";

    public string Name { get; set; } = "";

    public string NormalizedName { get; set; } = "";

    public string Kind { get; set; } = "";

    public string Settings { get; set; } = "{}";

    public bool Enabled { get; set; }

    public int RefreshMinutes { get; set; }

    public int MaxStaleHours { get; set; }

    public DateTimeOffset CreatedUtc { get; set; }

    public DateTimeOffset UpdatedUtc { get; set; }

    public long Version { get; set; }
}

internal sealed class SecretReferenceEntity
{
    public string SecretName { get; set; } = "";

    public string SourceId { get; set; } = "";

    public string Path { get; set; } = "";

    public string? Field { get; set; }

    public DateTimeOffset UpdatedUtc { get; set; }

    public long Version { get; set; }
}

internal sealed class NotificationDeliveryEntity
{
    public long Id { get; set; }

    public string ChannelId { get; set; } = "";

    public string ChannelName { get; set; } = "";

    public string ChannelKind { get; set; } = "";

    public string EventKind { get; set; } = "";

    public string? SourceId { get; set; }

    public string Outcome { get; set; } = "";

    public string? ErrorCode { get; set; }

    public string? Detail { get; set; }

    public int Attempts { get; set; }

    public DateTimeOffset OccurredUtc { get; set; }

    public DateTimeOffset FinishedUtc { get; set; }
}

internal sealed class CatalogArtifactEntity
{
    public string ArtifactId { get; set; } = "";

    public string SourceId { get; set; } = "";

    public string EngineId { get; set; } = "";

    public string Unit { get; set; } = "";

    public string UnitKind { get; set; } = "";

    public string BackupKind { get; set; } = "";

    public string? MethodId { get; set; }

    public DateTimeOffset StartedUtc { get; set; }

    public DateTimeOffset FinishedUtc { get; set; }

    public long PlaintextSize { get; set; }

    public string? PlaintextSha256 { get; set; }

    public bool Encrypted { get; set; }

    public string? KeyId { get; set; }

    public int? ChunkSize { get; set; }

    public string ProductVersion { get; set; } = "";

    public string? ParentArtifactId { get; set; }

    public bool CopyOnly { get; set; }

    public string? JobId { get; set; }

    public string EngineMetadata { get; set; } = "{}";

    public DateTimeOffset? HeldUtc { get; set; }

    public string? HeldBy { get; set; }

    public string Parts { get; set; } = "[]";

    public List<CatalogCopyEntity> Copies { get; set; } = [];
}

internal sealed class CatalogCopyEntity
{
    public long Id { get; set; }

    public string ArtifactId { get; set; } = "";

    public string TargetId { get; set; } = "";

    public string State { get; set; } = "";

    public string ManifestKey { get; set; } = "";

    public string? DataObjectKey { get; set; }

    public long CiphertextSize { get; set; }

    public string? CiphertextSha256 { get; set; }

    public string Parts { get; set; } = "[]";

    public DateTimeOffset CreatedUtc { get; set; }

    public DateTimeOffset? CommittedUtc { get; set; }

    public DateTimeOffset StateChangedUtc { get; set; }

    public string? ErrorCode { get; set; }

    public DateTimeOffset? RetainUntilUtc { get; set; }

    public DateTimeOffset? VerifiedUtc { get; set; }
}

internal sealed class UserEntity
{
    public string Id { get; set; } = "";

    public string UserName { get; set; } = "";

    public string NormalizedUserName { get; set; } = "";

    public string DisplayName { get; set; } = "";

    public string Role { get; set; } = "";

    public bool Enabled { get; set; }

    public string PasswordHash { get; set; } = "";

    public DateTimeOffset CreatedUtc { get; set; }

    public DateTimeOffset UpdatedUtc { get; set; }

    public DateTimeOffset? PasswordChangedUtc { get; set; }

    public DateTimeOffset? LastSignInUtc { get; set; }

    public int FailedSignInCount { get; set; }

    public DateTimeOffset? LockoutUntilUtc { get; set; }

    public string? Language { get; set; }

    public DateTimeOffset? SecondFactorEnabledUtc { get; set; }

    public long? SecondFactorLastStep { get; set; }

    public bool ConsoleSignIn { get; set; } = true;

    public bool PasswordChangeRequired { get; set; }

    public string? LastSignInAddress { get; set; }

    public string? ExternalIssuer { get; set; }

    public string? ExternalSubject { get; set; }

    public long Version { get; set; }
}

internal sealed class RecoveryCodeEntity
{
    public long Id { get; set; }

    public string UserId { get; set; } = "";

    public byte[] CodeHash { get; set; } = [];

    public DateTimeOffset CreatedUtc { get; set; }

    public DateTimeOffset? UsedUtc { get; set; }
}

internal sealed class SetupStateEntity
{
    public int Id { get; set; }

    public DateTimeOffset? EscrowSkippedUtc { get; set; }

    public string? EscrowSkippedBy { get; set; }

    public DateTimeOffset? NetworkConfirmedUtc { get; set; }

    public string? NetworkConfirmedBy { get; set; }

    public bool AuthenticatorRequested { get; set; }

    public DateTimeOffset? FinishedUtc { get; set; }

    public string? FinishedBy { get; set; }

    public long Version { get; set; }
}

internal sealed class SessionEntity
{
    public string Id { get; set; } = "";

    public byte[] TokenHash { get; set; } = [];

    public string UserId { get; set; } = "";

    public DateTimeOffset CreatedUtc { get; set; }

    public DateTimeOffset LastSeenUtc { get; set; }

    public string? SourceAddress { get; set; }

    public string? UserAgent { get; set; }
}

internal sealed class ApiTokenEntity
{
    public string Id { get; set; } = "";

    public string UserId { get; set; } = "";

    public string Name { get; set; } = "";

    public string TokenPrefix { get; set; } = "";

    public byte[] TokenHash { get; set; } = [];

    public string Role { get; set; } = "";

    public DateTimeOffset CreatedUtc { get; set; }

    public DateTimeOffset? ExpiresUtc { get; set; }

    public DateTimeOffset? LastUsedUtc { get; set; }

    public string? LastUsedAddress { get; set; }

    public DateTimeOffset? RevokedUtc { get; set; }
}

internal sealed class AuditRecordEntity
{
    public long Sequence { get; set; }

    public DateTimeOffset OccurredUtc { get; set; }

    public string? ActorId { get; set; }

    public string ActorName { get; set; } = "";

    public string Action { get; set; } = "";

    public string? TargetType { get; set; }

    public string? TargetId { get; set; }

    public string Outcome { get; set; } = "";

    public string? Detail { get; set; }

    public string? SourceAddress { get; set; }

    public byte[] PreviousHash { get; set; } = [];

    public byte[] Hash { get; set; } = [];
}

internal sealed class KeyEscrowEntity
{
    public string KeyId { get; set; } = "";

    public DateTimeOffset? ExportedUtc { get; set; }

    public string? ExportedBy { get; set; }

    public DateTimeOffset? ConfirmedUtc { get; set; }

    public string? ConfirmedBy { get; set; }

    public long Version { get; set; }
}

internal sealed class StorageTargetAcknowledgementEntity
{
    public long Id { get; set; }

    public string TargetId { get; set; } = "";

    public string Kind { get; set; } = "";

    public string Finding { get; set; } = "";

    public string AcknowledgedBy { get; set; } = "";

    public DateTimeOffset AcknowledgedUtc { get; set; }

    public long Version { get; set; }
}

internal sealed class RestoreRunEntity
{
    public long Id { get; set; }

    public string? OperationId { get; set; }

    public string SourceId { get; set; } = "";

    public string SourceName { get; set; } = "";

    public string EngineId { get; set; } = "";

    public string DatabaseName { get; set; } = "";

    public string TargetSourceId { get; set; } = "";

    public string TargetSourceName { get; set; } = "";

    public string TargetDatabase { get; set; } = "";

    public string Mode { get; set; } = "";

    public string PointKind { get; set; } = "";

    public DateTimeOffset? RequestedPointUtc { get; set; }

    public DateTimeOffset? RestoredPointUtc { get; set; }

    public bool StopsAtPoint { get; set; }

    public bool Drill { get; set; }

    public bool CheckRequested { get; set; }

    public bool LeaveRestoring { get; set; }

    public string Placement { get; set; } = "";

    public string Steps { get; set; } = "[]";

    public int StepCount { get; set; }

    public long DownloadBytes { get; set; }

    public long PlaintextBytes { get; set; }

    public long? DatabaseBytes { get; set; }

    public string Outcome { get; set; } = "";

    public string? FailedPhase { get; set; }

    public int? FailedStep { get; set; }

    public string? ErrorCode { get; set; }

    public string? ErrorDetail { get; set; }

    public string? Condition { get; set; }

    public string? CheckOutcome { get; set; }

    public int? CheckErrors { get; set; }

    public bool StagingRemoved { get; set; }

    public string StartedBy { get; set; } = "";

    public DateTimeOffset StartedUtc { get; set; }

    public DateTimeOffset? FinishedUtc { get; set; }

    public long? DownloadMs { get; set; }

    public long? RestoreMs { get; set; }

    public long? CheckMs { get; set; }

    public long Version { get; set; }
}

internal sealed class DrillRunEntity
{
    public long Id { get; set; }

    public string? OperationId { get; set; }

    public string SourceId { get; set; } = "";

    public string SourceName { get; set; } = "";

    public string Trigger { get; set; } = "";

    public string StartedBy { get; set; } = "";

    public DateTimeOffset StartedUtc { get; set; }

    public DateTimeOffset? FinishedUtc { get; set; }

    public string Outcome { get; set; } = "";

    public string? ErrorCode { get; set; }

    public string Settings { get; set; } = "{}";

    public string Items { get; set; } = "[]";

    public long Version { get; set; }
}
