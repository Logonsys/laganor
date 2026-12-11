using System.Text;

namespace Laganor.Engines.MySql;

public static class MySqlStatements
{
    public const string SchemaParameter = "@schema";
    public const int MaxIdentifierLength = 64;

    public const string Basics =
        "SELECT VERSION(), @@version_comment, CURRENT_USER(), @@hostname, @@read_only, @@max_allowed_packet, @@log_bin";

    public const string Variables =
        "SHOW GLOBAL VARIABLES WHERE Variable_name IN ('super_read_only', 'gtid_mode', 'binlog_format', 'gtid_binlog_pos', 'basedir') "
        + "OR Variable_name LIKE 'rds\\_%' OR Variable_name LIKE 'aurora\\_%' OR Variable_name LIKE 'azure\\_%' OR Variable_name LIKE 'cloudsql\\_%'";

    public const string TlsStatus = "SHOW SESSION STATUS LIKE 'Ssl\\_version'";

    public const string ColumnStatisticsTable =
        "SELECT COUNT(*) FROM information_schema.TABLES WHERE TABLE_SCHEMA = 'information_schema' AND TABLE_NAME = 'COLUMN_STATISTICS'";

    public const string ShowGrants = "SHOW GRANTS";

    public const string CurrentRole = "SELECT CURRENT_ROLE()";

    public const string ReplicaStatus = "SHOW REPLICA STATUS";

    public const string SlaveStatus = "SHOW SLAVE STATUS";

    public const string BinaryLogStatus = "SHOW BINARY LOG STATUS";

    public const string MasterStatus = "SHOW MASTER STATUS";

    public const string BinlogStatus = "SHOW BINLOG STATUS";

    public const string GtidBinlogPos = "SELECT @@GLOBAL.gtid_binlog_pos";

    public const string ShowBinaryLogs = "SHOW BINARY LOGS";

    public const string FlushBinaryLogs = "FLUSH BINARY LOGS";

    public const string ServerUuid = "SELECT @@GLOBAL.server_uuid";

    public const string ServerId = "SELECT @@GLOBAL.server_id";

    public const string BinaryLogExpireSeconds = "SELECT @@GLOBAL.binlog_expire_logs_seconds";

    public const string GtidExecuted = "SELECT @@GLOBAL.gtid_executed";

    private const string SchemaSelect =
        "SELECT s.SCHEMA_NAME, s.DEFAULT_CHARACTER_SET_NAME, s.DEFAULT_COLLATION_NAME, "
        + "COALESCE(SUM(t.DATA_LENGTH + t.INDEX_LENGTH), 0), COUNT(t.TABLE_NAME), "
        + "GROUP_CONCAT(DISTINCT t.ENGINE ORDER BY t.ENGINE SEPARATOR ',') "
        + "FROM information_schema.SCHEMATA s "
        + "LEFT JOIN information_schema.TABLES t ON t.TABLE_SCHEMA = s.SCHEMA_NAME AND t.TABLE_TYPE = 'BASE TABLE' ";

    private const string SchemaGroup = "GROUP BY s.SCHEMA_NAME, s.DEFAULT_CHARACTER_SET_NAME, s.DEFAULT_COLLATION_NAME";

    public const string Schemas = SchemaSelect + SchemaGroup;

    public const string OneSchema = SchemaSelect + "WHERE s.SCHEMA_NAME = " + SchemaParameter + " " + SchemaGroup;

    public const string SchemaTables =
        "SELECT TABLE_NAME, ENGINE, TABLE_TYPE, AVG_ROW_LENGTH FROM information_schema.TABLES WHERE TABLE_SCHEMA = " + SchemaParameter;

    public const string SchemaRoutines =
        "SELECT COUNT(*), SUM(ROUTINE_DEFINITION IS NULL) FROM information_schema.ROUTINES WHERE ROUTINE_SCHEMA = " + SchemaParameter;

    public const string SchemaExists =
        "SELECT COUNT(*) FROM information_schema.SCHEMATA WHERE SCHEMA_NAME = " + SchemaParameter;

    public const string MySqlAccounts =
        "SELECT u.User, u.Host, EXISTS (SELECT 1 FROM mysql.role_edges r WHERE r.FROM_USER = u.User AND r.FROM_HOST = u.Host) "
        + "FROM mysql.user u ORDER BY u.User, u.Host";

    public const string MariaDbAccounts = "SELECT User, Host, is_role = 'Y' FROM mysql.user ORDER BY User, Host";

    public const string PrintHashesAsHex = "SET SESSION print_identified_with_as_hex = ON";

    public const string EventsOfSchema =
        "SELECT EVENT_NAME FROM information_schema.EVENTS WHERE EVENT_SCHEMA = " + SchemaParameter + " AND STATUS <> 'DISABLED'";

    public static string ShowGrantsFor(string account) => "SHOW GRANTS FOR " + account;

    public static string ShowGrantsUsing(string roles) => "SHOW GRANTS FOR CURRENT_USER() USING " + roles;

    public static string ShowCreateUser(string account) => "SHOW CREATE USER " + account;

    public static string CreateSchema(string schema, string? characterSet, string? collation)
    {
        var sql = new StringBuilder("CREATE DATABASE ").Append(QuoteIdentifier(schema));
        if (!string.IsNullOrWhiteSpace(characterSet))
        {
            sql.Append(" CHARACTER SET ").Append(QuoteIdentifier(characterSet));
        }

        if (!string.IsNullOrWhiteSpace(collation))
        {
            sql.Append(" COLLATE ").Append(QuoteIdentifier(collation));
        }

        return sql.ToString();
    }

    public static string DropSchema(string schema) => "DROP DATABASE IF EXISTS " + QuoteIdentifier(schema);

    public static string DisableEvent(string schema, string eventName)
        => "ALTER EVENT " + QuoteIdentifier(schema) + "." + QuoteIdentifier(eventName) + " DISABLE";

    public static string QuoteIdentifier(string identifier)
    {
        ArgumentNullException.ThrowIfNull(identifier);
        return "`" + identifier.Replace("`", "``", StringComparison.Ordinal) + "`";
    }

    public static string QuoteString(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        return "'" + value.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("'", "''", StringComparison.Ordinal) + "'";
    }

    public static string Account(string user, string? host)
        => host is null ? QuoteIdentifier(user) : QuoteIdentifier(user) + "@" + QuoteIdentifier(host);

    public static bool IsValidSchemaName(string? name)
        => !string.IsNullOrEmpty(name)
           && name.Length <= MaxIdentifierLength
           && !name.EndsWith(' ')
           && !name.Contains('\0', StringComparison.Ordinal);
}
