using System.Globalization;
using System.Text;
using Laganor.Core.Engines;

namespace Laganor.Engines.SqlServer;

internal static class SqlStatements
{
    public const int MaxIdentifierLength = 128;
    public const int ProgressStatsInterval = 5;

    public const string DatabaseParameter = "@database";
    public const string OriginalParameter = "@original";
    public const string PathParameter = "@path";
    public const string LoginParameter = "@login";
    public const string PasswordParameter = "@password";
    public const string LogicalNameParameterPrefix = "@logical";
    public const string PhysicalPathParameterPrefix = "@physical";
    public const string StopAtParameter = "@stopat";

    public const string ConnectionProbe = """
        SELECT CAST(SERVERPROPERTY('ProductVersion') AS nvarchar(128)),
               CAST(SERVERPROPERTY('Edition') AS nvarchar(128)),
               SUSER_SNAME();
        """;

    public const string HostPlatform = "SELECT TOP (1) host_platform FROM sys.dm_os_host_info;";

    public const string Environment = """
        SELECT CAST(COALESCE(SERVERPROPERTY('ComputerNamePhysicalNetBIOS'), SERVERPROPERTY('MachineName')) AS nvarchar(128)),
               CAST(SERVERPROPERTY('Edition') AS nvarchar(128)),
               CAST(SERVERPROPERTY('EngineEdition') AS int),
               CAST(SERVERPROPERTY('ProductVersion') AS nvarchar(128)),
               SUSER_SNAME(),
               ISNULL(IS_SRVROLEMEMBER('sysadmin'), 0),
               DEFAULT_DOMAIN(),
               ISNULL(HAS_PERMS_BY_NAME(N'master', N'DATABASE', N'CREATE DATABASE'), 0),
               CAST(SERVERPROPERTY('InstanceName') AS nvarchar(128)),
               CAST(CONNECTIONPROPERTY('client_net_address') AS nvarchar(64)),
               ISNULL(CAST(SERVERPROPERTY('IsClustered') AS int), 0);
        """;

    public const string ServiceAccount = """
        SELECT TOP (1) service_account
        FROM sys.dm_server_services
        WHERE servicename LIKE N'SQL Server (%'
        ORDER BY servicename;
        """;

    public const string BackupPermissions = """
        SELECT name, ISNULL(HAS_PERMS_BY_NAME(QUOTENAME(name), 'DATABASE', 'BACKUP DATABASE'), 0)
        FROM sys.databases;
        """;

    public const string Databases = """
        SELECT d.name,
               d.database_id,
               d.state_desc,
               CAST(SUM(CAST(mf.size AS bigint)) AS bigint) * 8 * 1024 AS size_bytes,
               ISNULL(HAS_DBACCESS(d.name), 0) AS has_access,
               d.recovery_model_desc,
               CAST(d.is_read_only AS int) AS is_read_only
        FROM sys.databases d
        LEFT JOIN sys.master_files mf ON mf.database_id = d.database_id
        GROUP BY d.name, d.database_id, d.state_desc, d.recovery_model_desc, d.is_read_only;
        """;

    public const string DatabaseExists = "SELECT DB_ID(@database);";

    public const string AvailabilityDatabases = """
        SELECT d.name,
               CAST(sys.fn_hadr_is_primary_replica(d.name) AS int),
               CAST(sys.fn_hadr_backup_is_preferred_replica(d.name) AS int)
        FROM sys.databases d
        WHERE d.replica_id IS NOT NULL;
        """;

    public const string IsPrimaryReplica = "SELECT CAST(sys.fn_hadr_is_primary_replica(@database) AS int);";

    public const string DefaultFileDirectories = """
        SELECT CAST(SERVERPROPERTY('InstanceDefaultDataPath') AS nvarchar(4000)),
               CAST(SERVERPROPERTY('InstanceDefaultLogPath') AS nvarchar(4000)),
               (SELECT TOP (1) physical_name FROM sys.master_files WHERE database_id = 1 AND file_id = 1);
        """;

    public const string VerifyWithChecksum = "RESTORE VERIFYONLY FROM DISK = @path WITH CHECKSUM;";
    public const string VerifyUrlWithChecksum = "RESTORE VERIFYONLY FROM URL = @path WITH CHECKSUM;";
    public const string VerifyUrlWithoutChecksum = "RESTORE VERIFYONLY FROM URL = @path;";

    public const string VerifyWithoutChecksum = "RESTORE VERIFYONLY FROM DISK = @path;";

    public const string FileListOnly = "RESTORE FILELISTONLY FROM DISK = @path;";

    public const string CallerIsSysAdmin = "SELECT ISNULL(IS_SRVROLEMEMBER('sysadmin'), 0), SUSER_SNAME();";

    public const string LoginExists = "SELECT SUSER_ID(@login);";

    public const string CreateWindowsLogin = """
        DECLARE @sql nvarchar(max) = N'CREATE LOGIN ' + QUOTENAME(@login) + N' FROM WINDOWS;';
        EXEC (@sql);
        """;

    public const string CreateSqlLogin = """
        DECLARE @sql nvarchar(max) = N'CREATE LOGIN ' + QUOTENAME(@login)
            + N' WITH PASSWORD = ' + QUOTENAME(@password, '''')
            + N', CHECK_POLICY = ON, CHECK_EXPIRATION = OFF;';
        EXEC (@sql);
        """;

    public const string GrantCreateAnyDatabase = """
        DECLARE @sql nvarchar(max) = N'GRANT CREATE ANY DATABASE TO ' + QUOTENAME(@login) + N';';
        EXEC (@sql);
        """;

    public const string GrantBackupOperator = """
        DECLARE @user sysname = (SELECT TOP (1) name FROM sys.database_principals WHERE sid = SUSER_SID(@login));
        IF @user IS NULL AND EXISTS (SELECT 1 FROM sys.database_principals WHERE name = @login AND type IN (N'S', N'U') AND SUSER_SNAME(sid) IS NULL)
        BEGIN
            DECLARE @remap nvarchar(max) = N'ALTER USER ' + QUOTENAME(@login) + N' WITH LOGIN = ' + QUOTENAME(@login) + N';';
            EXEC (@remap);
            SET @user = @login;
        END
        IF @user IS NULL
        BEGIN
            DECLARE @sql nvarchar(max) = N'CREATE USER ' + QUOTENAME(@login) + N' FOR LOGIN ' + QUOTENAME(@login) + N';';
            EXEC (@sql);
            SET @user = @login;
        END
        IF @user <> N'dbo' AND IS_ROLEMEMBER(N'db_backupoperator', @user) = 0
            EXEC sp_addrolemember N'db_backupoperator', @user;
        """;

    public static string QuoteIdentifier(string name)
    {
        ValidateIdentifier(name);
        return "[" + name.Replace("]", "]]", StringComparison.Ordinal) + "]";
    }

    public static void ValidateIdentifier(string name, string parameterName = "name")
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name, parameterName);
        if (name.Length > MaxIdentifierLength)
        {
            throw new ArgumentException(
                $"SQL Server identifiers are at most {MaxIdentifierLength} characters long.",
                parameterName);
        }
    }

    public static string DatabaseFileSize(string database)
        => $"SELECT CAST(SUM(CAST(size AS bigint)) AS bigint) * 8 * 1024 FROM {QuoteIdentifier(database)}.sys.database_files;";

    public static IReadOnlyList<string> BackupOptions(bool copyOnly, bool checksum, bool compression)
    {
        var options = new List<string>
        {
            "FORMAT",
            "INIT",
            string.Create(CultureInfo.InvariantCulture, $"STATS = {ProgressStatsInterval}"),
        };

        if (copyOnly)
        {
            options.Add("COPY_ONLY");
        }

        if (checksum)
        {
            options.Add("CHECKSUM");
        }

        if (compression)
        {
            options.Add("COMPRESSION");
        }

        return options;
    }

    public static string BackupDatabase(bool copyOnly, bool checksum, bool compression)
        => $"BACKUP DATABASE {DatabaseParameter} TO DISK = {PathParameter} WITH {string.Join(", ", BackupOptions(copyOnly, checksum, compression))};";

    public static string BackupDifferential(bool checksum, bool compression)
        => $"BACKUP DATABASE {DatabaseParameter} TO DISK = {PathParameter} WITH DIFFERENTIAL, {string.Join(", ", BackupOptions(copyOnly: false, checksum, compression))};";

    public const int UrlMaxTransferSize = 20 * 1024 * 1024;
    public const int UrlDefaultTransferSize = 10 * 1024 * 1024;
    public const int UrlMaxParts = 10_000;
    public const int UrlMaxLength = 259;
    public const int CredentialNameMaxLength = 128;
    public const string CredentialNameParameter = "@credential";
    public const string CertificateExists = "SELECT COUNT(*) FROM master.sys.certificates WHERE name = @certificate;";
    public const string ProductMajorVersion = "SELECT CAST(SERVERPROPERTY('ProductMajorVersion') AS int);";
    public const string DropCredentialIfExists = "IF EXISTS (SELECT 1 FROM sys.credentials WHERE name = @credential) BEGIN DECLARE @drop nvarchar(400) = N'DROP CREDENTIAL ' + QUOTENAME(@credential); EXEC (@drop); END;";

    public static string CreateCredential(string name, string identity, string secret)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        if (name.Length > 128 || secret.Contains('\0', StringComparison.Ordinal))
        {
            throw new ArgumentException("The credential name or secret cannot be used.", nameof(name));
        }

        return "CREATE CREDENTIAL [" + name.Replace("]", "]]", StringComparison.Ordinal) + "] WITH IDENTITY = N'"
               + identity.Replace("'", "''", StringComparison.Ordinal) + "', SECRET = N'" + secret.Replace("'", "''", StringComparison.Ordinal) + "';";
    }

    public static string FromUrl(string statement)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(statement);
        return statement.Contains(" FROM DISK = ", StringComparison.Ordinal)
            ? statement.Replace(" FROM DISK = ", " FROM URL = ", StringComparison.Ordinal)
            : throw new ArgumentException("The statement does not read from disk.", nameof(statement));
    }

    public static string BackupToUrl(BackupKind kind, bool copyOnly, bool checksum, bool compression, string? certificate)
    {
        var options = new List<string>(BackupOptions(kind == BackupKind.Full && copyOnly, checksum, compression));
        if (compression)
        {
            options.Add(string.Create(CultureInfo.InvariantCulture, $"MAXTRANSFERSIZE = {UrlMaxTransferSize}"));
        }
        if (kind == BackupKind.Differential)
        {
            options.Insert(0, "DIFFERENTIAL");
        }

        if (certificate is not null)
        {
            options.Add("ENCRYPTION (ALGORITHM = AES_256, SERVER CERTIFICATE = " + QuoteIdentifier(certificate) + ")");
        }

        var verb = kind == BackupKind.Log ? "BACKUP LOG" : "BACKUP DATABASE";
        return $"{verb} {DatabaseParameter} TO URL = {PathParameter} WITH {string.Join(", ", options)};";
    }

    public static string BackupLog(bool checksum, bool compression)
        => $"BACKUP LOG {DatabaseParameter} TO DISK = {PathParameter} WITH {string.Join(", ", BackupOptions(copyOnly: false, checksum, compression))};";

    public const string BackupSetByPath = """
        SELECT TOP (1)
               CONVERT(nvarchar(40), bs.first_lsn),
               CONVERT(nvarchar(40), bs.last_lsn),
               CONVERT(nvarchar(40), bs.checkpoint_lsn),
               CONVERT(nvarchar(40), bs.database_backup_lsn),
               CONVERT(nvarchar(40), bs.differential_base_lsn),
               CONVERT(nvarchar(40), bs.differential_base_guid),
               CONVERT(nvarchar(40), bs.backup_set_uuid),
               bs.recovery_model,
               CAST(bs.is_copy_only AS int),
               bs.type
        FROM msdb.dbo.backupset bs
        JOIN msdb.dbo.backupmediafamily mf ON mf.media_set_id = bs.media_set_id
        WHERE mf.physical_device_name = @path AND bs.database_name = @database
        ORDER BY bs.backup_set_id DESC;
        """;

    public const string HeaderOnly = "RESTORE HEADERONLY FROM DISK = @path;";

    public const string HeaderOnlyUrl = "RESTORE HEADERONLY FROM URL = @path;";

    public const string RunningLogBackups = """
        SELECT COUNT(*)
        FROM sys.dm_tran_locks
        WHERE resource_type = 'DATABASE' AND resource_subtype = 'BULKOP_BACKUP_LOG' AND resource_database_id = DB_ID(@database);
        """;

    public const string ChainState = """
        SELECT d.recovery_model_desc,
               CONVERT(nvarchar(40), rs.last_log_backup_lsn),
               CAST(CASE WHEN rs.database_id IS NULL THEN 0 ELSE 1 END AS int)
        FROM sys.databases d
        LEFT JOIN sys.database_recovery_status rs ON rs.database_id = d.database_id
        WHERE d.name = @database;
        """;

    public static string DifferentialBase(string database)
        => $"SELECT CONVERT(nvarchar(40), differential_base_guid), CONVERT(nvarchar(40), differential_base_lsn) FROM {QuoteIdentifier(database)}.sys.database_files WHERE file_id = 1;";

    public const string ServerUtcOffsetSeconds = "SELECT DATEDIFF(SECOND, SYSUTCDATETIME(), SYSDATETIME());";

    public static string RestoreChainFull(int fileCount)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(fileCount);
        var sql = new StringBuilder("RESTORE DATABASE ")
            .Append(DatabaseParameter)
            .Append(" FROM DISK = ")
            .Append(PathParameter)
            .Append(" WITH ");
        for (var i = 0; i < fileCount; i++)
        {
            sql.Append(CultureInfo.InvariantCulture, $"MOVE {LogicalNameParameter(i)} TO {PhysicalPathParameter(i)}, ");
        }

        return sql.Append(CultureInfo.InvariantCulture, $"NORECOVERY, STATS = {ProgressStatsInterval};").ToString();
    }

    public static string RestoreChainDifferential
        => $"RESTORE DATABASE {DatabaseParameter} FROM DISK = {PathParameter} WITH NORECOVERY, STATS = {ProgressStatsInterval};";

    public static string RestoreChainLog(bool stopAt)
        => stopAt
            ? $"RESTORE LOG {DatabaseParameter} FROM DISK = {PathParameter} WITH NORECOVERY, STOPAT = {StopAtParameter}, STATS = {ProgressStatsInterval};"
            : $"RESTORE LOG {DatabaseParameter} FROM DISK = {PathParameter} WITH NORECOVERY, STATS = {ProgressStatsInterval};";

    public static string RecoverDatabase => $"RESTORE DATABASE {DatabaseParameter} WITH RECOVERY;";

    public static string ProbeBackup(bool compression)
    {
        var options = new List<string> { "FORMAT", "INIT", "COPY_ONLY" };
        if (compression)
        {
            options.Add("COMPRESSION");
        }

        return $"BACKUP DATABASE {DatabaseParameter} TO DISK = {PathParameter} WITH {string.Join(", ", options)};";
    }

    public static string RestoreDatabase(int fileCount)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(fileCount);

        var sql = new StringBuilder("RESTORE DATABASE ")
            .Append(DatabaseParameter)
            .Append(" FROM DISK = ")
            .Append(PathParameter)
            .Append(" WITH ");

        for (var i = 0; i < fileCount; i++)
        {
            sql.Append(CultureInfo.InvariantCulture, $"MOVE {LogicalNameParameter(i)} TO {PhysicalPathParameter(i)}, ");
        }

        return sql.Append(CultureInfo.InvariantCulture, $"RECOVERY, STATS = {ProgressStatsInterval};").ToString();
    }

    public static string LogicalNameParameter(int index)
        => string.Create(CultureInfo.InvariantCulture, $"{LogicalNameParameterPrefix}{index}");

    public static string PhysicalPathParameter(int index)
        => string.Create(CultureInfo.InvariantCulture, $"{PhysicalPathParameterPrefix}{index}");

    public const string RestoreTargetFacts = """
        SELECT SUSER_SNAME(),
               CAST(ISNULL(HAS_PERMS_BY_NAME(NULL, NULL, 'CREATE ANY DATABASE'), 0) AS int),
               CAST(CASE WHEN IS_SRVROLEMEMBER('sysadmin') = 1 OR IS_SRVROLEMEMBER('dbcreator') = 1 THEN 1 ELSE 0 END AS int),
               (SELECT state_desc FROM sys.databases WHERE name = @database),
               CAST(CASE WHEN EXISTS (SELECT 1 FROM sys.databases WHERE name = @database AND owner_sid = SUSER_SID()) THEN 1 ELSE 0 END AS int),
               CAST(ISNULL(IS_SRVROLEMEMBER('sysadmin'), 0) AS int),
               CAST(ISNULL(HAS_PERMS_BY_NAME(NULL, NULL, 'ALTER ANY DATABASE'), 0) AS int),
               (SELECT CAST(HAS_PERMS_BY_NAME(QUOTENAME(name), 'DATABASE', 'CONTROL') AS int) FROM sys.databases WHERE name = @original AND state = 0);
        """;

    public const string DatabaseState = "SELECT state_desc FROM sys.databases WHERE name = @database;";

    public const string DatabaseFiles = """
        SELECT name, physical_name, type_desc, CAST(size AS bigint) * 8192
        FROM sys.master_files
        WHERE database_id = DB_ID(@database)
        ORDER BY file_id;
        """;

    public const string OtherSessions = "SELECT COUNT(*) FROM sys.dm_exec_sessions WHERE database_id = DB_ID(@database) AND session_id <> @@SPID;";

    public const string FolderExists = "SELECT TOP (1) CAST(file_is_a_directory AS int) FROM sys.dm_os_file_exists(@path);";

    public const string Volumes = """
        SELECT COALESCE(vs.volume_mount_point, mf.physical_name), CAST(vs.available_bytes AS bigint)
        FROM sys.master_files mf
        CROSS APPLY sys.dm_os_volume_stats(mf.database_id, mf.file_id) vs
        WHERE vs.available_bytes IS NOT NULL;
        """;

    public const string SetSingleUser = """
        DECLARE @sql nvarchar(max) = N'ALTER DATABASE ' + QUOTENAME(@database) + N' SET SINGLE_USER WITH ROLLBACK IMMEDIATE;';
        EXEC (@sql);
        """;

    public const string SetMultiUser = """
        DECLARE @sql nvarchar(max) = N'ALTER DATABASE ' + QUOTENAME(@database) + N' SET MULTI_USER;';
        EXEC (@sql);
        """;

    public const string DropDatabase = """
        DECLARE @sql nvarchar(max) = N'DROP DATABASE ' + QUOTENAME(@database) + N';';
        EXEC (@sql);
        """;

    public const string CheckDatabase = """
        DECLARE @sql nvarchar(max) = N'DBCC CHECKDB (' + QUOTENAME(@database) + N') WITH NO_INFOMSGS, ALL_ERRORMSGS;';
        EXEC (@sql);
        """;

    public static string RestoreFull(int fileCount, bool replace)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(fileCount);
        var sql = new StringBuilder("RESTORE DATABASE ")
            .Append(DatabaseParameter)
            .Append(" FROM DISK = ")
            .Append(PathParameter)
            .Append(" WITH ");
        for (var i = 0; i < fileCount; i++)
        {
            sql.Append(CultureInfo.InvariantCulture, $"MOVE {LogicalNameParameter(i)} TO {PhysicalPathParameter(i)}, ");
        }

        if (replace)
        {
            sql.Append("REPLACE, ");
        }

        return sql.Append(CultureInfo.InvariantCulture, $"NORECOVERY, STATS = {ProgressStatsInterval};").ToString();
    }
}
