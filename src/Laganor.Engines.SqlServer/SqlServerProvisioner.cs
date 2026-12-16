using System.Data;
using Laganor.Core.Configuration;
using Laganor.Core.Engines;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;

namespace Laganor.Engines.SqlServer;

public sealed partial class SqlServerProvisioner : IEngineProvisioner
{
    public const int MaxPasswordLength = 128;

    private readonly SqlConnectionFactory _connections;
    private readonly ILogger<SqlServerProvisioner> _logger;

    public SqlServerProvisioner(SqlConnectionFactory connections, ILogger<SqlServerProvisioner> logger)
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

        var login = request.LoginName?.Trim() ?? "";
        SqlStatements.ValidateIdentifier(login, nameof(request));
        if (!request.IsIntegratedAccount
            && (string.IsNullOrEmpty(request.NewLoginPassword) || request.NewLoginPassword.Length > MaxPasswordLength))
        {
            throw new EngineOperationException(
                EngineErrorCodes.ProvisioningPasswordRequired,
                $"Creating a SQL login requires a password of 1 to {MaxPasswordLength} characters.");
        }

        var connection = await _connections.OpenAsync(adminConnection, adminCredential, cancellationToken: cancellationToken)
            .ConfigureAwait(false);
        await using (connection.ConfigureAwait(false))
        {
            await EnsureSysAdminAsync(connection, cancellationToken).ConfigureAwait(false);
            var created = await EnsureLoginAsync(connection, login, request, cancellationToken).ConfigureAwait(false);
            var grant = new SqlCommand(SqlStatements.GrantCreateAnyDatabase, connection);
            await using (grant.ConfigureAwait(false))
            {
                grant.Parameters.Add(LoginParameter(login));
                await grant.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            var granted = new List<string>();
            var failed = new List<ProvisionFailure>();
            foreach (var database in databases.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                try
                {
                    await connection.ChangeDatabaseAsync(database, cancellationToken).ConfigureAwait(false);
                    var command = new SqlCommand(SqlStatements.GrantBackupOperator, connection);
                    await using (command.ConfigureAwait(false))
                    {
                        command.Parameters.Add(LoginParameter(login));
                        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                    }

                    granted.Add(database);
                }
                catch (SqlException ex)
                {
                    failed.Add(new ProvisionFailure(database, ex.Message));
                }
            }

            LogProvisioned(adminConnection.DisplayName, login, created, granted.Count, failed.Count);
            return new ProvisionResult(created, granted, failed);
        }
    }

    private static async Task EnsureSysAdminAsync(SqlConnection connection, CancellationToken cancellationToken)
    {
        var command = new SqlCommand(SqlStatements.CallerIsSysAdmin, connection);
        await using (command.ConfigureAwait(false))
        {
            var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            await using (reader.ConfigureAwait(false))
            {
                await reader.ReadAsync(cancellationToken).ConfigureAwait(false);
                if (reader.GetInt32(0) != 1)
                {
                    var caller = reader.IsDBNull(1) ? "" : reader.GetString(1);
                    throw new EngineOperationException(
                        SqlServerErrorCodes.AdminNotSysAdmin,
                        $"Login '{caller}' is not a member of the sysadmin role; it cannot create logins or grant permissions.");
                }
            }
        }
    }

    private static async Task<bool> EnsureLoginAsync(
        SqlConnection connection,
        string login,
        BackupLoginRequest request,
        CancellationToken cancellationToken)
    {
        var exists = new SqlCommand(SqlStatements.LoginExists, connection);
        await using (exists.ConfigureAwait(false))
        {
            exists.Parameters.Add(LoginParameter(login));
            if (await exists.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is not (null or DBNull))
            {
                return false;
            }
        }

        var create = new SqlCommand(
            request.IsIntegratedAccount ? SqlStatements.CreateWindowsLogin : SqlStatements.CreateSqlLogin,
            connection);
        await using (create.ConfigureAwait(false))
        {
            create.Parameters.Add(LoginParameter(login));
            if (!request.IsIntegratedAccount)
            {
                create.Parameters.Add(new SqlParameter(SqlStatements.PasswordParameter, SqlDbType.NVarChar, MaxPasswordLength)
                {
                    Value = request.NewLoginPassword,
                });
            }

            await create.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        return true;
    }

    private static SqlParameter LoginParameter(string login)
        => new(SqlStatements.LoginParameter, SqlDbType.NVarChar, SqlStatements.MaxIdentifierLength) { Value = login };

    [LoggerMessage(Level = LogLevel.Information,
        Message = "Backup login {Login} on {Server}: created {Created}, granted on {Granted} database(s), failed on {Failed}.")]
    private partial void LogProvisioned(string server, string login, bool created, int granted, int failed);
}
