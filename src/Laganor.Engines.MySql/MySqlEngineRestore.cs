using System.Globalization;
using System.Security.Cryptography;
using Laganor.Core.Configuration;
using Laganor.Core.Chains;
using Laganor.Core.Engines;
using Laganor.Core.Restore;
using Microsoft.Extensions.Logging;
using MySqlConnector;

namespace Laganor.Engines.MySql;

public sealed partial class MySqlEngineRestore : IEngineRestore
{
    public const string ReplacePrefix = "lgnr_";

    private readonly EngineFlavor _flavor;
    private readonly MySqlCatalog _catalog;
    private readonly MySqlBackupService _backup;
    private readonly ILogger _logger;

    public MySqlEngineRestore(EngineFlavor flavor, MySqlCatalog catalog, MySqlBackupService backup, ILogger logger)
    {
        ArgumentNullException.ThrowIfNull(flavor);
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(backup);
        _flavor = flavor;
        _catalog = catalog;
        _backup = backup;
        _logger = logger;
    }

    public static RestoreCapabilities CapabilitiesFor(EngineFlavor flavor)
    {
        ArgumentNullException.ThrowIfNull(flavor);
        return new RestoreCapabilities
        {
            PointInTime = true,
            Replace = true,
            ConsistencyCheck = true,
            ConsistencyCheckName = "CHECK TABLE",
            Unsupported =
            [
                new UnsupportedRestoreOption(RestoreOption.LeaveRestoring, flavor.Code(MySqlErrorNames.NoRestoringState)),
                new UnsupportedRestoreOption(RestoreOption.FilePlacement, flavor.Code(MySqlErrorNames.NoFilePlacement)),
                new UnsupportedRestoreOption(RestoreOption.TargetDiskSpace, flavor.Code(MySqlErrorNames.DiskSpaceNotReported)),
            ],
        };
    }

    private MySqlConnectionFactory Connections => _catalog.Connections;

    public string? ValidateName(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return RestoreCodes.NameRequired;
        }

        if (!MySqlStatements.IsValidSchemaName(name) || name != name.Trim() || name.Any(char.IsControl) || name.Contains('/', StringComparison.Ordinal) || name.Contains('\\', StringComparison.Ordinal))
        {
            return RestoreCodes.NameInvalid;
        }

        return EngineFlavor.IsSystemSchema(name) ? _flavor.Code(MySqlErrorNames.RestoreNameReserved) : null;
    }

    public async Task<RestoreTargetFacts> InspectAsync(RestoreTargetQuery query, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        MySqlConnection connection;
        try
        {
            connection = await Connections.OpenAsync(query.Server, cancellationToken: cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is MySqlException or EngineOperationException or InvalidOperationException)
        {
            return RestoreTargetFacts.Unreachable(ex is EngineOperationException engine ? engine.Code : RestoreCodes.TargetUnreachable, ex.Message);
        }

        await using (connection.ConfigureAwait(false))
        {
            var facts = await MySqlCatalog.ReadFactsAsync(connection, cancellationToken).ConfigureAwait(false);
            var exists = await SchemaExistsAsync(connection, query.Database, cancellationToken).ConfigureAwait(false);
            var grants = facts.Grants;
            var canCreate = !facts.GrantsKnown || grants.HasGlobal(Privileges.Create);
            var canRestore = query.Mode == RestoreMode.Replace
                ? exists && canCreate && (!facts.GrantsKnown || grants.Has(Privileges.Drop, query.Database))
                : canCreate;
            int? sessions = exists ? await TryCountSessionsAsync(connection, query.Database, cancellationToken).ConfigureAwait(false) : null;
            long? size = exists ? await TrySizeAsync(connection, query.Database, cancellationToken).ConfigureAwait(false) : null;
            return new RestoreTargetFacts
            {
                Reachable = true,
                ServerName = query.Server.Connection.Host,
                LoginName = facts.CurrentUser,
                DatabaseExists = exists,
                DatabaseState = exists ? "online" : null,
                OtherSessions = sessions,
                CanRestore = canRestore,
                PermissionCode = canRestore ? null
                    : _flavor.Code(query.Mode == RestoreMode.Replace ? MySqlErrorNames.RestoreReplacePermissionMissing : MySqlErrorNames.RestoreCreatePermissionMissing),
                DatabaseBytes = size,
            };
        }
    }

    public async Task RestoreAsync(EngineRestoreRequest request, IProgress<EngineRestoreProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Steps.Count == 0 || request.Steps[0].Artifact.Kind != BackupKind.Full || request.Steps.Skip(1).Any(s => s.Artifact.Kind != BackupKind.Log))
        {
            throw new RestoreException(RestoreFailures.ChainInvalid, $"A {_flavor.ProductName} restore uses one full backup followed by binary log backups.");
        }

        var step = request.Steps[0];
        var logs = request.Steps.Skip(1).ToList();

        var artifact = new StagedArtifact(request.Server, request.Staging, step.Path) { Metadata = step.Artifact.Metadata };
        if (MySqlBackupService.IsGlobals(artifact) || await MySqlBackupService.IsAccountsDumpAsync(step.Path, cancellationToken).ConfigureAwait(false))
        {
            throw new RestoreException(_flavor.Code(MySqlErrorNames.GlobalsRestoreIsSeparate), "This backup holds accounts and grants, not a schema.");
        }

        if (request.Mode == RestoreMode.NewDatabase)
        {
            var first = new Percent(p => progress?.Report(new EngineRestoreProgress(1, logs.Count == 0 ? p : p * 7 / 10)));
            await _backup.LoadSchemaAsync(artifact, request.Database, first, cancellationToken).ConfigureAwait(false);
            await ApplyLogsAsync(request, step, logs, progress, cancellationToken).ConfigureAwait(false);
            return;
        }

        if (!await ExistsAsync(request.Server, request.Database, cancellationToken).ConfigureAwait(false))
        {
            throw new RestoreException(RestoreCodes.DatabaseMissing, $"Schema '{request.Database}' does not exist, so it cannot be replaced.")
            {
                Condition = RestoreTargetCondition.ExistingUnchanged,
            };
        }

        var trial = TemporaryName();
        try
        {
            var half = new Percent(p => progress?.Report(new EngineRestoreProgress(1, p / 2)));
            await _backup.LoadSchemaAsync(artifact, trial, half, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw ex is RestoreException or EngineOperationException
                ? new RestoreException(CodeOf(ex), ex.Message, ex) { Condition = RestoreTargetCondition.ExistingUnchanged }
                : new RestoreException(_flavor.Code(MySqlErrorNames.RestoreFailed), ex.Message, ex) { Condition = RestoreTargetCondition.ExistingUnchanged };
        }
        finally
        {
            await TryDropAsync(request.Server, trial).ConfigureAwait(false);
        }

        await _backup.DropSchemaAsync(request.Server, request.Database, CancellationToken.None).ConfigureAwait(false);
        try
        {
            var rest = new Percent(p => progress?.Report(new EngineRestoreProgress(1, 50 + (logs.Count == 0 ? p / 2 : p * 3 / 10))));
            await _backup.LoadSchemaAsync(artifact, request.Database, rest, cancellationToken).ConfigureAwait(false);
            await ApplyLogsAsync(request, step, logs, progress, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            LogReplaceFailed(ex, _flavor.EngineId, request.Database);
            if (ex is OperationCanceledException)
            {
                throw new OperationCanceledException(ex.Message, new RestoreException(RestoreFailures.Cancelled, ex.Message) { Condition = RestoreTargetCondition.ExistingRemoved }, cancellationToken);
            }

            throw new RestoreException(CodeOf(ex), ex.Message, ex) { Condition = RestoreTargetCondition.ExistingRemoved };
        }
    }

    private async Task ApplyLogsAsync(EngineRestoreRequest request, ChainRestoreStep full, List<ChainRestoreStep> logs, IProgress<EngineRestoreProgress>? progress, CancellationToken cancellationToken)
    {
        if (logs.Count == 0)
        {
            return;
        }

        var from = MySqlBackupService.EndOf(full.Artifact, _flavor)
            ?? throw new RestoreException(_flavor.Code(MySqlErrorNames.BinaryLogPositionNotExact), "The full backup did not record an exact binary log position, so binary logs cannot be applied after it.");
        var source = full.Artifact.Metadata.TryGetValue(_flavor.Key(MySqlMetadataNames.Schema), out var schema) && schema.Length > 0 ? schema : request.Database;
        progress?.Report(new EngineRestoreProgress(request.Steps.Count, 75));
        var work = Path.Combine(Path.GetDirectoryName(full.Path) ?? ".", "binlog-apply");
        try
        {
            await _backup.ApplyBinaryLogsAsync(request.Server, from, [.. logs.Select(l => l.Path)], source, request.Database, request.StopAtUtc, work, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            if (Directory.Exists(work))
            {
                Directory.Delete(work, recursive: true);
            }
        }

        progress?.Report(new EngineRestoreProgress(request.Steps.Count, 100));
    }

    public async Task<ConsistencyCheckResult> CheckAsync(ServerProfile server, string database, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(server);
        var connection = await Connections.OpenAsync(server, cancellationToken: cancellationToken).ConfigureAwait(false);
        await using (connection.ConfigureAwait(false))
        {
            var tables = new List<string>();
            var list = new MySqlCommand(TablesOfSchema, connection);
            await using (list.ConfigureAwait(false))
            {
                list.Parameters.AddWithValue(MySqlStatements.SchemaParameter, database);
                var reader = await list.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                await using (reader.ConfigureAwait(false))
                {
                    while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                    {
                        tables.Add(reader.GetString(0));
                    }
                }
            }

            var problems = new List<string>();
            foreach (var table in tables)
            {
                var check = new MySqlCommand("CHECK TABLE " + MySqlStatements.QuoteIdentifier(database) + "." + MySqlStatements.QuoteIdentifier(table), connection) { CommandTimeout = 0 };
                await using (check.ConfigureAwait(false))
                {
                    var reader = await check.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                    await using (reader.ConfigureAwait(false))
                    {
                        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                        {
                            var type = reader.GetString(2);
                            var text = reader.GetString(3);
                            if (string.Equals(type, "error", StringComparison.OrdinalIgnoreCase)
                                || (string.Equals(type, "status", StringComparison.OrdinalIgnoreCase) && !string.Equals(text, "OK", StringComparison.OrdinalIgnoreCase)))
                            {
                                problems.Add(string.Create(CultureInfo.InvariantCulture, $"{table}: {text}"));
                            }
                        }
                    }
                }
            }

            return new ConsistencyCheckResult(problems.Count == 0, problems.Count, problems.Count == 0 ? null : string.Join(" | ", problems.Take(10)));
        }
    }

    public Task DropAsync(ServerProfile server, string database, CancellationToken cancellationToken = default)
        => _backup.DropSchemaAsync(server, database, cancellationToken);

    public async Task<bool> ExistsAsync(ServerProfile server, string database, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(server);
        var connection = await Connections.OpenAsync(server, cancellationToken: cancellationToken).ConfigureAwait(false);
        await using (connection.ConfigureAwait(false))
        {
            return await SchemaExistsAsync(connection, database, cancellationToken).ConfigureAwait(false);
        }
    }

    public static string TemporaryName() => ReplacePrefix + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(8));

    private const string TablesOfSchema = "SELECT TABLE_NAME FROM information_schema.TABLES WHERE TABLE_SCHEMA = " + MySqlStatements.SchemaParameter + " AND TABLE_TYPE = 'BASE TABLE' ORDER BY TABLE_NAME";

    private const string SessionsOfSchema = "SELECT COUNT(*) FROM information_schema.PROCESSLIST WHERE DB = " + MySqlStatements.SchemaParameter + " AND ID <> CONNECTION_ID()";

    private const string SizeOfSchema = "SELECT COALESCE(SUM(DATA_LENGTH + INDEX_LENGTH), 0) FROM information_schema.TABLES WHERE TABLE_SCHEMA = " + MySqlStatements.SchemaParameter;

    private string CodeOf(Exception exception) => exception switch
    {
        RestoreException restore => restore.Failure,
        EngineOperationException engine => engine.Code,
        _ => _flavor.Code(MySqlErrorNames.RestoreFailed),
    };

    private static async Task<bool> SchemaExistsAsync(MySqlConnection connection, string schema, CancellationToken cancellationToken)
    {
        var command = new MySqlCommand(MySqlStatements.SchemaExists, connection);
        await using (command.ConfigureAwait(false))
        {
            command.Parameters.AddWithValue(MySqlStatements.SchemaParameter, schema);
            return Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false), CultureInfo.InvariantCulture) > 0;
        }
    }

    private async Task<int?> TryCountSessionsAsync(MySqlConnection connection, string schema, CancellationToken cancellationToken)
    {
        try
        {
            var command = new MySqlCommand(SessionsOfSchema, connection);
            await using (command.ConfigureAwait(false))
            {
                command.Parameters.AddWithValue(MySqlStatements.SchemaParameter, schema);
                return Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false), CultureInfo.InvariantCulture);
            }
        }
        catch (MySqlException ex)
        {
            LogNotReadable(ex, _flavor.EngineId, "sessions");
            return null;
        }
    }

    private async Task<long?> TrySizeAsync(MySqlConnection connection, string schema, CancellationToken cancellationToken)
    {
        try
        {
            var command = new MySqlCommand(SizeOfSchema, connection);
            await using (command.ConfigureAwait(false))
            {
                command.Parameters.AddWithValue(MySqlStatements.SchemaParameter, schema);
                return Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false), CultureInfo.InvariantCulture);
            }
        }
        catch (MySqlException ex)
        {
            LogNotReadable(ex, _flavor.EngineId, "size");
            return null;
        }
    }

    private async Task TryDropAsync(ServerProfile server, string schema)
    {
        try
        {
            await _backup.DropSchemaAsync(server, schema, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is MySqlException or EngineOperationException or InvalidOperationException)
        {
            LogNotReadable(ex, _flavor.EngineId, "drop");
        }
    }

    private sealed class Percent(Action<int> report) : IProgress<int>
    {
        public void Report(int value) => report(value);
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "{Engine}: loading the backup into {Schema} after dropping it failed.")]
    private partial void LogReplaceFailed(Exception exception, string engine, string schema);

    [LoggerMessage(Level = LogLevel.Warning, Message = "{Engine}: the {What} step of a restore did not succeed.")]
    private partial void LogNotReadable(Exception exception, string engine, string what);
}
