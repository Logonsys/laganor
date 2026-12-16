using System.Diagnostics;
using Laganor.Core.Configuration;
using Laganor.Core.Engines;
using Microsoft.Data.SqlClient;

namespace Laganor.Engines.SqlServer;

public sealed class SqlServerCatalog : ISqlServerCatalog
{
    public const int SystemDatabaseMaxId = 4;
    public const string TempDb = "tempdb";
    public const string OnlineState = "ONLINE";
    public const string ReadOnlyState = "READ_ONLY";
    public const string MasterDatabase = "master";
    public const string SimpleRecoveryModel = "simple";

    private readonly SqlConnectionFactory _connections;

    public SqlServerCatalog(SqlConnectionFactory connections)
    {
        _connections = connections;
    }

    public async Task<ConnectionTestResult> TestConnectionAsync(
        ServerProfile server,
        TransientCredential? credential = null,
        CancellationToken cancellationToken = default)
    {
        var started = Stopwatch.GetTimestamp();
        try
        {
            var connection = await _connections.OpenAsync(server, credential, cancellationToken: cancellationToken)
                .ConfigureAwait(false);
            await using (connection.ConfigureAwait(false))
            {
                var command = new SqlCommand(SqlStatements.ConnectionProbe, connection);
                await using (command.ConfigureAwait(false))
                {
                    var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                    await using (reader.ConfigureAwait(false))
                    {
                        await reader.ReadAsync(cancellationToken).ConfigureAwait(false);
                        var version = StringOrNull(reader, 0);
                        var edition = StringOrNull(reader, 1);
                        return new ConnectionTestResult(
                            true,
                            ProductVersion: version,
                            Edition: edition,
                            Elapsed: Stopwatch.GetElapsedTime(started))
                        {
                            ProductName = SqlServerProduct.Name(version, edition),
                            LoginName = StringOrNull(reader, 2),
                        };
                    }
                }
            }
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            return new ConnectionTestResult(false, ErrorDetail: ex.Message, Elapsed: Stopwatch.GetElapsedTime(started));
        }
    }

    public async Task<EngineEnvironment> GetEnvironmentAsync(
        ServerProfile server,
        TransientCredential? credential = null,
        CancellationToken cancellationToken = default)
    {
        var environment = await GetSqlServerEnvironmentAsync(server, credential, cancellationToken).ConfigureAwait(false);
        return environment.ToEngineEnvironment();
    }

    public async Task<SqlServerEnvironment> GetSqlServerEnvironmentAsync(
        ServerProfile server,
        TransientCredential? credential = null,
        CancellationToken cancellationToken = default)
    {
        var connection = await _connections.OpenAsync(server, credential, cancellationToken: cancellationToken)
            .ConfigureAwait(false);
        await using (connection.ConfigureAwait(false))
        {
            SqlServerEnvironment environment;
            var command = new SqlCommand(SqlStatements.Environment, connection);
            await using (command.ConfigureAwait(false))
            {
                var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                await using (reader.ConfigureAwait(false))
                {
                    await reader.ReadAsync(cancellationToken).ConfigureAwait(false);
                    environment = new SqlServerEnvironment
                    {
                        MachineName = StringOrNull(reader, 0) ?? "",
                        Edition = StringOrNull(reader, 1) ?? "",
                        EngineEdition = reader.IsDBNull(2) ? 0 : reader.GetInt32(2),
                        ProductVersion = StringOrNull(reader, 3) ?? "",
                        LoginName = StringOrNull(reader, 4) ?? "",
                        IsSysAdmin = !reader.IsDBNull(5) && reader.GetInt32(5) == 1,
                        DefaultDomain = StringOrNull(reader, 6),
                        MayVerifyBackups = !reader.IsDBNull(7) && reader.GetInt32(7) == 1,
                        InstanceName = StringOrNull(reader, 8),
                        ClientAddress = StringOrNull(reader, 9),
                        IsClustered = !reader.IsDBNull(10) && reader.GetInt32(10) == 1,
                    };
                }
            }

            var serviceAccount = await TryReadServiceAccountAsync(connection, cancellationToken).ConfigureAwait(false);
            var platform = await TryReadHostPlatformAsync(connection, cancellationToken).ConfigureAwait(false);
            return environment with { ServiceAccount = serviceAccount, HostPlatform = platform };
        }
    }

    public async Task<IReadOnlyList<DatabaseBackupAccess>> GetBackupAccessAsync(
        ServerProfile server,
        IReadOnlyCollection<string> databases,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(databases);
        if (databases.Count == 0)
        {
            return [];
        }

        var granted = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        var connection = await _connections.OpenAsync(server, cancellationToken: cancellationToken).ConfigureAwait(false);
        await using (connection.ConfigureAwait(false))
        {
            var command = new SqlCommand(SqlStatements.BackupPermissions, connection);
            await using (command.ConfigureAwait(false))
            {
                var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                await using (reader.ConfigureAwait(false))
                {
                    while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                    {
                        granted[reader.GetString(0)] = reader.GetInt32(1) == 1;
                    }
                }
            }
        }

        return [.. databases.Select(d => new DatabaseBackupAccess(d, granted.TryGetValue(d, out var canBackup) && canBackup))];
    }

    public async Task<IReadOnlyList<DatabaseInfo>> ListDatabasesAsync(
        ServerProfile server,
        TransientCredential? credential = null,
        CancellationToken cancellationToken = default)
    {
        var all = await QueryAllAsync(server, credential, cancellationToken).ConfigureAwait(false);
        return
        [
            .. all.Where(d => !IsTempDb(d.Name))
                .OrderBy(d => d.IsSystem)
                .ThenBy(d => d.Name, StringComparer.OrdinalIgnoreCase),
        ];
    }

    public static bool IsTempDb(string name) => string.Equals(name, TempDb, StringComparison.OrdinalIgnoreCase);

    public static IReadOnlyDictionary<BackupKind, string> IneligibleKinds(string name, string? recoveryModel)
    {
        var ineligible = new Dictionary<BackupKind, string>();
        if (string.Equals(name, MasterDatabase, StringComparison.OrdinalIgnoreCase))
        {
            ineligible[BackupKind.Differential] = SqlServerChainCodes.MasterFullOnly;
            ineligible[BackupKind.Log] = SqlServerChainCodes.MasterFullOnly;
        }
        else if (string.Equals(recoveryModel, SimpleRecoveryModel, StringComparison.Ordinal))
        {
            ineligible[BackupKind.Log] = SqlServerChainCodes.RecoveryModelSimple;
        }

        return ineligible;
    }

    private async Task<List<DatabaseInfo>> QueryAllAsync(
        ServerProfile server,
        TransientCredential? credential,
        CancellationToken cancellationToken)
    {
        var all = new List<DatabaseInfo>();
        var missingSize = new List<int>();
        var connection = await _connections.OpenAsync(server, credential, cancellationToken: cancellationToken)
            .ConfigureAwait(false);
        await using (connection.ConfigureAwait(false))
        {
            var command = new SqlCommand(SqlStatements.Databases, connection);
            await using (command.ConfigureAwait(false))
            {
                var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                await using (reader.ConfigureAwait(false))
                {
                    while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                    {
                        var state = reader.GetString(2);
                        var online = string.Equals(state, OnlineState, StringComparison.OrdinalIgnoreCase);
                        var readOnly = online && !reader.IsDBNull(6) && reader.GetInt32(6) == 1;
                        var name = reader.GetString(0);
                        var recoveryModel = SqlServerProduct.RecoveryModel(StringOrNull(reader, 5));
                        var info = new DatabaseInfo(
                            name,
                            reader.IsDBNull(3) ? 0 : reader.GetInt64(3),
                            IsOnline: online,
                            IsSystem: reader.GetInt32(1) <= SystemDatabaseMaxId,
                            State: readOnly ? ReadOnlyState : state)
                        {
                            Detail = recoveryModel,
                            Ineligible = IneligibleKinds(name, recoveryModel),
                        };
                        if (reader.IsDBNull(3) && reader.GetInt32(4) == 1 && info.IsOnline)
                        {
                            missingSize.Add(all.Count);
                        }

                        all.Add(info);
                    }
                }
            }

            foreach (var index in missingSize)
            {
                var size = await TryReadDatabaseSizeAsync(connection, all[index].Name, cancellationToken).ConfigureAwait(false);
                if (size is { } bytes)
                {
                    all[index] = all[index] with { SizeBytes = bytes };
                }
            }

            var availability = await ReadAvailabilityAsync(connection, cancellationToken).ConfigureAwait(false);
            var follow = SqlServerSettings.From(server).FollowBackupPreference;
            for (var i = 0; i < all.Count; i++)
            {
                if (availability.TryGetValue(all[i].Name, out var replica))
                {
                    all[i] = ApplyAvailability(all[i], replica, follow);
                }
            }
        }

        return all;
    }

    public async Task<IReadOnlyDictionary<string, AvailabilityReplica>> GetAvailabilityAsync(ServerProfile server, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(server);
        var connection = await _connections.OpenAsync(server, cancellationToken: cancellationToken).ConfigureAwait(false);
        await using (connection.ConfigureAwait(false))
        {
            return await ReadAvailabilityAsync(connection, cancellationToken).ConfigureAwait(false);
        }
    }

    public static DatabaseInfo ApplyAvailability(DatabaseInfo database, AvailabilityReplica replica, bool followPreference)
    {
        ArgumentNullException.ThrowIfNull(database);
        ArgumentNullException.ThrowIfNull(replica);
        var ineligible = new Dictionary<BackupKind, string>(database.Ineligible);
        if (!replica.IsPrimary)
        {
            ineligible.TryAdd(BackupKind.Differential, SqlServerAvailabilityCodes.SecondaryNoDifferential);
        }

        return database with
        {
            Ineligible = ineligible,
            SkipCode = followPreference && !replica.IsPreferred ? SqlServerAvailabilityCodes.NotPreferredReplica : database.SkipCode,
        };
    }

    public static async Task<IReadOnlyDictionary<string, AvailabilityReplica>> ReadAvailabilityAsync(SqlConnection connection, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(connection);
        var result = new Dictionary<string, AvailabilityReplica>(StringComparer.OrdinalIgnoreCase);
        try
        {
            var command = new SqlCommand(SqlStatements.AvailabilityDatabases, connection);
            await using (command.ConfigureAwait(false))
            {
                var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                await using (reader.ConfigureAwait(false))
                {
                    while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                    {
                        var primary = reader.IsDBNull(1) || reader.GetInt32(1) == 1;
                        var preferred = reader.IsDBNull(2) || reader.GetInt32(2) == 1;
                        result[reader.GetString(0)] = new AvailabilityReplica(primary, preferred);
                    }
                }
            }
        }
        catch (SqlException)
        {
            result.Clear();
        }

        return result;
    }

    private static async Task<long?> TryReadDatabaseSizeAsync(
        SqlConnection connection,
        string database,
        CancellationToken cancellationToken)
    {
        try
        {
            var command = new SqlCommand(SqlStatements.DatabaseFileSize(database), connection);
            await using (command.ConfigureAwait(false))
            {
                return await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) as long?;
            }
        }
        catch (SqlException)
        {
            return null;
        }
    }

    private static async Task<string?> TryReadServiceAccountAsync(SqlConnection connection, CancellationToken cancellationToken)
    {
        try
        {
            var command = new SqlCommand(SqlStatements.ServiceAccount, connection);
            await using (command.ConfigureAwait(false))
            {
                var value = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) as string;
                return string.IsNullOrWhiteSpace(value) ? null : value.Trim();
            }
        }
        catch (SqlException)
        {
            return null;
        }
    }

    private static async Task<string?> TryReadHostPlatformAsync(SqlConnection connection, CancellationToken cancellationToken)
    {
        try
        {
            var command = new SqlCommand(SqlStatements.HostPlatform, connection);
            await using (command.ConfigureAwait(false))
            {
                var value = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) as string;
                return string.IsNullOrWhiteSpace(value) ? null : value.Trim();
            }
        }
        catch (SqlException)
        {
            return null;
        }
    }

    private static string? StringOrNull(SqlDataReader record, int ordinal)
        => record.IsDBNull(ordinal) ? null : record.GetString(ordinal);
}

public sealed record AvailabilityReplica(bool IsPrimary, bool IsPreferred);
