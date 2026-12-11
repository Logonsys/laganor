using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Laganor.Core.Configuration;
using Laganor.Core.Engines;
using Laganor.Core.Restore;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace Laganor.Engines.PostgreSql;

public sealed partial class PostgreSqlEngineRestore : IEngineRestore
{
    public const string ReplaceSuffix = "_lgnr_";

    private static readonly string[] _reservedNames = ["postgres", "template0", "template1"];

    private readonly PostgreSqlConnectionFactory _connections;
    private readonly IPostgreSqlBackup _backup;
    private readonly Physical.PhysicalRecovery? _recovery;
    private readonly ILogger<PostgreSqlEngineRestore> _logger;

    public PostgreSqlEngineRestore(PostgreSqlConnectionFactory connections, IPostgreSqlBackup backup, ILogger<PostgreSqlEngineRestore> logger, Physical.PhysicalRecovery? recovery = null)
    {
        _connections = connections;
        _backup = backup;
        _recovery = recovery;
        _logger = logger;
    }

    public static RestoreCapabilities Capabilities { get; } = new()
    {
        Replace = true,
        PointInTime = true,
        Unsupported =
        [
            new UnsupportedRestoreOption(RestoreOption.LeaveRestoring, PostgreSqlErrorCodes.NoRestoringState),
            new UnsupportedRestoreOption(RestoreOption.ConsistencyCheck, PostgreSqlErrorCodes.ConsistencyCheckNotBuiltIn),
            new UnsupportedRestoreOption(RestoreOption.FilePlacement, PostgreSqlErrorCodes.NoFilePlacement),
            new UnsupportedRestoreOption(RestoreOption.TargetDiskSpace, PostgreSqlErrorCodes.DiskSpaceNotReported),
        ],
    };

    public long? WorkBytes(ServerProfile server, IReadOnlyList<Core.Chains.ChainArtifact> steps)
    {
        ArgumentNullException.ThrowIfNull(server);
        ArgumentNullException.ThrowIfNull(steps);
        if (steps is not [var full, ..] || !PostgreSqlChain.IsCluster(full) || Number(full, Physical.PhysicalNames.DataBytes) is not { } data)
        {
            return null;
        }

        var segment = Number(full, Physical.PhysicalNames.WalSegmentSize) ?? 0;
        var wal = steps.Skip(1).Sum(s => (Number(s, Physical.PhysicalNames.WalFiles) ?? 0) * (Number(s, Physical.PhysicalNames.WalSegmentSize) ?? segment));
        var once = data + wal + segment;
        return PostgreSqlSettings.From(server).RecoveryRuntime == RecoveryRuntime.Container ? once * 2 : once;
    }

    private static long? Number(Core.Chains.ChainArtifact artifact, string key)
        => artifact.Metadata.TryGetValue(key, out var text) && long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var value) ? value : null;

    public string? ValidateName(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return RestoreCodes.NameRequired;
        }

        if (name != name.Trim() || name.Any(char.IsControl) || Encoding.UTF8.GetByteCount(name) > PostgreSqlStatements.MaxIdentifierBytes)
        {
            return RestoreCodes.NameInvalid;
        }

        return _reservedNames.Contains(name, StringComparer.Ordinal) ? PostgreSqlErrorCodes.RestoreNameReserved : null;
    }

    public async Task<RestoreTargetFacts> InspectAsync(RestoreTargetQuery query, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        NpgsqlConnection connection;
        try
        {
            connection = await _connections.OpenAsync(query.Server, cancellationToken: cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is NpgsqlException or EngineOperationException or InvalidOperationException)
        {
            return RestoreTargetFacts.Unreachable(ex is EngineOperationException engine ? engine.Code : RestoreCodes.TargetUnreachable, ex.Message);
        }

        await using (connection.ConfigureAwait(false))
        {
            var command = new NpgsqlCommand(RestoreFactsSql, connection);
            await using (command.ConfigureAwait(false))
            {
                command.Parameters.AddWithValue(query.Database);
                var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                await using (reader.ConfigureAwait(false))
                {
                    await reader.ReadAsync(cancellationToken).ConfigureAwait(false);
                    var login = reader.GetString(0);
                    var superuser = reader.GetBoolean(1);
                    var createDb = reader.GetBoolean(2);
                    var exists = reader.GetBoolean(3);
                    var owner = reader.GetBoolean(4);
                    var sessions = reader.GetInt64(5);
                    long? size = reader.IsDBNull(6) ? null : reader.GetInt64(6);
                    var canRestore = query.Mode == RestoreMode.Replace
                        ? exists && (superuser || (owner && createDb))
                        : superuser || createDb;
                    return new RestoreTargetFacts
                    {
                        Reachable = true,
                        ServerName = query.Server.Connection.Host,
                        LoginName = login,
                        DatabaseExists = exists,
                        DatabaseState = exists ? "online" : null,
                        OtherSessions = exists ? (int)Math.Min(int.MaxValue, sessions) : null,
                        CanRestore = canRestore,
                        PermissionCode = canRestore ? null
                            : query.Mode == RestoreMode.Replace ? PostgreSqlErrorCodes.RestoreReplacePermissionMissing
                            : PostgreSqlErrorCodes.RestoreCreatePermissionMissing,
                        DatabaseBytes = size,
                    };
                }
            }
        }
    }

    public async Task RestoreAsync(EngineRestoreRequest request, IProgress<EngineRestoreProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        PostgreSqlStatements.ValidateIdentifier(request.Database);
        if (request.Steps is [var first, ..] && PostgreSqlChain.IsCluster(first.Artifact))
        {
            await RestoreFromClusterAsync(request, first, progress, cancellationToken).ConfigureAwait(false);
            return;
        }

        if (request.Steps is not [var step] || step.Artifact.Kind != BackupKind.Full)
        {
            throw new RestoreException(RestoreFailures.ChainInvalid, "A PostgreSQL restore from a database backup uses exactly one full backup.");
        }

        await RestoreDumpAsync(request, step.Path, progress, cancellationToken).ConfigureAwait(false);
    }

    private async Task RestoreFromClusterAsync(EngineRestoreRequest request, Core.Chains.ChainRestoreStep full, IProgress<EngineRestoreProgress>? progress, CancellationToken cancellationToken)
    {
        if (full.Artifact.Kind != BackupKind.Full || request.Steps.Skip(1).Any(s => s.Artifact.Kind != BackupKind.Log || !PostgreSqlChain.IsCluster(s.Artifact)))
        {
            throw new RestoreException(RestoreFailures.ChainInvalid, "A PostgreSQL restore from a cluster backup uses one cluster backup and the WAL backups that follow it.");
        }

        if (_recovery is null)
        {
            throw new RestoreException(EngineErrorCodes.CapabilityNotSupported, "Restoring from a cluster backup needs the PostgreSQL recovery service.");
        }

        var source = request.SourceDatabase ?? request.Database;
        PostgreSqlStatements.ValidateIdentifier(source);
        var work = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(full.Path))!, "pgr-" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            var dump = await _recovery.RecoverDatabaseAsync(
                new Physical.PhysicalRecoveryRequest
                {
                    Server = request.Server,
                    WorkDirectory = work,
                    Full = full,
                    Logs = [.. request.Steps.Skip(1)],
                    Database = source,
                    StopAtUtc = request.StopAtUtc,
                },
                new Progress(p => progress?.Report(new EngineRestoreProgress(1, p / 2))),
                cancellationToken).ConfigureAwait(false);
            await RestoreDumpAsync(request, dump, new StepProgress(p => progress?.Report(new EngineRestoreProgress(request.Steps.Count, 50 + (p.Percent / 2)))), cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            PostgreSqlBackupService.TryDeleteDirectory(work);
        }
    }

    private async Task RestoreDumpAsync(EngineRestoreRequest request, string path, IProgress<EngineRestoreProgress>? progress, CancellationToken cancellationToken)
    {
        var artifact = new StagedArtifact(request.Server, request.Staging, path);
        var options = PostgreSqlRestoreOptions.From(PostgreSqlSettings.From(request.Server));
        var percent = new Progress(p => progress?.Report(new EngineRestoreProgress(1, p)));
        if (request.Mode == RestoreMode.NewDatabase)
        {
            var created = await _backup.RestoreDatabaseAsync(artifact, request.Database, options, percent, cancellationToken).ConfigureAwait(false);
            ThrowOnErrors(created, request.Database);
            return;
        }

        if (!await ExistsAsync(request.Server, request.Database, cancellationToken).ConfigureAwait(false))
        {
            throw new RestoreException(RestoreCodes.DatabaseMissing, $"Database '{request.Database}' does not exist, so it cannot be replaced.")
            {
                Condition = RestoreTargetCondition.ExistingUnchanged,
            };
        }

        var temporary = TemporaryName(request.Database);
        try
        {
            var restored = await _backup.RestoreDatabaseAsync(artifact, temporary, options, percent, cancellationToken).ConfigureAwait(false);
            ThrowOnErrors(restored, temporary);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            await TryDropAsync(request.Server, temporary).ConfigureAwait(false);
            throw ex is RestoreException restore
                ? new RestoreException(restore.Failure, restore.Message, restore) { Condition = RestoreTargetCondition.ExistingUnchanged }
                : new RestoreException(PostgreSqlErrorCodes.RestoreFailed, ex.Message, ex) { Condition = RestoreTargetCondition.ExistingUnchanged };
        }
        catch (OperationCanceledException)
        {
            await TryDropAsync(request.Server, temporary).ConfigureAwait(false);
            throw;
        }

        var connection = await _connections.OpenAsync(request.Server, cancellationToken: CancellationToken.None).ConfigureAwait(false);
        await using (connection.ConfigureAwait(false))
        {
            try
            {
                await ExecuteAsync(connection, PostgreSqlStatements.TerminateConnections, request.Database).ConfigureAwait(false);
                await ExecuteAsync(connection, "DROP DATABASE " + PostgreSqlStatements.QuoteIdentifier(request.Database), null).ConfigureAwait(false);
            }
            catch (PostgresException ex)
            {
                await TryDropAsync(request.Server, temporary).ConfigureAwait(false);
                throw new RestoreException(PostgreSqlErrors.CodeOf(ex), $"The existing database '{request.Database}' could not be dropped: {ex.MessageText}", ex)
                {
                    Condition = RestoreTargetCondition.ExistingUnchanged,
                };
            }

            try
            {
                await ExecuteAsync(
                        connection,
                        "ALTER DATABASE " + PostgreSqlStatements.QuoteIdentifier(temporary) + " RENAME TO " + PostgreSqlStatements.QuoteIdentifier(request.Database),
                        null)
                    .ConfigureAwait(false);
            }
            catch (PostgresException ex)
            {
                LogRenameFailed(ex, temporary, request.Database);
                throw new RestoreException(PostgreSqlErrors.CodeOf(ex), $"The restored copy '{temporary}' could not be renamed to '{request.Database}': {ex.MessageText}", ex)
                {
                    Condition = RestoreTargetCondition.ExistingRemoved,
                };
            }
        }

        progress?.Report(new EngineRestoreProgress(1, 100));
    }

    public Task<ConsistencyCheckResult> CheckAsync(ServerProfile server, string database, CancellationToken cancellationToken = default)
        => throw new EngineOperationException(EngineErrorCodes.CapabilityNotSupported, "PostgreSQL has no built-in consistency check that Laganor runs.");

    public async Task DropAsync(ServerProfile server, string database, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(server);
        PostgreSqlStatements.ValidateIdentifier(database);
        var connection = await _connections.OpenAsync(server, cancellationToken: cancellationToken).ConfigureAwait(false);
        await using (connection.ConfigureAwait(false))
        {
            await ExecuteAsync(connection, PostgreSqlStatements.TerminateConnections, database).ConfigureAwait(false);
            await ExecuteAsync(connection, "DROP DATABASE IF EXISTS " + PostgreSqlStatements.QuoteIdentifier(database), null).ConfigureAwait(false);
        }
    }

    public async Task<bool> ExistsAsync(ServerProfile server, string database, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(server);
        var connection = await _connections.OpenAsync(server, cancellationToken: cancellationToken).ConfigureAwait(false);
        await using (connection.ConfigureAwait(false))
        {
            var command = new NpgsqlCommand(PostgreSqlStatements.DatabaseExists, connection);
            await using (command.ConfigureAwait(false))
            {
                command.Parameters.AddWithValue(database);
                return await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is not (null or DBNull);
            }
        }
    }

    public static string TemporaryName(string database)
    {
        ArgumentNullException.ThrowIfNull(database);
        var suffix = ReplaceSuffix + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(4));
        var room = PostgreSqlStatements.MaxIdentifierBytes - suffix.Length;
        var stem = database;
        while (Encoding.UTF8.GetByteCount(stem) > room)
        {
            stem = stem[..^1];
        }

        return stem + suffix;
    }

    private const string RestoreFactsSql = """
        SELECT current_user::text,
               r.rolsuper,
               r.rolcreatedb,
               d.datname IS NOT NULL,
               COALESCE(pg_get_userbyid(d.datdba) = current_user, false),
               (SELECT count(*) FROM pg_stat_activity a WHERE a.datname = $1 AND a.pid <> pg_backend_pid()),
               CASE WHEN d.datname IS NOT NULL AND has_database_privilege(d.datname, 'CONNECT') THEN pg_database_size(d.datname) END
        FROM pg_roles r
        LEFT JOIN pg_database d ON d.datname = $1
        WHERE r.rolname = current_user
        """;

    private static void ThrowOnErrors(PostgreSqlRestoreResult result, string database)
    {
        if (!result.Succeeded)
        {
            throw new RestoreException(
                PostgreSqlErrorCodes.RestoreCompletedWithErrors,
                string.Create(CultureInfo.InvariantCulture, $"pg_restore reported {result.ErrorCount} error(s) while restoring '{database}': {string.Join(" | ", result.Errors.Take(10))}"));
        }
    }

    private static async Task ExecuteAsync(NpgsqlConnection connection, string sql, string? parameter)
    {
        var command = new NpgsqlCommand(sql, connection) { CommandTimeout = 0 };
        await using (command.ConfigureAwait(false))
        {
            if (parameter is not null)
            {
                command.Parameters.AddWithValue(parameter);
            }

            await command.ExecuteNonQueryAsync(CancellationToken.None).ConfigureAwait(false);
        }
    }

    private async Task TryDropAsync(ServerProfile server, string database)
    {
        try
        {
            await DropAsync(server, database, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is NpgsqlException or EngineOperationException)
        {
            LogDropFailed(ex, database);
        }
    }

    private sealed class Progress(Action<int> report) : IProgress<int>
    {
        public void Report(int value) => report(value);
    }

    private sealed class StepProgress(Action<EngineRestoreProgress> report) : IProgress<EngineRestoreProgress>
    {
        public void Report(EngineRestoreProgress value) => report(value);
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "The restored copy {Temporary} could not be renamed to {Database}.")]
    private partial void LogRenameFailed(Exception exception, string temporary, string database);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Database {Database} could not be dropped.")]
    private partial void LogDropFailed(Exception exception, string database);
}
