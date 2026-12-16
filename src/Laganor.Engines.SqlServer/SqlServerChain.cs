using System.Data;
using System.Globalization;
using Laganor.Core.Chains;
using Laganor.Core.Engines;
using Laganor.Core.Restore;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;

namespace Laganor.Engines.SqlServer;

public sealed partial class SqlServerChain : IEngineChain
{
    private const string SimpleRecoveryModel = "SIMPLE";

    private readonly SqlConnectionFactory _connections;
    private readonly ILogger<SqlServerChain> _logger;

    private readonly Laganor.Core.Staging.StagingShares? _shares;

    public SqlServerChain(SqlConnectionFactory connections, ILogger<SqlServerChain> logger, Laganor.Core.Staging.StagingShares? shares = null)
    {
        _connections = connections;
        _logger = logger;
        _shares = shares;
    }

    public static IReadOnlyDictionary<string, string> Metadata(
        string? firstLsn,
        string? lastLsn,
        string? checkpointLsn,
        string? databaseBackupLsn,
        string? differentialBaseLsn,
        string? differentialBaseGuid,
        string? backupSetGuid,
        string? recoveryModel,
        bool copyOnly,
        string? backupType)
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        void Add(string key, string? value)
        {
            if (!string.IsNullOrWhiteSpace(value))
            {
                values[key] = value.Trim();
            }
        }

        Add(SqlServerChainMetadata.FirstLsn, firstLsn);
        Add(SqlServerChainMetadata.LastLsn, lastLsn);
        Add(SqlServerChainMetadata.CheckpointLsn, checkpointLsn);
        Add(SqlServerChainMetadata.DatabaseBackupLsn, databaseBackupLsn);
        Add(SqlServerChainMetadata.DifferentialBaseLsn, differentialBaseLsn);
        Add(SqlServerChainMetadata.DifferentialBaseGuid, differentialBaseGuid?.Trim().ToLowerInvariant());
        Add(SqlServerChainMetadata.BackupSetGuid, backupSetGuid?.Trim().ToLowerInvariant());
        Add(SqlServerChainMetadata.RecoveryModel, recoveryModel?.Trim().ToUpperInvariant());
        Add(SqlServerChainMetadata.BackupType, backupType);
        values[SqlServerChainMetadata.CopyOnly] = copyOnly ? "true" : "false";
        return values;
    }

    public bool IsDifferentialBase(ChainArtifact full, ChainArtifact differential)
    {
        ArgumentNullException.ThrowIfNull(full);
        ArgumentNullException.ThrowIfNull(differential);
        return full.Kind == BackupKind.Full
               && differential.Kind == BackupKind.Differential
               && Guid(full, SqlServerChainMetadata.BackupSetGuid) is { } setGuid
               && Guid(differential, SqlServerChainMetadata.DifferentialBaseGuid) is { } baseGuid
               && setGuid == baseGuid;
    }

    public LogFit FitLog(ChainArtifact previous, ChainArtifact log)
    {
        ArgumentNullException.ThrowIfNull(previous);
        ArgumentNullException.ThrowIfNull(log);
        if (Lsn(log, SqlServerChainMetadata.FirstLsn) is not { } first
            || Lsn(log, SqlServerChainMetadata.LastLsn) is not { } last
            || Lsn(previous, SqlServerChainMetadata.LastLsn) is not { } previousLast)
        {
            return LogFit.Gap;
        }

        if (previous.Kind == BackupKind.Log)
        {
            return first == previousLast ? LogFit.Continues : first > previousLast ? LogFit.Gap : LogFit.Before;
        }

        if (last <= previousLast)
        {
            return LogFit.Before;
        }

        return first <= previousLast ? LogFit.Continues : LogFit.Gap;
    }

    public async Task<ChainCheckResult> CheckAsync(ChainCheckRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        SqlStatements.ValidateIdentifier(request.Database, nameof(request));
        var state = await ReadStateAsync(request, cancellationToken).ConfigureAwait(false);
        return request.Kind switch
        {
            BackupKind.Differential => CheckDifferential(state, request.Candidates),
            BackupKind.Log => CheckLog(state, request.Candidates),
            _ => throw new EngineOperationException(
                EngineErrorCodes.CapabilityNotSupported,
                $"SQL Server chains only exist for differential and log backups, not {request.Kind}."),
        };
    }

    public static ChainCheckResult CheckDifferential(ChainState state, IReadOnlyList<ChainCandidate> candidates)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(candidates);
        var fulls = candidates.Where(c => c.Artifact.Kind == BackupKind.Full).ToList();
        if (state.DifferentialBaseKnown)
        {
            if (state.DifferentialBaseGuid is not { } baseGuid)
            {
                return ChainCheckResult.Broken(ChainCodes.NoBase);
            }

            var match = fulls.FirstOrDefault(c => Guid(c.Artifact, SqlServerChainMetadata.BackupSetGuid) == baseGuid);
            if (match is null)
            {
                return ChainCheckResult.Broken(fulls.Count == 0 ? ChainCodes.NoBase : ChainCodes.ForeignBackup);
            }

            return match.Stored ? ChainCheckResult.Continues(match.Artifact.ArtifactId) : ChainCheckResult.Broken(ChainCodes.BaseFailed);
        }

        var newest = fulls.FirstOrDefault(c => !c.Artifact.CopyOnly);
        if (newest is null)
        {
            return ChainCheckResult.Broken(ChainCodes.NoBase);
        }

        return newest.Stored ? ChainCheckResult.Continues(newest.Artifact.ArtifactId) : ChainCheckResult.Broken(ChainCodes.BaseFailed);
    }

    public static ChainCheckResult CheckLog(ChainState state, IReadOnlyList<ChainCandidate> candidates)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(candidates);
        if (string.Equals(state.RecoveryModel, SimpleRecoveryModel, StringComparison.OrdinalIgnoreCase))
        {
            return ChainCheckResult.Broken(SqlServerChainCodes.RecoveryModelSimple);
        }

        var logs = candidates.Where(c => c.Artifact.Kind == BackupKind.Log).ToList();
        var fulls = candidates.Where(c => c.Artifact.Kind == BackupKind.Full).ToList();
        var previous = logs.FirstOrDefault();
        if (!state.LogStateKnown)
        {
            var newestFull = fulls.FirstOrDefault(f => f.Stored);
            if (previous is null || (newestFull is not null && newestFull.Artifact.StartedUtc > previous.Artifact.StartedUtc))
            {
                return newestFull is null ? ChainCheckResult.Broken(ChainCodes.NoBase) : ChainCheckResult.Continues(newestFull.Artifact.ArtifactId);
            }

            return previous.Stored ? ChainCheckResult.Continues(previous.Artifact.ArtifactId) : ChainCheckResult.Broken(ChainCodes.BaseFailed);
        }

        if (state.NextLogFirstLsn is not { } next)
        {
            return ChainCheckResult.Broken(logs.Count > 0 ? SqlServerChainCodes.RecoveryModelChanged : SqlServerChainCodes.LogChainNotStarted);
        }

        var restarting = fulls
            .Where(f => f.Stored
                        && (previous is null || f.Artifact.StartedUtc > previous.Artifact.StartedUtc)
                        && Lsn(f.Artifact, SqlServerChainMetadata.LastLsn) is { } fullLast
                        && fullLast >= next)
            .FirstOrDefault();
        if (previous is not null && Lsn(previous.Artifact, SqlServerChainMetadata.LastLsn) == next)
        {
            if (restarting is not null)
            {
                return ChainCheckResult.Continues(restarting.Artifact.ArtifactId);
            }

            return previous.Stored ? ChainCheckResult.Continues(previous.Artifact.ArtifactId) : ChainCheckResult.Broken(ChainCodes.BaseFailed);
        }

        if (restarting is not null)
        {
            return ChainCheckResult.Continues(restarting.Artifact.ArtifactId);
        }

        if (previous is null && fulls.Any(f => !f.Stored && Lsn(f.Artifact, SqlServerChainMetadata.LastLsn) is { } last && last >= next))
        {
            return ChainCheckResult.Broken(ChainCodes.BaseFailed);
        }

        return ChainCheckResult.Broken(fulls.Count == 0 && logs.Count == 0 ? ChainCodes.NoBase : ChainCodes.ForeignBackup);
    }

    public async Task RestoreChainAsync(ChainRestoreRequest request, IProgress<int>? percent = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        SqlStatements.ValidateIdentifier(request.NewDatabaseName, nameof(request));
        if (request.Steps.Count == 0 || request.Steps[0].Artifact.Kind != BackupKind.Full)
        {
            throw new RestoreException(RestoreFailures.ChainInvalid, "A chain restore starts with a full backup.");
        }

        var server = request.Server;
        var database = request.NewDatabaseName;
        var connection = await _connections.OpenAsync(server, cancellationToken: cancellationToken).ConfigureAwait(false);
        await using (connection.ConfigureAwait(false))
        {
            if (await SqlServerBackupService.DatabaseExistsAsync(connection, database, cancellationToken).ConfigureAwait(false))
            {
                throw new RestoreException(
                    RestoreFailures.TargetDatabaseExists,
                    $"Database '{database}' already exists; restores only create new databases.");
            }

            var stopAt = request.StopAtUtc is { } utc ? utc.UtcDateTime.AddSeconds(await ServerOffsetSecondsAsync(connection, cancellationToken).ConfigureAwait(false)) : (DateTime?)null;
            var onInfo = SqlServerBackupService.PercentHandler(percent);
            connection.InfoMessage += onInfo;
            try
            {
                for (var i = 0; i < request.Steps.Count; i++)
                {
                    var step = request.Steps[i];
                    var path = request.Staging.ToServerPath(step.Path);
                    LogRestoreStep(server.DisplayName, database, step.Artifact.Kind, path);
                    await ShareStaging.EnsureOnShareAsync(_shares, request.Staging, step.Path, cancellationToken).ConfigureAwait(false);
                    try
                    {
                        switch (step.Artifact.Kind)
                        {
                            case BackupKind.Full when i == 0:
                                await RestoreFullAsync(connection, database, path, cancellationToken).ConfigureAwait(false);
                                break;
                            case BackupKind.Differential:
                                await ExecuteAsync(connection, SqlStatements.RestoreChainDifferential, database, path, null, cancellationToken).ConfigureAwait(false);
                                break;
                            case BackupKind.Log:
                                await ExecuteAsync(connection, SqlStatements.RestoreChainLog(stopAt is not null), database, path, stopAt, cancellationToken).ConfigureAwait(false);
                                break;
                            default:
                                throw new RestoreException(RestoreFailures.ChainInvalid, "A chain restore has exactly one full backup, at its start.");
                        }
                    }
                    finally
                    {
                        await ShareStaging.RemoveAsync(_shares, request.Staging, step.Path).ConfigureAwait(false);
                    }
                }

                await ExecuteAsync(connection, SqlStatements.RecoverDatabase, database, null, null, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (cancellationToken.IsCancellationRequested && ex is not OperationCanceledException)
            {
                throw new OperationCanceledException("The restore was cancelled.", ex, cancellationToken);
            }
            finally
            {
                connection.InfoMessage -= onInfo;
            }
        }
    }

    private static async Task RestoreFullAsync(SqlConnection connection, string database, string path, CancellationToken cancellationToken)
    {
        var (dataDirectory, logDirectory) = await SqlServerBackupService.ReadDefaultDirectoriesAsync(connection, cancellationToken).ConfigureAwait(false);
        var files = await SqlServerBackupService.ReadFileListAsync(connection, path, SqlServerBackupService.UnlimitedTimeout, cancellationToken).ConfigureAwait(false);
        var relocations = RestoreFilePlanner.Plan(database, files, dataDirectory, logDirectory);
        var command = new SqlCommand(SqlStatements.RestoreChainFull(relocations.Count), connection) { CommandTimeout = SqlServerBackupService.UnlimitedTimeout };
        await using (command.ConfigureAwait(false))
        {
            command.Parameters.Add(SqlServerBackupService.DatabaseParameter(database));
            command.Parameters.Add(SqlServerBackupService.PathParameter(path));
            for (var i = 0; i < relocations.Count; i++)
            {
                command.Parameters.Add(new SqlParameter(SqlStatements.LogicalNameParameter(i), SqlDbType.NVarChar, SqlStatements.MaxIdentifierLength)
                {
                    Value = relocations[i].LogicalName,
                });
                command.Parameters.Add(new SqlParameter(SqlStatements.PhysicalPathParameter(i), SqlDbType.NVarChar, 4000)
                {
                    Value = relocations[i].PhysicalPath,
                });
            }

            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private static async Task ExecuteAsync(SqlConnection connection, string sql, string database, string? path, DateTime? stopAt, CancellationToken cancellationToken)
    {
        var command = new SqlCommand(sql, connection) { CommandTimeout = SqlServerBackupService.UnlimitedTimeout };
        await using (command.ConfigureAwait(false))
        {
            command.Parameters.Add(SqlServerBackupService.DatabaseParameter(database));
            if (path is not null)
            {
                command.Parameters.Add(SqlServerBackupService.PathParameter(path));
            }

            if (stopAt is { } point)
            {
                command.Parameters.Add(new SqlParameter(SqlStatements.StopAtParameter, SqlDbType.DateTime2) { Value = point });
            }

            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private static async Task<int> ServerOffsetSecondsAsync(SqlConnection connection, CancellationToken cancellationToken)
    {
        var command = new SqlCommand(SqlStatements.ServerUtcOffsetSeconds, connection);
        await using (command.ConfigureAwait(false))
        {
            return Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false), CultureInfo.InvariantCulture);
        }
    }

    private async Task<ChainState> ReadStateAsync(ChainCheckRequest request, CancellationToken cancellationToken)
    {
        string? recoveryModel = null;
        decimal? next = null;
        var logKnown = false;
        string? baseGuid = null;
        var baseKnown = false;
        var connection = await _connections.OpenAsync(request.Server, cancellationToken: cancellationToken).ConfigureAwait(false);
        await using (connection.ConfigureAwait(false))
        {
            var command = new SqlCommand(SqlStatements.ChainState, connection);
            await using (command.ConfigureAwait(false))
            {
                command.Parameters.Add(SqlServerBackupService.DatabaseParameter(request.Database));
                var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                await using (reader.ConfigureAwait(false))
                {
                    if (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                    {
                        recoveryModel = reader.IsDBNull(0) ? null : reader.GetString(0);
                        logKnown = !reader.IsDBNull(2) && reader.GetInt32(2) == 1;
                        next = reader.IsDBNull(1) ? null : ParseLsn(reader.GetString(1));
                    }
                }
            }

            if (request.Kind == BackupKind.Differential)
            {
                try
                {
                    var files = new SqlCommand(SqlStatements.DifferentialBase(request.Database), connection);
                    await using (files.ConfigureAwait(false))
                    {
                        var reader = await files.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                        await using (reader.ConfigureAwait(false))
                        {
                            if (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                            {
                                baseKnown = true;
                                var guid = reader.IsDBNull(0) ? null : reader.GetString(0).Trim().ToLowerInvariant();
                                baseGuid = guid is null || System.Guid.TryParse(guid, out var parsed) && parsed == System.Guid.Empty ? null : guid;
                            }
                        }
                    }
                }
                catch (SqlException ex)
                {
                    LogStateUnreadable(request.Database, ex.Number);
                }
            }
        }

        return new ChainState(recoveryModel, logKnown, next, baseKnown, baseGuid);
    }

    private static string? Guid(ChainArtifact artifact, string key)
        => artifact.Metadata.TryGetValue(key, out var value) && !string.IsNullOrWhiteSpace(value) ? value.Trim().ToLowerInvariant() : null;

    private static decimal? Lsn(ChainArtifact artifact, string key)
        => artifact.Metadata.TryGetValue(key, out var value) ? ParseLsn(value) : null;

    public static decimal? ParseLsn(string? value)
        => decimal.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var lsn) ? lsn : null;

    [LoggerMessage(Level = LogLevel.Information, Message = "Restoring the {Kind} backup {Path} into {Database} on {Server}.")]
    private partial void LogRestoreStep(string server, string database, BackupKind kind, string path);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The differential base of {Database} could not be read (SQL error {Number}); falling back to the catalog.")]
    private partial void LogStateUnreadable(string database, int number);
}

public sealed record ChainState(string? RecoveryModel, bool LogStateKnown, decimal? NextLogFirstLsn, bool DifferentialBaseKnown, string? DifferentialBaseGuid);
