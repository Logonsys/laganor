using Laganor.Core.Configuration;
using Laganor.Core.Engines;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace Laganor.Engines.PostgreSql;

public sealed partial class PostgreSqlProvisioner : IEngineProvisioner
{
    public const int MaxPasswordLength = 1024;
    public const string RowLevelSecurityItem = "bypassrls";
    public const string ReadAllDataItem = PostgreSqlServerInfo.ReadAllDataRole;

    private readonly PostgreSqlConnectionFactory _connections;
    private readonly ILogger<PostgreSqlProvisioner> _logger;

    public PostgreSqlProvisioner(PostgreSqlConnectionFactory connections, ILogger<PostgreSqlProvisioner> logger)
    {
        _connections = connections;
        _logger = logger;
    }

    public async Task<ProvisionResult> EnsureBackupLoginAsync(
        ServerProfile adminConnection,
        TransientCredential adminCredential,
        BackupLoginRequest request,
        IReadOnlyCollection<string> databases,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(adminConnection);
        ArgumentNullException.ThrowIfNull(adminCredential);
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(databases);

        var role = request.LoginName?.Trim() ?? "";
        PostgreSqlStatements.ValidateIdentifier(role);
        if (!request.IsIntegratedAccount
            && (string.IsNullOrEmpty(request.NewLoginPassword) || request.NewLoginPassword.Length > MaxPasswordLength))
        {
            throw new EngineOperationException(
                EngineErrorCodes.ProvisioningPasswordRequired,
                $"Creating a PostgreSQL login role requires a password of 1 to {MaxPasswordLength} characters.");
        }

        var connection = await _connections.OpenAsync(adminConnection, adminCredential, cancellationToken: cancellationToken)
            .ConfigureAwait(false);
        await using (connection.ConfigureAwait(false))
        {
            var admin = await PostgreSqlCatalog.ReadServerInfoAsync(connection, cancellationToken).ConfigureAwait(false);
            if (!admin.IsSuperuser && !admin.CanCreateRole)
            {
                throw new EngineOperationException(
                    PostgreSqlErrorCodes.AdminCannotCreateRoles,
                    $"Role '{admin.CurrentUser}' has neither SUPERUSER nor CREATEROLE; it cannot create the backup role.");
            }

            var created = await EnsureRoleAsync(connection, role, request, cancellationToken).ConfigureAwait(false);
            var granted = new List<string>();
            var failed = new List<ProvisionFailure>();

            if (admin.Major >= PostgreSqlServerInfo.ReadAllDataSinceMajor)
            {
                await TryAsync(connection, ProvisioningStatements.GrantReadAllData(role), ReadAllDataItem, granted, failed, cancellationToken)
                    .ConfigureAwait(false);
            }

            if (admin.IsSuperuser || admin.BypassesRowLevelSecurity)
            {
                await TryAsync(connection, ProvisioningStatements.GrantBypassRls(role), RowLevelSecurityItem, granted, failed, cancellationToken)
                    .ConfigureAwait(false);
            }

            foreach (var database in databases.Distinct(StringComparer.Ordinal))
            {
                try
                {
                    PostgreSqlStatements.ValidateIdentifier(database);
                    await ExecuteAsync(connection, ProvisioningStatements.GrantConnect(database, role), cancellationToken).ConfigureAwait(false);
                    if (admin.Major < PostgreSqlServerInfo.ReadAllDataSinceMajor)
                    {
                        await GrantReadInDatabaseAsync(adminConnection, adminCredential, database, role, cancellationToken).ConfigureAwait(false);
                    }

                    granted.Add(database);
                }
                catch (Exception ex) when (ex is PostgresException or NpgsqlException or EngineOperationException)
                {
                    failed.Add(new ProvisionFailure(database, ex.Message));
                }
            }

            LogProvisioned(adminConnection.DisplayName, role, created, granted.Count, failed.Count);
            return new ProvisionResult(created, granted, failed);
        }
    }

    private async Task GrantReadInDatabaseAsync(
        ServerProfile adminConnection,
        TransientCredential adminCredential,
        string database,
        string role,
        CancellationToken cancellationToken)
    {
        var connection = await _connections.OpenAsync(adminConnection, adminCredential, database, cancellationToken).ConfigureAwait(false);
        await using (connection.ConfigureAwait(false))
        {
            var schemas = new List<string>();
            var command = new NpgsqlCommand(ProvisioningStatements.UserSchemas, connection);
            await using (command.ConfigureAwait(false))
            {
                var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                await using (reader.ConfigureAwait(false))
                {
                    while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                    {
                        schemas.Add(reader.GetString(0));
                    }
                }
            }

            foreach (var schema in schemas)
            {
                await ExecuteAsync(connection, ProvisioningStatements.GrantSchemaRead(schema, role), cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private static async Task<bool> EnsureRoleAsync(
        NpgsqlConnection connection,
        string role,
        BackupLoginRequest request,
        CancellationToken cancellationToken)
    {
        var exists = new NpgsqlCommand(PostgreSqlStatements.RoleExists, connection);
        await using (exists.ConfigureAwait(false))
        {
            exists.Parameters.AddWithValue(role);
            if (await exists.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is not (null or DBNull))
            {
                await ExecuteAsync(connection, ProvisioningStatements.EnsureLogin(role), cancellationToken).ConfigureAwait(false);
                return false;
            }
        }

        var verifier = request.IsIntegratedAccount ? null : ScramVerifier.Create(request.NewLoginPassword!);
        await ExecuteAsync(connection, ProvisioningStatements.CreateRole(role, verifier), cancellationToken).ConfigureAwait(false);
        return true;
    }

    private static async Task TryAsync(
        NpgsqlConnection connection,
        string sql,
        string item,
        List<string> granted,
        List<ProvisionFailure> failed,
        CancellationToken cancellationToken)
    {
        try
        {
            await ExecuteAsync(connection, sql, cancellationToken).ConfigureAwait(false);
            granted.Add(item);
        }
        catch (PostgresException ex)
        {
            failed.Add(new ProvisionFailure(item, ex.MessageText));
        }
    }

    private static async Task ExecuteAsync(NpgsqlConnection connection, string sql, CancellationToken cancellationToken)
    {
        var command = new NpgsqlCommand(sql, connection);
        await using (command.ConfigureAwait(false))
        {
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    [LoggerMessage(Level = LogLevel.Information,
        Message = "Backup role {Role} on {Server}: created {Created}, granted {Granted} item(s), failed {Failed}.")]
    private partial void LogProvisioned(string server, string role, bool created, int granted, int failed);
}

public static class ProvisioningStatements
{
    public const string UserSchemas = """
        SELECT n.nspname::text FROM pg_namespace n
        WHERE n.nspname NOT IN ('pg_catalog', 'information_schema') AND n.nspname NOT LIKE 'pg\_%'
        ORDER BY n.nspname
        """;

    public static string CreateRole(string role, string? scramVerifier)
        => scramVerifier is null
            ? $"CREATE ROLE {PostgreSqlStatements.QuoteIdentifier(role)} LOGIN NOSUPERUSER NOCREATEDB NOCREATEROLE NOREPLICATION"
            : $"CREATE ROLE {PostgreSqlStatements.QuoteIdentifier(role)} LOGIN NOSUPERUSER NOCREATEDB NOCREATEROLE NOREPLICATION PASSWORD {PostgreSqlStatements.QuoteLiteral(scramVerifier)}";

    public static string EnsureLogin(string role) => $"ALTER ROLE {PostgreSqlStatements.QuoteIdentifier(role)} LOGIN";

    public static string GrantReadAllData(string role) => $"GRANT pg_read_all_data TO {PostgreSqlStatements.QuoteIdentifier(role)}";

    public static string GrantBypassRls(string role) => $"ALTER ROLE {PostgreSqlStatements.QuoteIdentifier(role)} BYPASSRLS";

    public static string GrantConnect(string database, string role)
        => $"GRANT CONNECT ON DATABASE {PostgreSqlStatements.QuoteIdentifier(database)} TO {PostgreSqlStatements.QuoteIdentifier(role)}";

    public static string GrantSchemaRead(string schema, string role)
    {
        var quotedSchema = PostgreSqlStatements.QuoteIdentifier(schema);
        var quotedRole = PostgreSqlStatements.QuoteIdentifier(role);
        return $"GRANT USAGE ON SCHEMA {quotedSchema} TO {quotedRole}; "
               + $"GRANT SELECT ON ALL TABLES IN SCHEMA {quotedSchema} TO {quotedRole}; "
               + $"GRANT SELECT ON ALL SEQUENCES IN SCHEMA {quotedSchema} TO {quotedRole}";
    }
}
