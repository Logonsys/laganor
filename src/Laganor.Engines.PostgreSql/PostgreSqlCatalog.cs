using System.Diagnostics;
using Laganor.Core.Catalog;
using Laganor.Core.Configuration;
using Laganor.Core.Engines;
using Npgsql;

namespace Laganor.Engines.PostgreSql;

public sealed record PostgreSqlDatabase(string Name, long? SizeBytes)
{
    public string? Owner { get; init; }

    public string Encoding { get; init; } = "";

    public string Collation { get; init; } = "";

    public string CharacterType { get; init; } = "";

    public string LocaleProvider { get; init; } = "libc";

    public string? Locale { get; init; }

    public bool AllowsConnections { get; init; } = true;

    public bool IsTemplate { get; init; }

    public bool IsValid { get; init; } = true;

    public bool CanConnect { get; init; } = true;

    public bool IsSystem => IsTemplate || PostgreSqlCatalog.IsSystemDatabase(Name);

    public bool IsOnline => AllowsConnections && IsValid;

    public string State => !IsValid ? "invalid" : !AllowsConnections ? "connections-not-allowed" : "online";

    public DatabaseInfo ToDatabaseInfo() => new(Name, SizeBytes ?? 0, IsOnline, IsSystem, State);
}

public sealed record DatabaseAccess(string Database)
{
    public bool CanConnect { get; init; } = true;

    public string? ConnectError { get; init; }

    public long UnreadableTables { get; init; }

    public string? UnreadableSample { get; init; }

    public long RowLevelSecurityBlocking { get; init; }

    public string? RowLevelSecuritySample { get; init; }

    public long RowLevelSecurityTables { get; init; }

    public long LargeObjects { get; init; }

    public long UnreadableLargeObjects { get; init; }
}

public interface IPostgreSqlCatalog : IEngineCatalog
{
    Task<PostgreSqlServerInfo> GetServerInfoAsync(
        ServerProfile server,
        TransientCredential? credential = null,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<PostgreSqlDatabase>> ListPostgreSqlDatabasesAsync(
        ServerProfile server,
        TransientCredential? credential = null,
        CancellationToken cancellationToken = default);

    Task<DatabaseAccess> GetDatabaseAccessAsync(
        ServerProfile server,
        string database,
        CancellationToken cancellationToken = default);
}

public sealed class PostgreSqlCatalog : IPostgreSqlCatalog
{
    public static readonly IReadOnlyList<string> SystemDatabases =
    [
        "postgres", "template1", "rdsadmin", "azure_maintenance", "azure_sys", "cloudsqladmin", "alloydbadmin", "alloydbmetadata",
    ];

    public const string Template0 = "template0";
    public const int InvalidDatabaseConnectionLimit = -2;

    private readonly PostgreSqlConnectionFactory _connections;

    public PostgreSqlCatalog(PostgreSqlConnectionFactory connections)
    {
        _connections = connections;
    }

    public static bool IsSystemDatabase(string name) => SystemDatabases.Contains(name, StringComparer.Ordinal);

    public async Task<ConnectionTestResult> TestConnectionAsync(
        ServerProfile server,
        TransientCredential? credential = null,
        CancellationToken cancellationToken = default)
    {
        var started = Stopwatch.GetTimestamp();
        try
        {
            var info = await GetServerInfoAsync(server, credential, cancellationToken).ConfigureAwait(false);
            return new ConnectionTestResult(true, info.Version, info.Summary, Elapsed: Stopwatch.GetElapsedTime(started))
            {
                ProductName = "PostgreSQL",
                LoginName = info.CurrentUser,
            };
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested && ex is not ArgumentNullException)
        {
            return new ConnectionTestResult(false, ErrorDetail: ex.Message, Elapsed: Stopwatch.GetElapsedTime(started));
        }
    }

    public async Task<EngineEnvironment> GetEnvironmentAsync(
        ServerProfile server,
        TransientCredential? credential = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(server);
        var info = await GetServerInfoAsync(server, credential, cancellationToken).ConfigureAwait(false);
        return info.ToEngineEnvironment(server.Connection.Host);
    }

    public async Task<PostgreSqlServerInfo> GetServerInfoAsync(
        ServerProfile server,
        TransientCredential? credential = null,
        CancellationToken cancellationToken = default)
    {
        var connection = await _connections.OpenAsync(server, credential, cancellationToken: cancellationToken).ConfigureAwait(false);
        await using (connection.ConfigureAwait(false))
        {
            return await ReadServerInfoAsync(connection, cancellationToken).ConfigureAwait(false);
        }
    }

    public static async Task<PostgreSqlServerInfo> ReadServerInfoAsync(NpgsqlConnection connection, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(connection);
        try
        {
            var command = new NpgsqlCommand(PostgreSqlStatements.ServerProbe, connection);
            await using (command.ConfigureAwait(false))
            {
                var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                await using (reader.ConfigureAwait(false))
                {
                    if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                    {
                        throw new EngineOperationException(PostgreSqlErrorCodes.PermissionDenied, "The current role is not visible in pg_roles.");
                    }

                    return new PostgreSqlServerInfo
                    {
                        VersionNumber = reader.GetInt32(0),
                        Version = reader.GetString(1),
                        VersionDescription = reader.GetString(2),
                        IsStandby = reader.GetBoolean(3),
                        CurrentUser = reader.GetString(4),
                        IsSuperuser = reader.GetBoolean(5),
                        CanCreateRole = reader.GetBoolean(6),
                        CanCreateDatabase = reader.GetBoolean(7),
                        CanReplicate = reader.GetBoolean(8),
                        BypassesRowLevelSecurity = reader.GetBoolean(9),
                        CanReadPasswordHashes = reader.GetBoolean(10),
                        HotStandbyFeedback = reader.GetString(11),
                        MaxStandbyStreamingDelay = reader.GetString(12),
                        Ssl = reader.GetBoolean(13),
                        MemberOf = reader.GetFieldValue<string[]>(14),
                        ServiceRoles = reader.GetFieldValue<string[]>(15),
                    };
                }
            }
        }
        catch (Exception ex) when (ex is PostgresException or NpgsqlException)
        {
            throw PostgreSqlErrors.Translate(ex);
        }
    }

    public async Task<IReadOnlyList<DatabaseInfo>> ListDatabasesAsync(
        ServerProfile server,
        TransientCredential? credential = null,
        CancellationToken cancellationToken = default)
    {
        var all = await ListPostgreSqlDatabasesAsync(server, credential, cancellationToken).ConfigureAwait(false);
        List<DatabaseInfo> units =
        [
            .. all.Select(d => d.ToDatabaseInfo())
                .OrderBy(d => d.IsSystem)
                .ThenBy(d => d.Name, StringComparer.Ordinal),
        ];
        if (PostgreSqlSettings.From(server).BackupGlobals)
        {
            units.Add(new DatabaseInfo(ArtifactNames.GlobalsUnitName, 0, IsOnline: true, IsSystem: false) { Unit = BackupUnit.Globals });
        }

        return units;
    }

    public async Task<IReadOnlyList<PostgreSqlDatabase>> ListPostgreSqlDatabasesAsync(
        ServerProfile server,
        TransientCredential? credential = null,
        CancellationToken cancellationToken = default)
    {
        var connection = await _connections.OpenAsync(server, credential, cancellationToken: cancellationToken).ConfigureAwait(false);
        await using (connection.ConfigureAwait(false))
        {
            try
            {
                var command = new NpgsqlCommand(PostgreSqlStatements.Databases(connection.PostgreSqlVersion.Major * 10000), connection);
                await using (command.ConfigureAwait(false))
                {
                    var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                    await using (reader.ConfigureAwait(false))
                    {
                        var databases = new List<PostgreSqlDatabase>();
                        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                        {
                            var name = reader.GetString(0);
                            if (string.Equals(name, Template0, StringComparison.Ordinal))
                            {
                                continue;
                            }

                            databases.Add(new PostgreSqlDatabase(name, reader.IsDBNull(11) ? null : reader.GetInt64(11))
                            {
                                Owner = reader.IsDBNull(1) ? null : reader.GetString(1),
                                Encoding = reader.GetString(2),
                                Collation = reader.GetString(3),
                                CharacterType = reader.GetString(4),
                                LocaleProvider = ProviderName(reader.IsDBNull(5) ? "c" : reader.GetString(5)),
                                Locale = reader.IsDBNull(6) ? null : reader.GetString(6),
                                AllowsConnections = reader.GetBoolean(7),
                                IsTemplate = reader.GetBoolean(8),
                                IsValid = reader.GetInt32(9) != InvalidDatabaseConnectionLimit,
                                CanConnect = reader.GetBoolean(10),
                            });
                        }

                        return databases;
                    }
                }
            }
            catch (Exception ex) when (ex is PostgresException or NpgsqlException)
            {
                throw PostgreSqlErrors.Translate(ex);
            }
        }
    }

    public async Task<DatabaseAccess> GetDatabaseAccessAsync(
        ServerProfile server,
        string database,
        CancellationToken cancellationToken = default)
    {
        NpgsqlConnection connection;
        try
        {
            connection = await _connections.OpenAsync(server, database: database, cancellationToken: cancellationToken).ConfigureAwait(false);
        }
        catch (EngineOperationException ex) when (ex.Code is PostgreSqlErrorCodes.PermissionDenied or PostgreSqlErrorCodes.DatabaseNotFound)
        {
            return new DatabaseAccess(database) { CanConnect = false, ConnectError = ex.Message };
        }

        await using (connection.ConfigureAwait(false))
        {
            try
            {
                var command = new NpgsqlCommand(PostgreSqlStatements.DatabaseAccess(connection.PostgreSqlVersion.Major * 10000), connection);
                await using (command.ConfigureAwait(false))
                {
                    var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                    await using (reader.ConfigureAwait(false))
                    {
                        await reader.ReadAsync(cancellationToken).ConfigureAwait(false);
                        return new DatabaseAccess(database)
                        {
                            UnreadableTables = reader.GetInt64(0),
                            UnreadableSample = reader.IsDBNull(1) ? null : reader.GetString(1),
                            RowLevelSecurityBlocking = reader.GetInt64(2),
                            RowLevelSecuritySample = reader.IsDBNull(3) ? null : reader.GetString(3),
                            RowLevelSecurityTables = reader.GetInt64(4),
                            LargeObjects = reader.GetInt64(5),
                            UnreadableLargeObjects = reader.GetInt64(6),
                        };
                    }
                }
            }
            catch (Exception ex) when (ex is PostgresException or NpgsqlException)
            {
                throw PostgreSqlErrors.Translate(ex);
            }
        }
    }

    public static string ProviderName(string code) => code switch
    {
        "i" => "icu",
        "b" => "builtin",
        _ => "libc",
    };
}
