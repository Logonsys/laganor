namespace Laganor.Engines.SqlServer;

public static class SqlServerPreflightChecks
{
    public const string Compression = "sqlserver.compression";
    public const string AvailabilityGroup = "sqlserver.availability-group";
    public const string DirectWrite = "sqlserver.direct-write";
    public const string VerifyPermission = "sqlserver.verify-permission";
}

public static class SqlServerDirectWriteCodes
{
    public const string NeedsSqlServer2022 = "sqlserver.direct-write-needs-2022";
    public const string EncryptionUnavailable = "sqlserver.native-encryption-unavailable";
    public const string CertificateMissing = "sqlserver.native-encryption-certificate-missing";
    public const string ExpressUnsupported = "sqlserver.direct-write-express";
    public const string UrlTooLong = "sqlserver.direct-write-url-too-long";
    public const string TooLarge = "sqlserver.direct-write-too-large";

    public static IReadOnlyList<string> All { get; } = [NeedsSqlServer2022, EncryptionUnavailable, CertificateMissing, ExpressUnsupported, UrlTooLong, TooLarge];
}

public static class SqlServerAvailabilityCodes
{
    public const string NotPreferredReplica = "sqlserver.ag-not-preferred-replica";
    public const string SecondaryNoDifferential = "sqlserver.ag-secondary-no-differential";

    public static IReadOnlyList<string> All { get; } = [NotPreferredReplica, SecondaryNoDifferential];
}

public static class SqlServerPreflightFindings
{
    public const string DirectWriteUnencrypted = "sqlserver.direct-write-unencrypted";
    public const string DirectWriteNativeEncryption = "sqlserver.direct-write-native-encryption";
    public const string AvailabilityBackedUpHere = "sqlserver.ag-backed-up-here";
    public const string AvailabilitySomeElsewhere = "sqlserver.ag-some-elsewhere";
    public const string AvailabilityPreferenceIgnored = "sqlserver.ag-preference-ignored";
    public const string BackupPermissionGrantedSysAdmin = "sqlserver.backup-permission-granted-sysadmin";
    public const string BackupPermissionDenied = "sqlserver.backup-permission-denied";
    public const string VerifyPermissionGranted = "sqlserver.verify-permission-granted";
    public const string VerifyPermissionMissing = "sqlserver.verify-permission-missing";
    public const string CompressionUnsupported = "sqlserver.compression-unsupported";
    public const string VersionCompressionAvailable = "sqlserver.version-compression-available";
    public const string VersionCompressionUnavailable = "sqlserver.version-compression-unavailable";
}

public static class SqlServerPreflightArguments
{
    public const string Databases = "sqlserver.databases";
    public const string Role = "sqlserver.role";
    public const string ErrorNumber = "sqlserver.errorNumber";
}

public static class SqlServerErrorCodes
{
    public const string AdminNotSysAdmin = "sqlserver.admin-not-sysadmin";
}

public static class SqlServerDatabaseDetails
{
    public const string RecoveryModel = "sqlserver.recovery-model";
    public const string SqlLogin = "sqlserver.sql-login";
    public const string Permissions = "sqlserver.permissions";
}

public static class SqlServerEnvironmentDetails
{
    public const string EngineEdition = "sqlserver.engineEdition";
    public const string DefaultDomain = "sqlserver.defaultDomain";
    public const string SupportsBackupCompression = "sqlserver.supportsBackupCompression";
}

public static class SqlServerChainCodes
{
    public const string RecoveryModelSimple = "sqlserver.recovery-model-simple";
    public const string MasterFullOnly = "sqlserver.master-full-only";
    public const string RecoveryModelChanged = "sqlserver.recovery-model-changed";
    public const string LogChainNotStarted = "sqlserver.log-chain-not-started";
    public const string EligibleLog = "sqlserver.eligible-log";
    public const string EligibleDifferential = "sqlserver.eligible-differential";
    public const string MetadataUnavailable = "sqlserver.chain-metadata-unavailable";

    public static IReadOnlyList<string> All { get; } =
        [RecoveryModelSimple, MasterFullOnly, RecoveryModelChanged, LogChainNotStarted, EligibleLog, EligibleDifferential, MetadataUnavailable];
}

public static class SqlServerChainMetadata
{
    public const string FirstLsn = "sqlserver.firstLsn";
    public const string LastLsn = "sqlserver.lastLsn";
    public const string CheckpointLsn = "sqlserver.checkpointLsn";
    public const string DatabaseBackupLsn = "sqlserver.databaseBackupLsn";
    public const string DifferentialBaseLsn = "sqlserver.differentialBaseLsn";
    public const string DifferentialBaseGuid = "sqlserver.differentialBaseGuid";
    public const string BackupSetGuid = "sqlserver.backupSetGuid";
    public const string RecoveryModel = "sqlserver.recoveryModel";
    public const string CopyOnly = "sqlserver.copyOnly";
    public const string BackupType = "sqlserver.backupType";
    public const string BackupStartUtc = "sqlserver.backupStartUtc";
    public const string BackupFinishUtc = "sqlserver.backupFinishUtc";
    public const string Files = "sqlserver.files";
}
