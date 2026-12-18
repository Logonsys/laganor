namespace Laganor.Core.Preflight;

public enum CheckStatus
{
    Ok,
    Warning,
    Error,
    Skipped,
}

public sealed record PreflightCheck(
    string Kind,
    CheckStatus Status,
    string Finding,
    IReadOnlyDictionary<string, string>? Arguments = null,
    string? Detail = null)
{
    public bool Permanent { get; init; }
}

public static class PreflightCheckKinds
{
    public const string Engine = "core.engine";
    public const string Connection = "core.connection";
    public const string Version = "core.version";
    public const string ServerLocation = "core.server-location";
    public const string Scope = "core.scope";
    public const string BackupPermission = "core.backup-permission";
    public const string Staging = "core.staging";
    public const string StagingShare = "core.staging-share";
    public const string ServerWriteAccess = "core.server-write-access";
    public const string ServerFileReadable = "core.server-file-readable";
    public const string DiskSpace = "core.disk-space";
    public const string EncryptionKey = "core.encryption-key";
    public const string Storage = "core.storage";
    public const string Schedule = "core.schedule";
}

public static class PreflightFindings
{
    public const string UnknownEngine = "core.unknown-engine";

    public const string Connected = "core.connected";
    public const string ConnectionFailed = "core.connection-failed";
    public const string EnvironmentUnreadable = "core.environment-unreadable";

    public const string ServerIsLocal = "core.server-is-local";
    public const string ServerIsRemote = "core.server-is-remote";
    public const string ServerLocationUnknown = "core.server-location-unknown";

    public const string ScopeOk = "core.scope-ok";
    public const string ScopeOkSizeUnknown = "core.scope-ok-size-unknown";
    public const string ScopeEmpty = "core.scope-empty";
    public const string ScopeHasOfflineDatabases = "core.scope-has-offline-databases";
    public const string DatabaseListFailed = "core.database-list-failed";

    public const string BackupPermissionGranted = "core.backup-permission-granted";
    public const string BackupPermissionDenied = "core.backup-permission-denied";
    public const string BackupPermissionQueryFailed = "core.backup-permission-query-failed";
    public const string BackupPermissionSkippedNoOnlineDatabases = "core.backup-permission-skipped-no-online-databases";

    public const string StagingWritable = "core.staging-writable";
    public const string StagingNotWritable = "core.staging-not-writable";
    public const string ShareReady = "core.share-ready";

    public const string ServerWriteOk = "core.server-write-ok";
    public const string ServerWriteSkippedStagingNotWritable = "core.server-write-skipped-staging-not-writable";
    public const string ServerWriteSkippedNoProbeDatabase = "core.server-write-skipped-no-probe-database";
    public const string ServerWriteAccessDenied = "core.server-write-access-denied";
    public const string ServerWritePathNotFound = "core.server-write-path-not-found";
    public const string ServerWriteNetworkPathUnreachable = "core.server-write-network-path-unreachable";
    public const string ServerWriteShareAuthenticationFailed = "core.server-write-share-authentication-failed";
    public const string ServerWriteDiskFull = "core.server-write-disk-full";
    public const string ServerWriteLocalPathOnRemoteServer = "core.server-write-local-path-on-remote-server";
    public const string ServerWriteFileNotVisible = "core.server-write-file-not-visible";
    public const string ServerWriteFileNotReadable = "core.server-write-file-not-readable";
    public const string ServerWriteFailed = "core.server-write-failed";

    public const string VersionReported = "core.version-reported";

    public const string ServerFileReadableOk = "core.server-file-readable-ok";
    public const string ServerFileReadSkipped = "core.server-file-read-skipped";

    public const string DiskSpaceOk = "core.disk-space-ok";

    public const string DiskSpaceLowForRetention = "core.disk-space-low-for-retention";
    public const string DiskSpaceInsufficient = "core.disk-space-insufficient";
    public const string DiskSpaceSkippedSizesUnknown = "core.disk-space-skipped-sizes-unknown";
    public const string DiskSpaceSkippedFreeSpaceUnknown = "core.disk-space-skipped-free-space-unknown";

    public const string EncryptionKeyMissing = "core.encryption-key-missing";

    public const string StorageNotConfigured = "core.storage-not-configured";

    public const string ScheduleOverlapsOtherServers = "core.schedule-overlaps-other-servers";
    public const string ScheduleNoOverlap = "core.schedule-no-overlap";
}
