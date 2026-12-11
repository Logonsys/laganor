using System.Text;
using Laganor.Core.Engines;

namespace Laganor.Engines.PostgreSql;

public static class PostgreSqlStatements
{
    public const int MaxIdentifierBytes = 63;

    public const string ServerProbe = """
        SELECT current_setting('server_version_num')::int,
               current_setting('server_version'),
               version(),
               pg_is_in_recovery(),
               current_user::text,
               r.rolsuper, r.rolcreaterole, r.rolcreatedb, r.rolreplication, r.rolbypassrls,
               has_table_privilege('pg_catalog.pg_authid', 'SELECT'),
               COALESCE(current_setting('hot_standby_feedback', true), ''),
               COALESCE(current_setting('max_standby_streaming_delay', true), ''),
               COALESCE((SELECT s.ssl FROM pg_stat_ssl s WHERE s.pid = pg_backend_pid()), false),
               COALESCE((SELECT array_agg(b.rolname::text ORDER BY b.rolname)
                         FROM pg_roles b
                         WHERE b.oid <> r.oid AND pg_has_role(r.oid, b.oid, 'USAGE')), ARRAY[]::text[]),
               COALESCE((SELECT array_agg(m.rolname::text ORDER BY m.rolname)
                         FROM pg_roles m
                         WHERE m.rolname IN ('rds_superuser', 'rdsadmin', 'azure_pg_admin', 'azuresu', 'cloudsqlsuperuser', 'alloydbsuperuser')),
                        ARRAY[]::text[])
        FROM pg_roles r
        WHERE r.rolname = current_user
        """;

    public const string AvailableExtensions = "SELECT name FROM pg_available_extensions";

    public const string DatabaseExists = "SELECT 1 FROM pg_database WHERE datname = $1";

    public const string RoleExists = "SELECT 1 FROM pg_roles WHERE rolname = $1";

    public const string CanSetRole = "SELECT pg_has_role(current_user, $1, 'MEMBER')";

    public const string TerminateConnections = "SELECT pg_terminate_backend(pid) FROM pg_stat_activity WHERE datname = $1 AND pid <> pg_backend_pid()";

    public const string LargeObjectCount = "SELECT count(*) FROM pg_largeobject_metadata";

    public const int LargeObjectPrivilegeFunctionSince = 170000;

    public static string DatabaseAccess(int serverVersionNumber)
        => DatabaseAccessTemplate.Replace(
            "{largeObjectReadable}",
            serverVersionNumber >= LargeObjectPrivilegeFunctionSince ? LargeObjectReadableByFunction : LargeObjectReadableByAcl,
            StringComparison.Ordinal);

    private const string LargeObjectReadableByFunction = "has_largeobject_privilege(m.oid, 'SELECT')";

    private const string LargeObjectReadableByAcl = """
        (SELECT rolsuper FROM me)
                   OR current_setting('lo_compat_privileges')::bool
                   OR pg_has_role(m.lomowner, 'USAGE')
                   OR EXISTS (
                       SELECT 1 FROM aclexplode(m.lomacl) a
                       WHERE a.privilege_type = 'SELECT' AND (a.grantee = 0 OR pg_has_role(a.grantee, 'USAGE')))
        """;

    private const string DatabaseAccessTemplate = """
        WITH me AS (
            SELECT r.oid, r.rolsuper, r.rolbypassrls FROM pg_roles r WHERE r.rolname = current_user
        ),
        candidates AS (
            SELECT c.oid, n.nspname, c.relname, c.relowner, c.relrowsecurity, c.relforcerowsecurity,
                   has_schema_privilege(n.oid, 'USAGE') AND has_table_privilege(c.oid, 'SELECT') AS readable
            FROM pg_class c
            JOIN pg_namespace n ON n.oid = c.relnamespace
            WHERE c.relkind IN ('r', 'p', 'm', 'S', 'f')
              AND n.nspname NOT IN ('pg_catalog', 'information_schema')
              AND n.nspname NOT LIKE 'pg\_toast%'
              AND n.nspname NOT LIKE 'pg\_temp\_%'
              AND NOT EXISTS (
                  SELECT 1 FROM pg_depend d
                  WHERE d.classid = 'pg_class'::regclass AND d.objid = c.oid AND d.deptype = 'e')
        ),
        objects AS (
            SELECT m.oid, ({largeObjectReadable}) AS readable
            FROM pg_largeobject_metadata m
        )
        SELECT
            (SELECT count(*) FROM candidates WHERE NOT readable),
            (SELECT string_agg(quote_ident(nspname) || '.' || quote_ident(relname), ', ' ORDER BY nspname, relname)
             FROM (SELECT nspname, relname FROM candidates WHERE NOT readable ORDER BY nspname, relname LIMIT 20) u),
            (SELECT count(*) FROM candidates c, me
             WHERE c.relrowsecurity AND NOT me.rolsuper AND NOT me.rolbypassrls
               AND (c.relforcerowsecurity OR NOT pg_has_role(c.relowner, 'USAGE'))),
            (SELECT string_agg(quote_ident(nspname) || '.' || quote_ident(relname), ', ' ORDER BY nspname, relname)
             FROM (SELECT c.nspname, c.relname FROM candidates c, me
                   WHERE c.relrowsecurity AND NOT me.rolsuper AND NOT me.rolbypassrls
                     AND (c.relforcerowsecurity OR NOT pg_has_role(c.relowner, 'USAGE'))
                   ORDER BY c.nspname, c.relname LIMIT 20) r),
            (SELECT count(*) FROM candidates WHERE relrowsecurity),
            (SELECT count(*) FROM objects),
            (SELECT count(*) FROM objects WHERE NOT readable)
        """;

    public static string Databases(int serverVersionNumber)
    {
        var locale = serverVersionNumber switch
        {
            >= 170000 => "d.datlocprovider::text, d.datlocale",
            >= 150000 => "d.datlocprovider::text, d.daticulocale",
            _ => "'c'::text, NULL::text",
        };
        return $"""
            SELECT d.datname::text,
                   r.rolname::text,
                   pg_encoding_to_char(d.encoding)::text,
                   d.datcollate::text,
                   d.datctype::text,
                   {locale},
                   d.datallowconn,
                   d.datistemplate,
                   d.datconnlimit,
                   has_database_privilege(d.oid, 'CONNECT'),
                   CASE WHEN has_database_privilege(d.oid, 'CONNECT') THEN pg_database_size(d.oid) END
            FROM pg_database d
            LEFT JOIN pg_roles r ON r.oid = d.datdba
            WHERE d.datname <> 'template0'
            ORDER BY d.datname
            """;
    }

    public static string QuoteIdentifier(string identifier)
    {
        ArgumentNullException.ThrowIfNull(identifier);
        return "\"" + identifier.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";
    }

    public static string UnquoteIdentifier(string identifier)
    {
        ArgumentNullException.ThrowIfNull(identifier);
        return identifier.Length >= 2 && identifier[0] == '"' && identifier[^1] == '"'
            ? identifier[1..^1].Replace("\"\"", "\"", StringComparison.Ordinal)
            : identifier;
    }

    public static string QuoteLiteral(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (value.Contains('\0', StringComparison.Ordinal))
        {
            throw new ArgumentException("A SQL literal cannot contain a NUL character.", nameof(value));
        }

        return "'" + value.Replace("'", "''", StringComparison.Ordinal) + "'";
    }

    public static void ValidateIdentifier(string? identifier)
    {
        if (string.IsNullOrEmpty(identifier)
            || identifier.Contains('\0', StringComparison.Ordinal)
            || Encoding.UTF8.GetByteCount(identifier) > MaxIdentifierBytes)
        {
            throw new EngineOperationException(
                EngineErrorCodes.InvalidSetting,
                $"'{identifier}' is not a valid PostgreSQL name: it must have 1 to {MaxIdentifierBytes} bytes and no NUL character.");
        }
    }
}
