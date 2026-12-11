namespace Laganor.Engines.PostgreSql;

public static class PostgreSqlPreflightChecks
{
    public const string Tls = "postgresql.tls";
    public const string ServerVersion = "postgresql.server-version";
    public const string ClientTools = "postgresql.client-tools";
    public const string RowLevelSecurity = "postgresql.row-level-security";
    public const string LargeObjects = "postgresql.large-objects";
    public const string Standby = "postgresql.standby";
    public const string Globals = "postgresql.globals";
    public const string ManagedService = "postgresql.managed-service";
    public const string PhysicalBackup = "postgresql.physical-backup";
    public const string RecoveryRuntime = "postgresql.recovery-runtime";
}

public static class PostgreSqlPreflightFindings
{
    public const string PhysicalReady = "postgresql.physical-ready";
    public const string SlotNotYetCreated = "postgresql.slot-not-yet-created";
    public const string SlotUnbounded = "postgresql.slot-unbounded";
    public const string RecoveryLocalReady = "postgresql.recovery-local-ready";
    public const string RecoveryContainerReady = "postgresql.recovery-container-ready";

    public const string TlsVerified = "postgresql.tls-verified";
    public const string TlsUnverified = "postgresql.tls-unverified";
    public const string TlsNotUsed = "postgresql.tls-not-used";

    public const string ServerVersionSupported = "postgresql.server-version-supported";
    public const string ServerVersionUnsupported = "postgresql.server-version-unsupported";
    public const string ServerVersionUntested = "postgresql.server-version-untested";

    public const string ClientToolsOk = "postgresql.client-tools-ok";
    public const string ClientToolsNotFound = "postgresql.client-tools-not-found";
    public const string ClientToolsTooOld = "postgresql.client-tools-too-old";

    public const string BackupPermissionSuperuser = "postgresql.backup-permission-superuser";
    public const string BackupPermissionReadAllData = "postgresql.backup-permission-read-all-data";
    public const string TablesNotReadable = "postgresql.tables-not-readable";
    public const string DatabaseConnectDenied = "postgresql.database-connect-denied";

    public const string RowLevelSecurityNone = "postgresql.row-level-security-none";
    public const string RowLevelSecurityBypassed = "postgresql.row-level-security-bypassed";
    public const string RowLevelSecurityBlocksDump = "postgresql.row-level-security-blocks-dump";

    public const string LargeObjectsNone = "postgresql.large-objects-none";
    public const string LargeObjectsReadable = "postgresql.large-objects-readable";
    public const string LargeObjectsNotReadable = "postgresql.large-objects-not-readable";

    public const string Primary = "postgresql.primary";
    public const string StandbyProtected = "postgresql.standby-protected";
    public const string StandbyConflictsPossible = "postgresql.standby-conflicts-possible";

    public const string GlobalsWithRolePasswords = "postgresql.globals-with-role-passwords";
    public const string GlobalsWithoutRolePasswords = "postgresql.globals-without-role-passwords";

    public const string SelfManaged = "postgresql.self-managed";
    public const string ManagedServiceDetected = "postgresql.managed-service-detected";

    public static IReadOnlyList<string> All { get; } = typeof(PostgreSqlPreflightFindings)
        .GetFields()
        .Where(f => f.IsLiteral)
        .Select(f => (string)f.GetRawConstantValue()!)
        .ToList();
}

public static class PostgreSqlErrorCodes
{
    public const string DifferentialNotSupported = "postgresql.differential-not-supported";
    public const string PhysicalToolsNotFound = "postgresql.physical-tools-not-found";
    public const string PhysicalBackupDamaged = "postgresql.physical-backup-damaged";
    public const string ReplicationNotAllowed = "postgresql.replication-not-allowed";
    public const string ReplicationPrivilegeMissing = "postgresql.replication-privilege-missing";
    public const string WalSendersExhausted = "postgresql.wal-senders-exhausted";
    public const string WalSlotMissing = "postgresql.wal-slot-missing";
    public const string WalSlotBusy = "postgresql.wal-slot-busy";
    public const string WalLost = "postgresql.wal-lost";
    public const string WalServerChanged = "postgresql.wal-server-changed";
    public const string WalTimelineChanged = "postgresql.wal-timeline-changed";
    public const string WalLevelTooLow = "postgresql.wal-level-too-low";
    public const string RecoveryProgramsNotFound = "postgresql.recovery-programs-not-found";
    public const string RecoveryContainerUnavailable = "postgresql.recovery-container-unavailable";
    public const string RecoveryFailed = "postgresql.recovery-failed";
    public const string RecoveryTargetNotReached = "postgresql.recovery-target-not-reached";
    public const string RecoveryDatabaseMissing = "postgresql.recovery-database-missing";
    public const string ConnectionFailed = "postgresql.connection-failed";
    public const string AuthenticationFailed = "postgresql.authentication-failed";
    public const string TlsFailed = "postgresql.tls-failed";
    public const string ConnectionRejected = "postgresql.connection-rejected";
    public const string DatabaseNotFound = "postgresql.database-not-found";
    public const string PermissionDenied = "postgresql.permission-denied";
    public const string RowLevelSecurity = "postgresql.row-level-security";
    public const string LockTimeout = "postgresql.lock-timeout";
    public const string StandbyConflict = "postgresql.standby-conflict";
    public const string ToolFailed = "postgresql.tool-failed";
    public const string ToolTimeout = "postgresql.tool-timeout";
    public const string ToolVersionMismatch = "postgresql.tool-version-mismatch";
    public const string ClientToolsNotFound = "postgresql.client-tools-not-found";
    public const string ClientToolsTooOld = "postgresql.client-tools-too-old";
    public const string ServerVersionUnsupported = "postgresql.server-version-unsupported";
    public const string StagingWriteFailed = "postgresql.staging-write-failed";
    public const string CompressionUnsupported = "postgresql.compression-unsupported";
    public const string ArchiveUnreadable = "postgresql.archive-unreadable";
    public const string UnsupportedValue = "postgresql.unsupported-value";
    public const string GlobalsNotADatabase = "postgresql.globals-not-a-database";
    public const string GlobalsScriptUnsafe = "postgresql.globals-script-unsafe";
    public const string ExtensionsMissing = "postgresql.extensions-missing";
    public const string RestoreFailed = "postgresql.restore-failed";
    public const string RestoreCompletedWithErrors = "postgresql.restore-completed-with-errors";
    public const string LocaleUnavailable = "postgresql.locale-unavailable";
    public const string AdminCannotCreateRoles = "postgresql.admin-cannot-create-roles";
    public const string NoRestoringState = "postgresql.no-restoring-state";
    public const string ConsistencyCheckNotBuiltIn = "postgresql.consistency-check-not-built-in";
    public const string NoFilePlacement = "postgresql.no-file-placement";
    public const string DiskSpaceNotReported = "postgresql.disk-space-not-reported";
    public const string RestoreNameReserved = "postgresql.restore-name-reserved";
    public const string RestoreCreatePermissionMissing = "postgresql.restore-create-permission-missing";
    public const string RestoreReplacePermissionMissing = "postgresql.restore-replace-permission-missing";

    public static IReadOnlyList<string> All { get; } = typeof(PostgreSqlErrorCodes)
        .GetFields()
        .Where(f => f.IsLiteral)
        .Select(f => (string)f.GetRawConstantValue()!)
        .ToList();
}

public static class PostgreSqlPreflightArguments
{
    public const string ServerVersion = "postgresql.serverVersion";
    public const string SupportedRange = "postgresql.supportedRange";
    public const string SslMode = "postgresql.sslMode";
    public const string ToolDirectory = "postgresql.toolDirectory";
    public const string ToolVersion = "postgresql.toolVersion";
    public const string RequiredMajor = "postgresql.requiredMajor";
    public const string Tables = "postgresql.tables";
    public const string LargeObjectCount = "postgresql.largeObjectCount";
    public const string HotStandbyFeedback = "postgresql.hotStandbyFeedback";
    public const string MaxStandbyStreamingDelay = "postgresql.maxStandbyStreamingDelay";
    public const string ManagedService = "postgresql.managedService";
    public const string Limits = "postgresql.limits";
    public const string RoleName = "postgresql.roleName";
    public const string SlotName = "postgresql.slotName";
    public const string RetainedBytes = "postgresql.retainedBytes";
    public const string ContainerImage = "postgresql.containerImage";
}

public static class PostgreSqlMetadataKeys
{
    public const string Format = "postgresql.format";
    public const string ArchiveVersion = "postgresql.archiveVersion";
    public const string TocEntries = "postgresql.tocEntries";
    public const string ServerVersion = "postgresql.serverVersion";
    public const string DumpVersion = "postgresql.dumpVersion";
    public const string Compression = "postgresql.compression";
    public const string Encoding = "postgresql.encoding";
    public const string Extensions = "postgresql.extensions";
    public const string LargeObjects = "postgresql.largeObjects";
    public const string FromStandby = "postgresql.fromStandby";
    public const string RolePasswords = "postgresql.rolePasswords";
    public const string Roles = "postgresql.roles";
    public const string Tablespaces = "postgresql.tablespaces";

    public const string CustomFormat = "custom";
    public const string GlobalsFormat = "globals-sql";
    public const string RolePasswordsIncluded = "included";
    public const string RolePasswordsOmitted = "omitted";
}

public static class PostgreSqlEnvironmentDetails
{
    public const string ServerVersionNumber = "postgresql.serverVersionNum";
    public const string IsStandby = "postgresql.isStandby";
    public const string RoleAttributes = "postgresql.roleAttributes";
    public const string MemberOf = "postgresql.memberOf";
    public const string ManagedService = "postgresql.managedService";
    public const string PasswordHashesReadable = "postgresql.passwordHashesReadable";
    public const string Ssl = "postgresql.ssl";
    public const string HotStandbyFeedback = "postgresql.hotStandbyFeedback";
    public const string MaxStandbyStreamingDelay = "postgresql.maxStandbyStreamingDelay";
}
