namespace Laganor.Engines.MySql;

public static class MySqlErrorNames
{
    public const string ServerProductMismatch = "server-product-mismatch";
    public const string ServerVersionUnsupported = "server-version-unsupported";
    public const string ToolNotFound = "tool-not-found";
    public const string ToolWrongProduct = "tool-wrong-product";
    public const string ToolIncompatible = "tool-incompatible";
    public const string ToolArgumentsNotUnicode = "tool-arguments-not-unicode";
    public const string ToolFailed = "tool-failed";
    public const string ToolTimeout = "tool-timeout";
    public const string DumpIncomplete = "dump-incomplete";
    public const string DumpImplausiblySmall = "dump-implausibly-small";
    public const string DumpNotRecognized = "dump-not-recognized";
    public const string AuthenticationFailed = "authentication-failed";
    public const string ServerUnreachable = "server-unreachable";
    public const string TlsFailed = "tls-failed";
    public const string PrivilegeMissing = "privilege-missing";
    public const string SchemaNotFound = "schema-not-found";
    public const string PacketTooLarge = "packet-too-large";
    public const string ConnectionLost = "connection-lost";
    public const string LockNotPermitted = "lock-not-permitted";
    public const string RestoreFailed = "restore-failed";
    public const string TrialLoadFailed = "trial-load-failed";
    public const string GlobalsRestoreIsSeparate = "globals-restore-is-separate";
    public const string AccountExists = "account-exists";
    public const string IntegratedAuthenticationUnsupported = "integrated-authentication-unsupported";
    public const string InvalidName = "invalid-name";
    public const string DifferentialNotSupported = "differential-not-supported";
    public const string BinaryLogOff = "binlog-off";
    public const string BinaryLogPurged = "binlog-purged";
    public const string BinaryLogFormat = "binlog-format-not-row";
    public const string BinaryLogPositionNotExact = "binlog-position-not-exact";
    public const string BinaryLogPrivilege = "binlog-privilege-missing";
    public const string BinaryLogReadFailed = "binlog-read-failed";
    public const string BinaryLogApplyFailed = "binlog-apply-failed";
    public const string BinaryLogServerChanged = "binlog-server-changed";
    public const string NoRestoringState = "no-restoring-state";
    public const string NoFilePlacement = "no-file-placement";
    public const string DiskSpaceNotReported = "disk-space-not-reported";
    public const string RestoreNameReserved = "restore-name-reserved";
    public const string RestoreCreatePermissionMissing = "restore-create-permission-missing";
    public const string RestoreReplacePermissionMissing = "restore-replace-permission-missing";
}

public static class MySqlCheckNames
{
    public const string Tls = "tls";
    public const string Product = "product";
    public const string ServerVersion = "server-version";
    public const string DumpTool = "dump-tool";
    public const string RestoreTool = "restore-tool";
    public const string Consistency = "consistency";
    public const string PacketSize = "max-allowed-packet";
    public const string Replication = "replication";
    public const string BinaryLog = "binary-log";
    public const string BinaryLogBackup = "binary-log-backup";
    public const string Routines = "routines";
    public const string Accounts = "accounts";
    public const string ManagedService = "managed-service";
}

public static class MySqlFindingNames
{
    public const string LogBackupReady = "log-backup-ready";
    public const string LogBackupBinlogOff = "log-backup-binlog-off";
    public const string LogBackupFormat = "log-backup-format-not-row";
    public const string LogBackupPositionNotExact = "log-backup-position-not-exact";
    public const string LogBackupPrivilege = "log-backup-privilege-missing";
    public const string LogBackupTool = "log-backup-tool-missing";
    public const string LogBackupRetentionShort = "log-backup-retention-short";
    public const string TlsOn = "tls-on";
    public const string TlsOff = "tls-off";
    public const string ProductMatches = "product-matches";
    public const string ProductMismatch = "server-product-mismatch";
    public const string VersionSupported = "server-version-supported";
    public const string VersionUnsupported = "server-version-unsupported";
    public const string ToolOk = "tool-ok";
    public const string ToolNotFound = "tool-not-found";
    public const string ToolWrongProduct = "tool-wrong-product";
    public const string ToolIncompatible = "tool-incompatible";
    public const string ToolArgumentsNotUnicode = "tool-arguments-not-unicode";
    public const string AllTransactional = "all-transactional";
    public const string NonTransactionalTables = "non-transactional-tables";
    public const string NonTransactionalTablesLocked = "non-transactional-tables-locked";
    public const string PrivilegesSufficient = "privileges-sufficient";
    public const string PrivilegeMissing = "privilege-missing";
    public const string PrivilegesUnknown = "privileges-unknown";
    public const string PacketOk = "max-allowed-packet-ok";
    public const string PacketTooSmall = "max-allowed-packet-too-small";
    public const string NotReplica = "not-replica";
    public const string Replica = "replica";
    public const string ReplicaUnknown = "replica-unknown";
    public const string BinaryLogOff = "binary-log-off";
    public const string BinaryLogPositionExact = "binary-log-position-exact";
    public const string BinaryLogPositionApproximate = "binary-log-position-approximate";
    public const string BinaryLogPositionUnavailable = "binary-log-position-unavailable";
    public const string BinaryLogPositionDisabled = "binary-log-position-disabled";
    public const string RoutinesVisible = "routines-visible";
    public const string RoutineVisibilityLimited = "routine-visibility-limited";
    public const string AccountsReadable = "accounts-readable";
    public const string AccountsNotReadable = "accounts-not-readable";
    public const string ManagedServiceDetected = "managed-service-detected";
}

public static class MySqlArgumentNames
{
    public const string Product = "product";
    public const string ExpectedProduct = "expectedProduct";
    public const string Version = "version";
    public const string MinimumVersion = "minimumVersion";
    public const string ToolPath = "toolPath";
    public const string ToolVersion = "toolVersion";
    public const string ToolProduct = "toolProduct";
    public const string Tables = "tables";
    public const string Privileges = "privileges";
    public const string Bytes = "bytes";
    public const string Limit = "limit";
    public const string Service = "service";
    public const string Searched = "searched";
    public const string Format = "format";
    public const string Names = "names";
    public const string KeptHours = "keptHours";
    public const string GapHours = "gapHours";
}

public static class MySqlMetadataNames
{
    public const string ServerProduct = "serverProduct";
    public const string ServerVersion = "serverVersion";
    public const string Schema = "schema";
    public const string ToolVersion = "toolVersion";
    public const string ToolProduct = "toolProduct";
    public const string Consistency = "consistency";
    public const string SnapshotConsistent = "snapshotConsistent";
    public const string NonTransactionalTables = "nonTransactionalTables";
    public const string CharacterSet = "characterSet";
    public const string Collation = "collation";
    public const string BinaryLogFile = "binlogFile";
    public const string BinaryLogPosition = "binlogPosition";
    public const string BinaryLogPositionSource = "binlogPositionSource";
    public const string GtidExecuted = "gtidExecuted";
    public const string GtidBinlogPos = "gtidBinlogPos";
    public const string ToolWarnings = "toolWarnings";
    public const string Accounts = "accounts";
    public const string TrialLoad = "trialLoad";
    public const string ArtifactKind = "artifactKind";
}

public static class MySqlArtifactKinds
{
    public const string SchemaDump = "schema-dump";
    public const string Accounts = "accounts";
}

public static class BinaryLogPositionSources
{
    public const string Snapshot = "snapshot";
    public const string BeforeSnapshot = "before-snapshot";
}
