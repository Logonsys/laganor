using System.Data;
using System.Globalization;
using System.Text.Json;
using Laganor.Core.Chains;
using Laganor.Core.Configuration;
using Laganor.Core.Engines;
using Laganor.Core.Restore;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;

namespace Laganor.Engines.SqlServer;

public sealed record SqlServerFileRecord(string Logical, string Physical, string Type, long Bytes);

public sealed partial class SqlServerRestore : IEngineRestore
{
    public const string OnlineState = "ONLINE";
    public const string RestoringState = "RESTORING";
    private const int PathParameterLength = 4000;

    private static readonly string[] _reservedNames = ["master", "model", "msdb", "tempdb"];

    private readonly SqlConnectionFactory _connections;
    private readonly ILogger<SqlServerRestore> _logger;

    private readonly Laganor.Core.Staging.StagingShares? _shares;

    public SqlServerRestore(SqlConnectionFactory connections, ILogger<SqlServerRestore> logger, Laganor.Core.Staging.StagingShares? shares = null)
    {
        _connections = connections;
        _logger = logger;
        _shares = shares;
    }

    public static RestoreCapabilities Capabilities { get; } = new()
    {
        PointInTime = true,
        Replace = true,
        LeaveRestoring = true,
        ConsistencyCheck = true,
        ConsistencyCheckName = "DBCC CHECKDB",
        FilePlacements = [RestoreFilePlacement.ServerDefault, RestoreFilePlacement.Original, RestoreFilePlacement.Chosen],
        ReportsTargetDiskSpace = true,
    };

    public string? ValidateName(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return RestoreCodes.NameRequired;
        }

        if (name.Length > SqlStatements.MaxIdentifierLength || name != name.Trim()
            || !name.All(c => char.IsLetterOrDigit(c) || c is '_' or '-' or '.' or ' ' or '$' or '#' or '@'))
        {
            return RestoreCodes.NameInvalid;
        }

        return _reservedNames.Contains(name, StringComparer.OrdinalIgnoreCase) ? SqlServerRestoreCodes.NameReserved : null;
    }

    public async Task<RestoreTargetFacts> InspectAsync(RestoreTargetQuery query, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        SqlConnection connection;
        try
        {
            connection = await _connections.OpenAsync(query.Server, cancellationToken: cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is SqlException or InvalidOperationException or EngineOperationException)
        {
            return RestoreTargetFacts.Unreachable(RestoreCodes.TargetUnreachable, ex.Message);
        }

        await using (connection.ConfigureAwait(false))
        {
            var facts = new RestoreTargetFacts { Reachable = true, ServerName = query.Server.Connection.Host };
            var command = new SqlCommand(SqlStatements.RestoreTargetFacts, connection);
            await using (command.ConfigureAwait(false))
            {
                command.Parameters.Add(SqlServerBackupService.DatabaseParameter(query.Database));
                command.Parameters.Add(new SqlParameter(SqlStatements.OriginalParameter, SqlDbType.NVarChar, SqlStatements.MaxIdentifierLength)
                {
                    Value = query is { OriginalOnTarget: true, OriginalDatabase: { } original } ? original : DBNull.Value,
                });
                var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                await using (reader.ConfigureAwait(false))
                {
                    await reader.ReadAsync(cancellationToken).ConfigureAwait(false);
                    var login = reader.IsDBNull(0) ? null : reader.GetString(0);
                    var canCreate = !reader.IsDBNull(1) && reader.GetInt32(1) == 1;
                    var serverRole = !reader.IsDBNull(2) && reader.GetInt32(2) == 1;
                    var state = reader.IsDBNull(3) ? null : reader.GetString(3);
                    var owner = !reader.IsDBNull(4) && reader.GetInt32(4) == 1;
                    var exists = state is not null;
                    var administrator = !reader.IsDBNull(5) && reader.GetInt32(5) == 1;
                    var altersAny = !reader.IsDBNull(6) && reader.GetInt32(6) == 1;
                    bool? controlsOriginal = reader.IsDBNull(7) ? null : reader.GetInt32(7) == 1;
                    var canRestore = query.Mode == RestoreMode.Replace ? exists && (serverRole || owner) : canCreate;
                    facts = facts with
                    {
                        LoginName = login,
                        DatabaseExists = exists,
                        DatabaseState = state,
                        CanRestore = canRestore,
                        CanCheckCopy = administrator ? true : controlsOriginal,
                        CanRemoveCopy = administrator || altersAny ? true : controlsOriginal,
                        PermissionCode = canRestore ? null
                            : query.Mode == RestoreMode.Replace ? SqlServerRestoreCodes.ReplacePermissionMissing
                            : SqlServerRestoreCodes.CreatePermissionMissing,
                    };
                }
            }

            if (facts.DatabaseExists)
            {
                facts = facts with { OtherSessions = await TryCountSessionsAsync(connection, query.Database, cancellationToken).ConfigureAwait(false) };
            }

            var (dataDefault, logDefault) = await SqlServerBackupService.ReadDefaultDirectoriesAsync(connection, cancellationToken).ConfigureAwait(false);
            var (data, log) = query.Placement switch
            {
                RestoreFilePlacement.Chosen => (query.DataFolder ?? "", string.IsNullOrWhiteSpace(query.LogFolder) ? query.DataFolder ?? "" : query.LogFolder),
                RestoreFilePlacement.Original => await OriginalFoldersAsync(connection, query.OriginalDatabase ?? query.Database, cancellationToken).ConfigureAwait(false) ?? (dataDefault, logDefault),
                _ => (dataDefault, logDefault),
            };
            facts = facts with { DataFolder = data, LogFolder = log };
            if (query.Placement == RestoreFilePlacement.Chosen)
            {
                foreach (var folder in new[] { data, log }.Distinct(StringComparer.OrdinalIgnoreCase))
                {
                    if (string.IsNullOrWhiteSpace(folder) || await TryFolderExistsAsync(connection, folder, cancellationToken).ConfigureAwait(false) == false)
                    {
                        return facts with { MissingFolder = folder, DiskPath = folder };
                    }
                }
            }

            var volumes = await TryReadVolumesAsync(connection, cancellationToken).ConfigureAwait(false);
            var volume = volumes
                .Where(v => FolderOnVolume(data, v.MountPoint))
                .OrderByDescending(v => v.MountPoint.Length)
                .FirstOrDefault();
            return volume is null ? facts with { DiskPath = data } : facts with { DiskFreeBytes = volume.AvailableBytes, DiskPath = data };
        }
    }

    public async Task RestoreAsync(EngineRestoreRequest request, IProgress<EngineRestoreProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        SqlStatements.ValidateIdentifier(request.Database, nameof(request));
        if (request.Steps.Count == 0 || request.Steps[0].Artifact.Kind != BackupKind.Full)
        {
            throw new RestoreException(RestoreFailures.ChainInvalid, "A chain restore starts with a full backup.");
        }

        var database = request.Database;
        var replace = request.Mode == RestoreMode.Replace;
        var connection = await _connections.OpenAsync(request.Server, cancellationToken: cancellationToken).ConfigureAwait(false);
        await using (connection.ConfigureAwait(false))
        {
            var state = await StateAsync(connection, database, cancellationToken).ConfigureAwait(false);
            if (!replace && state is not null)
            {
                throw new RestoreException(RestoreFailures.TargetDatabaseExists, $"Database '{database}' already exists; choose another name or replace it.")
                {
                    Condition = RestoreTargetCondition.Unchanged,
                };
            }

            if (replace && state is null)
            {
                throw new RestoreException(RestoreCodes.DatabaseMissing, $"Database '{database}' does not exist, so it cannot be replaced.")
                {
                    Condition = RestoreTargetCondition.ExistingUnchanged,
                };
            }

            var existingFiles = replace ? await ReadFilesAsync(connection, database, cancellationToken).ConfigureAwait(false) : [];
            var stopAt = request.StopAtUtc is { } utc ? utc.UtcDateTime.AddSeconds(await ServerOffsetSecondsAsync(connection, cancellationToken).ConfigureAwait(false)) : (DateTime?)null;
            var current = 1;
            var onInfo = new SqlInfoMessageEventHandler((_, e) =>
            {
                foreach (SqlError error in e.Errors)
                {
                    if (SqlErrors.TryParsePercent(error.Number, error.Message, out var value))
                    {
                        progress?.Report(new EngineRestoreProgress(current, value));
                    }
                }
            });
            connection.InfoMessage += onInfo;
            var restoring = false;
            var credentials = new List<string>();
            try
            {
                foreach (var remote in request.Steps.Select(s => s.Remote).OfType<ServerReadSource>())
                {
                    var name = SqlServerBackupService.CredentialNameFor(remote.Location, SqlServerBackupService.S3Url(remote.Location, remote.Key));
                    if (!credentials.Contains(name, StringComparer.Ordinal))
                    {
                        credentials.Add(name);
                        await SqlServerBackupService.CreateCredentialAsync(connection, remote.Location, name, cancellationToken).ConfigureAwait(false);
                    }
                }

                if (replace && string.Equals(state, OnlineState, StringComparison.OrdinalIgnoreCase))
                {
                    await ExecuteAsync(connection, SqlStatements.SetSingleUser, database, null, null, cancellationToken).ConfigureAwait(false);
                }

                for (var i = 0; i < request.Steps.Count; i++)
                {
                    current = i + 1;
                    var step = request.Steps[i];
                    var fromUrl = step.Remote is not null;
                    var path = step.Remote is { } remote ? SqlServerBackupService.S3Url(remote.Location, remote.Key) : request.Staging.ToServerPath(step.Path);
                    progress?.Report(new EngineRestoreProgress(current, 0));
                    LogRestoreStep(request.Server.DisplayName, database, step.Artifact.Kind, current, request.Steps.Count);
                    if (!fromUrl)
                    {
                        await ShareStaging.EnsureOnShareAsync(_shares, request.Staging, step.Path, cancellationToken).ConfigureAwait(false);
                    }

                    try
                    {
                        switch (step.Artifact.Kind)
                        {
                            case BackupKind.Full when i == 0:
                                await RestoreFullAsync(connection, request, step, path, existingFiles, replace, fromUrl, cancellationToken).ConfigureAwait(false);
                                restoring = true;
                                break;
                            case BackupKind.Differential:
                                await ExecuteAsync(connection, Source(SqlStatements.RestoreChainDifferential, fromUrl), database, path, null, cancellationToken).ConfigureAwait(false);
                                break;
                            case BackupKind.Log:
                                await ExecuteAsync(connection, Source(SqlStatements.RestoreChainLog(stopAt is not null), fromUrl), database, path, stopAt, cancellationToken).ConfigureAwait(false);
                                break;
                            default:
                                throw new RestoreException(RestoreFailures.ChainInvalid, "A chain restore has exactly one full backup, at its start.");
                        }
                    }
                    finally
                    {
                        if (!fromUrl)
                        {
                            await ShareStaging.RemoveAsync(_shares, request.Staging, step.Path).ConfigureAwait(false);
                        }
                    }

                    progress?.Report(new EngineRestoreProgress(current, 100));
                }

                if (!request.LeaveRestoring)
                {
                    await ExecuteAsync(connection, SqlStatements.RecoverDatabase, database, null, null, cancellationToken).ConfigureAwait(false);
                }
            }
            catch (Exception ex) when (ex is not RestoreException)
            {
                var condition = replace ? await ConditionAfterReplaceFailureAsync(database, restoring, request.Server).ConfigureAwait(false) : (RestoreTargetCondition?)null;
                if (cancellationToken.IsCancellationRequested)
                {
                    throw new OperationCanceledException(
                        "The restore was cancelled.",
                        new RestoreException(RestoreFailures.Cancelled, "The restore was cancelled.", ex) { Condition = condition },
                        cancellationToken);
                }

                var code = ex switch
                {
                    SqlException sql when SqlErrors.IsPermissionError(SqlErrors.Describe(sql)) => RestoreCodes.PermissionMissing,
                    EngineOperationException { InnerException: Laganor.Core.Staging.StagingShareException share } => share.Code,
                    _ => RestoreFailures.RestoreFailed,
                };
                throw new RestoreException(code, $"Restoring step {current} of {request.Steps.Count} into '{database}' failed: {ex.Message}", ex)
                {
                    Condition = condition,
                };
            }
            finally
            {
                connection.InfoMessage -= onInfo;
                if (request.Steps.FirstOrDefault(s => s.Remote is null) is { } local)
                {
                    await ShareStaging.RemoveRunFolderAsync(_shares, request.Staging, local.Path).ConfigureAwait(false);
                }

                foreach (var name in credentials)
                {
                    await SqlServerBackupService.DropCredentialAsync(connection, name, CancellationToken.None).ConfigureAwait(false);
                }
            }
        }
    }

    private static string Source(string statement, bool fromUrl) => fromUrl ? SqlStatements.FromUrl(statement) : statement;

    public async Task<ConsistencyCheckResult> CheckAsync(ServerProfile server, string database, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(server);
        SqlStatements.ValidateIdentifier(database, nameof(database));
        var connection = await _connections.OpenAsync(server, cancellationToken: cancellationToken).ConfigureAwait(false);
        await using (connection.ConfigureAwait(false))
        {
            var command = new SqlCommand(SqlStatements.CheckDatabase, connection) { CommandTimeout = SqlServerBackupService.UnlimitedTimeout };
            await using (command.ConfigureAwait(false))
            {
                command.Parameters.Add(SqlServerBackupService.DatabaseParameter(database));
                try
                {
                    await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                    return new ConsistencyCheckResult(true, 0);
                }
                catch (SqlException ex) when (!cancellationToken.IsCancellationRequested && IsConsistencyFinding(ex))
                {
                    var errors = SqlErrors.Describe(ex);
                    LogCheckFailed(database, errors.Count);
                    return new ConsistencyCheckResult(false, errors.Count, string.Join(" | ", errors.Take(10).Select(e => e.Message)));
                }
                catch (SqlException ex) when (!cancellationToken.IsCancellationRequested && SqlErrors.Contains(ex, SqlErrors.CheckNotPermitted))
                {
                    return ConsistencyCheckResult.NotRun(RestoreCodes.CheckNotPermitted, ex.Message);
                }
            }
        }
    }

    public async Task DropAsync(ServerProfile server, string database, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(server);
        SqlStatements.ValidateIdentifier(database, nameof(database));
        var connection = await _connections.OpenAsync(server, cancellationToken: cancellationToken).ConfigureAwait(false);
        await using (connection.ConfigureAwait(false))
        {
            var state = await StateAsync(connection, database, cancellationToken).ConfigureAwait(false);
            if (state is null)
            {
                return;
            }

            try
            {
                if (string.Equals(state, OnlineState, StringComparison.OrdinalIgnoreCase))
                {
                    await ExecuteAsync(connection, SqlStatements.SetSingleUser, database, null, null, cancellationToken).ConfigureAwait(false);
                }

                await ExecuteAsync(connection, SqlStatements.DropDatabase, database, null, null, cancellationToken).ConfigureAwait(false);
            }
            catch (SqlException ex) when (!cancellationToken.IsCancellationRequested && SqlErrors.IsRemovalRefused(SqlErrors.Describe(ex)))
            {
                throw new EngineOperationException(RestoreCodes.RemovalNotPermitted, $"The sign-in may not remove the database '{database}': {ex.Message}", ex);
            }

            LogDropped(server.DisplayName, database);
        }
    }

    public async Task<bool> ExistsAsync(ServerProfile server, string database, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(server);
        var connection = await _connections.OpenAsync(server, cancellationToken: cancellationToken).ConfigureAwait(false);
        await using (connection.ConfigureAwait(false))
        {
            return await StateAsync(connection, database, cancellationToken).ConfigureAwait(false) is not null;
        }
    }

    public static IReadOnlyList<SqlServerFileRecord> FilesFrom(IReadOnlyDictionary<string, string> metadata)
    {
        ArgumentNullException.ThrowIfNull(metadata);
        if (!metadata.TryGetValue(SqlServerChainMetadata.Files, out var json) || string.IsNullOrWhiteSpace(json))
        {
            return [];
        }

        try
        {
            return JsonSerializer.Deserialize<List<SqlServerFileRecord>>(json, FileJson) ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    public static string FilesToJson(IReadOnlyList<SqlServerFileRecord> files) => JsonSerializer.Serialize(files, FileJson);

    internal static readonly JsonSerializerOptions FileJson = new(JsonSerializerDefaults.Web);

    internal static IReadOnlyList<FileRelocation> PlanFiles(
        EngineRestoreRequest request,
        IReadOnlyList<BackupFileEntry> files,
        IReadOnlyList<SqlServerFileRecord> original,
        IReadOnlyList<SqlServerFileRecord> existing,
        string defaultData,
        string defaultLog)
    {
        if (request.Placement == RestoreFilePlacement.Original && request.Mode == RestoreMode.Replace && existing.Count > 0)
        {
            var byLogical = existing.ToDictionary(f => f.Logical, StringComparer.OrdinalIgnoreCase);
            var fallback = RestoreFilePlanner.Plan(request.Database, files, defaultData, defaultLog);
            return [.. files.Select((f, i) => byLogical.TryGetValue(f.LogicalName, out var match) ? new FileRelocation(f.LogicalName, match.Physical) : fallback[i])];
        }

        var (data, log) = request.Placement switch
        {
            RestoreFilePlacement.Chosen when !string.IsNullOrWhiteSpace(request.DataFolder)
                => (request.DataFolder!, string.IsNullOrWhiteSpace(request.LogFolder) ? request.DataFolder! : request.LogFolder!),
            RestoreFilePlacement.Original when original.Count > 0 => OriginalFolders(original) ?? (defaultData, defaultLog),
            _ => (defaultData, defaultLog),
        };
        return RestoreFilePlanner.Plan(request.Database, files, data, log);
    }

    private static (string Data, string Log)? OriginalFolders(IReadOnlyList<SqlServerFileRecord> files)
    {
        var data = files.FirstOrDefault(f => !string.Equals(f.Type, "LOG", StringComparison.OrdinalIgnoreCase));
        var log = files.FirstOrDefault(f => string.Equals(f.Type, "LOG", StringComparison.OrdinalIgnoreCase));
        if (data is null)
        {
            return null;
        }

        var dataFolder = FolderOf(data.Physical);
        return (dataFolder, log is null ? dataFolder : FolderOf(log.Physical));
    }

    private static string FolderOf(string path)
    {
        var cut = path.LastIndexOfAny(['\\', '/']);
        return cut >= 0 ? path[..(cut + 1)] : path;
    }

    private static bool FolderOnVolume(string folder, string mountPoint)
    {
        if (string.IsNullOrEmpty(folder) || string.IsNullOrEmpty(mountPoint))
        {
            return false;
        }

        var windows = mountPoint.Contains('\\', StringComparison.Ordinal) || (mountPoint.Length >= 2 && mountPoint[1] == ':');
        return folder.StartsWith(mountPoint, windows ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
    }

    private static async Task RestoreFullAsync(
        SqlConnection connection,
        EngineRestoreRequest request,
        ChainRestoreStep step,
        string path,
        IReadOnlyList<SqlServerFileRecord> existing,
        bool replace,
        bool fromUrl,
        CancellationToken cancellationToken)
    {
        var (dataDirectory, logDirectory) = await SqlServerBackupService.ReadDefaultDirectoriesAsync(connection, cancellationToken).ConfigureAwait(false);
        var files = await SqlServerBackupService.ReadFileListAsync(connection, path, SqlServerBackupService.UnlimitedTimeout, cancellationToken, fromUrl).ConfigureAwait(false);
        var relocations = PlanFiles(request, files, FilesFrom(step.Artifact.Metadata), existing, dataDirectory, logDirectory);
        var command = new SqlCommand(Source(SqlStatements.RestoreFull(relocations.Count, replace), fromUrl), connection) { CommandTimeout = SqlServerBackupService.UnlimitedTimeout };
        await using (command.ConfigureAwait(false))
        {
            command.Parameters.Add(SqlServerBackupService.DatabaseParameter(request.Database));
            command.Parameters.Add(SqlServerBackupService.PathParameter(path));
            for (var i = 0; i < relocations.Count; i++)
            {
                command.Parameters.Add(new SqlParameter(SqlStatements.LogicalNameParameter(i), SqlDbType.NVarChar, SqlStatements.MaxIdentifierLength) { Value = relocations[i].LogicalName });
                command.Parameters.Add(new SqlParameter(SqlStatements.PhysicalPathParameter(i), SqlDbType.NVarChar, PathParameterLength) { Value = relocations[i].PhysicalPath });
            }

            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task<RestoreTargetCondition> ConditionAfterReplaceFailureAsync(string database, bool restoring, ServerProfile server)
    {
        try
        {
            var connection = await _connections.OpenAsync(server, cancellationToken: CancellationToken.None).ConfigureAwait(false);
            await using (connection.ConfigureAwait(false))
            {
                var state = await StateAsync(connection, database, CancellationToken.None).ConfigureAwait(false);
                if (state is null)
                {
                    return RestoreTargetCondition.ExistingRemoved;
                }

                if (string.Equals(state, RestoringState, StringComparison.OrdinalIgnoreCase))
                {
                    return RestoreTargetCondition.ExistingRestoring;
                }

                if (!restoring && string.Equals(state, OnlineState, StringComparison.OrdinalIgnoreCase))
                {
                    await ExecuteAsync(connection, SqlStatements.SetMultiUser, database, null, null, CancellationToken.None).ConfigureAwait(false);
                    return RestoreTargetCondition.ExistingUnchanged;
                }

                return RestoreTargetCondition.ExistingUnknown;
            }
        }
        catch (Exception ex) when (ex is SqlException or InvalidOperationException)
        {
            LogStateUnknown(ex, database);
            return RestoreTargetCondition.ExistingUnknown;
        }
    }

    private static bool IsConsistencyFinding(SqlException exception)
        => exception.Errors.Cast<SqlError>().Any(e => e.Number is 8989 or 8928 or 8939 or 8976 or 8978 or 8906 or 8909 or 2533 or 2534 or 8946 or 8998);

    private static async Task<string?> StateAsync(SqlConnection connection, string database, CancellationToken cancellationToken)
    {
        var command = new SqlCommand(SqlStatements.DatabaseState, connection);
        await using (command.ConfigureAwait(false))
        {
            command.Parameters.Add(SqlServerBackupService.DatabaseParameter(database));
            return await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) as string;
        }
    }

    internal static async Task<IReadOnlyList<SqlServerFileRecord>> ReadFilesAsync(SqlConnection connection, string database, CancellationToken cancellationToken)
    {
        var files = new List<SqlServerFileRecord>();
        var command = new SqlCommand(SqlStatements.DatabaseFiles, connection);
        await using (command.ConfigureAwait(false))
        {
            command.Parameters.Add(SqlServerBackupService.DatabaseParameter(database));
            var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            await using (reader.ConfigureAwait(false))
            {
                while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    files.Add(new SqlServerFileRecord(reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetInt64(3)));
                }
            }
        }

        return files;
    }

    private static async Task<(string Data, string Log)?> OriginalFoldersAsync(SqlConnection connection, string database, CancellationToken cancellationToken)
    {
        var files = await ReadFilesAsync(connection, database, cancellationToken).ConfigureAwait(false);
        return files.Count == 0 ? null : OriginalFolders(files);
    }

    private async Task<int?> TryCountSessionsAsync(SqlConnection connection, string database, CancellationToken cancellationToken)
    {
        try
        {
            var command = new SqlCommand(SqlStatements.OtherSessions, connection);
            await using (command.ConfigureAwait(false))
            {
                command.Parameters.Add(SqlServerBackupService.DatabaseParameter(database));
                return Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false), CultureInfo.InvariantCulture);
            }
        }
        catch (Exception ex) when (ex is SqlException or System.Data.SqlTypes.SqlNullValueException or InvalidCastException)
        {
            LogNotReadable(ex is SqlException sql ? sql.Number : 0, "sessions");
            return null;
        }
    }

    private async Task<bool?> TryFolderExistsAsync(SqlConnection connection, string folder, CancellationToken cancellationToken)
    {
        try
        {
            var command = new SqlCommand(SqlStatements.FolderExists, connection);
            await using (command.ConfigureAwait(false))
            {
                command.Parameters.Add(SqlServerBackupService.PathParameter(folder));
                return Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false), CultureInfo.InvariantCulture) == 1;
            }
        }
        catch (Exception ex) when (ex is SqlException or System.Data.SqlTypes.SqlNullValueException or InvalidCastException)
        {
            LogNotReadable(ex is SqlException sql ? sql.Number : 0, "folder");
            return null;
        }
    }

    private sealed record Volume(string MountPoint, long AvailableBytes);

    private async Task<IReadOnlyList<Volume>> TryReadVolumesAsync(SqlConnection connection, CancellationToken cancellationToken)
    {
        var volumes = new List<Volume>();
        try
        {
            var command = new SqlCommand(SqlStatements.Volumes, connection);
            await using (command.ConfigureAwait(false))
            {
                var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                await using (reader.ConfigureAwait(false))
                {
                    while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                    {
                        if (!reader.IsDBNull(0) && !reader.IsDBNull(1))
                        {
                            var place = reader.GetString(0);
                            volumes.Add(new Volume(place.EndsWith('/') || place.EndsWith('\\') ? place : FolderOf(place), reader.GetInt64(1)));
                        }
                    }
                }
            }
        }
        catch (Exception ex) when (ex is SqlException or System.Data.SqlTypes.SqlNullValueException or InvalidCastException)
        {
            LogNotReadable(ex is SqlException sql ? sql.Number : 0, "volumes");
        }

        return volumes;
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

    [LoggerMessage(Level = LogLevel.Information, Message = "Restoring the {Kind} backup (step {Step} of {Steps}) into {Database} on {Server}.")]
    private partial void LogRestoreStep(string server, string database, BackupKind kind, int step, int steps);

    [LoggerMessage(Level = LogLevel.Warning, Message = "DBCC CHECKDB of {Database} reported {Errors} error(s).")]
    private partial void LogCheckFailed(string database, int errors);

    [LoggerMessage(Level = LogLevel.Information, Message = "Dropped database {Database} on {Server}.")]
    private partial void LogDropped(string server, string database);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The state of {Database} after the failed replace could not be read.")]
    private partial void LogStateUnknown(Exception exception, string database);

    [LoggerMessage(Level = LogLevel.Information, Message = "SQL Server did not answer the {What} query (error {Number}); the value is shown as not known.")]
    private partial void LogNotReadable(int number, string what);
}

public static class SqlServerRestoreCodes
{
    public const string NameReserved = "sqlserver.restore-name-reserved";
    public const string CreatePermissionMissing = "sqlserver.restore-create-permission-missing";
    public const string ReplacePermissionMissing = "sqlserver.restore-replace-permission-missing";

    public static IReadOnlyList<string> All { get; } = [NameReserved, CreatePermissionMissing, ReplacePermissionMissing];
}
