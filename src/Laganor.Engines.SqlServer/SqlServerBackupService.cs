using System.Globalization;
using System.Data;
using System.Runtime.ExceptionServices;
using Laganor.Core.Configuration;
using Laganor.Core.Engines;
using Laganor.Core.Restore;
using Laganor.Core.Staging;
using Laganor.Core.Storage;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;

namespace Laganor.Engines.SqlServer;

public sealed partial class SqlServerBackupService : ISqlServerBackup
{
    public const int ProbeTimeoutSeconds = 300;
    public const int UnlimitedTimeout = 0;
    private const int PathParameterLength = 4000;

    private static readonly TimeSpan _interruptedCheckLimit = TimeSpan.FromSeconds(30);

    private readonly SqlConnectionFactory _connections;
    private readonly ILogger<SqlServerBackupService> _logger;
    private readonly StagingShares? _shares;

    public SqlServerBackupService(SqlConnectionFactory connections, ILogger<SqlServerBackupService> logger, StagingShares? shares = null)
    {
        _connections = connections;
        _logger = logger;
        _shares = shares;
    }

    public async Task<BackupArtifact> BackupAsync(
        BackupRequest request,
        IProgress<int>? percent = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Method is not { Unit: BackupUnit.Database, Kind: BackupKind.Full or BackupKind.Differential or BackupKind.Log })
        {
            throw new EngineOperationException(
                EngineErrorCodes.CapabilityNotSupported,
                $"SQL Server backups support full, differential and log database backups, not {request.Method.Kind} of {request.Method.Unit}.");
        }

        var server = request.Server;
        var database = request.Database;
        SqlStatements.ValidateIdentifier(database, nameof(request));

        var settings = SqlServerSettings.From(server);
        var kind = request.Method.Kind;
        var copyOnly = kind == BackupKind.Full && (request.CopyOnly ?? settings.CopyOnly);
        if (request.Direct is { } direct)
        {
            return await BackupToUrlAsync(request, direct, settings, copyOnly, cancellationToken).ConfigureAwait(false);
        }

        var agentPath = request.AgentPath;
        var sqlServerPath = request.Staging.ServerPath(request.FileName);
        var share = request.Staging.Share;
        TryCreateDirectory(request.Staging.AgentDirectory);
        await ShareStaging.EnsureFolderAsync(_shares, request.Staging, cancellationToken).ConfigureAwait(false);
        Func<bool, string> statement = kind switch
        {
            BackupKind.Differential => compress => SqlStatements.BackupDifferential(settings.Checksum, compress),
            BackupKind.Log => compress => SqlStatements.BackupLog(settings.Checksum, compress),
            _ => compress => SqlStatements.BackupDatabase(copyOnly, settings.Checksum, compress),
        };

        IReadOnlyDictionary<string, string> metadata = new Dictionary<string, string>(StringComparer.Ordinal);
        Exception? interrupted = null;
        var connectionLost = false;
        var afterwards = kind == BackupKind.Log ? CancellationToken.None : cancellationToken;
        var compressed = request.Compression;
        var connection = await _connections.OpenAsync(server, cancellationToken: cancellationToken).ConfigureAwait(false);
        await using (connection.ConfigureAwait(false))
        {
            if (kind == BackupKind.Full && !copyOnly && !await IsPrimaryReplicaAsync(connection, database, cancellationToken).ConfigureAwait(false))
            {
                copyOnly = true;
            }

            var onInfo = PercentHandler(percent);
            connection.InfoMessage += onInfo;
            try
            {
                LogBackupStarting(server.DisplayName, database, sqlServerPath);
                try
                {
                    await ExecuteAsync(connection, statement(compressed), database, sqlServerPath, settings.CommandTimeoutSeconds, cancellationToken)
                        .ConfigureAwait(false);
                }
                catch (SqlException ex) when (compressed && SqlErrors.Contains(ex, SqlErrors.CompressionNotSupported))
                {
                    LogCompressionUnsupported(server.DisplayName, database);
                    compressed = false;
                    await ExecuteAsync(connection, statement(false), database, sqlServerPath, settings.CommandTimeoutSeconds, cancellationToken)
                        .ConfigureAwait(false);
                }
            }
            catch (Exception ex) when (kind == BackupKind.Log && MayHaveFinished(connection, ex, cancellationToken))
            {
                (interrupted, connectionLost) = (ex, IsLost(connection, ex));
            }
            catch (Exception ex) when (cancellationToken.IsCancellationRequested && ex is not OperationCanceledException)
            {
                TryDeleteFile(agentPath);
                await ShareStaging.RemoveAsync(_shares, request.Staging, agentPath).ConfigureAwait(false);
                throw new OperationCanceledException("The backup was cancelled.", ex, cancellationToken);
            }
            catch
            {
                TryDeleteFile(agentPath);
                await ShareStaging.RemoveAsync(_shares, request.Staging, agentPath).ConfigureAwait(false);
                throw;
            }
            finally
            {
                connection.InfoMessage -= onInfo;
            }

            if (interrupted is null)
            {
                metadata = await ReadBackupSetAsync(connection, database, sqlServerPath, settings.CommandTimeoutSeconds, afterwards).ConfigureAwait(false);
                metadata = await WithFilesAsync(connection, database, metadata, afterwards).ConfigureAwait(false);
            }
        }

        BackupArtifact Taken(bool onServer) => new(agentPath)
        {
            Metadata = metadata,
            CopyOnly = metadata.TryGetValue(SqlServerChainMetadata.CopyOnly, out var flag) ? flag == "true" : copyOnly,
            Compressed = compressed,
            OnServer = onServer,
        };

        if (interrupted is not null)
        {
            metadata = await ResolveInterruptedAsync(request, Taken(onServer: true), sqlServerPath, location: null, interrupted, connectionLost, cancellationToken).ConfigureAwait(false);
        }

        if (kind == BackupKind.Log)
        {
            await ReportTakenAsync(request, Taken(onServer: true)).ConfigureAwait(false);
        }

        if (share is not null)
        {
            try
            {
                await ShareStaging.FetchAsync(_shares, request.Staging, request.FileName, agentPath, request.BytesWritten, afterwards).ConfigureAwait(false);
            }
            catch (Exception ex) when (kind == BackupKind.Log)
            {
                TryDeleteFile(agentPath);
                LogLogLeftOnShare(ex, server.DisplayName, database, sqlServerPath);
                throw;
            }
            catch
            {
                TryDeleteFile(agentPath);
                await ShareStaging.RemoveAsync(_shares, request.Staging, agentPath).ConfigureAwait(false);
                throw;
            }
        }

        if (!File.Exists(agentPath))
        {
            throw new EngineOperationException(
                EngineErrorCodes.StagingFileNotVisible,
                $"SQL Server wrote the backup to '{sqlServerPath}', but the agent cannot see it at '{agentPath}'. "
                + "The staging directory and its server-side path must point to the same folder.");
        }

        if (kind != BackupKind.Full && !metadata.ContainsKey(SqlServerChainMetadata.LastLsn))
        {
            if (kind != BackupKind.Log)
            {
                TryDeleteFile(agentPath);
                await ShareStaging.RemoveAsync(_shares, request.Staging, agentPath).ConfigureAwait(false);
            }

            throw new EngineOperationException(
                SqlServerChainCodes.MetadataUnavailable,
                $"SQL Server took the {kind} backup of '{database}', but its log sequence numbers could not be read from msdb or the backup header.");
        }

        return Taken(onServer: false);
    }

    public async Task<BackupArtifact?> CollectAsync(BackupRequest request, BackupArtifact? known, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var server = request.Server;
        var database = request.Database;
        SqlStatements.ValidateIdentifier(database, nameof(request));
        var settings = SqlServerSettings.From(server);
        var agentPath = request.AgentPath;
        var direct = request.Direct;
        var path = direct is null ? request.Staging.ServerPath(request.FileName) : S3Url(direct.Location, direct.Key);
        var metadata = known?.Metadata ?? new Dictionary<string, string>(StringComparer.Ordinal);
        var connection = await _connections.OpenAsync(server, cancellationToken: cancellationToken).ConfigureAwait(false);
        await using (connection.ConfigureAwait(false))
        {
            var credential = direct is null ? null : CredentialNameFor(direct.Location, path);
            if (credential is not null)
            {
                await CreateCredentialAsync(connection, direct!.Location, credential, cancellationToken).ConfigureAwait(false);
            }

            try
            {
                if (!metadata.ContainsKey(SqlServerChainMetadata.LastLsn))
                {
                    var (outcome, found) = await InspectLogAsync(connection, database, path, settings.CommandTimeoutSeconds, cancellationToken).ConfigureAwait(false);
                    if (outcome == LogOutcome.Absent && known is null or { Unconfirmed: true })
                    {
                        LogInterruptedAbsent(server.DisplayName, database, path);
                        if (direct is null)
                        {
                            TryDeleteFile(agentPath);
                            await ShareStaging.RemoveAsync(_shares, request.Staging, agentPath).ConfigureAwait(false);
                        }

                        return null;
                    }

                    metadata = outcome == LogOutcome.Taken
                        ? found
                        : throw new EngineOperationException(
                            SqlServerChainCodes.MetadataUnavailable,
                            $"The log sequence numbers of the log backup of '{database}' at '{path}' cannot be read from msdb or the backup header yet.");
                }

                if (direct is { Verify: true })
                {
                    await VerifyUrlAsync(connection, path, settings.CommandTimeoutSeconds, cancellationToken).ConfigureAwait(false);
                }
            }
            finally
            {
                if (credential is not null)
                {
                    await DropCredentialAsync(connection, credential, CancellationToken.None).ConfigureAwait(false);
                }
            }
        }

        if (direct is null)
        {
            if (request.Staging.Share is not null)
            {
                await ShareStaging.FetchAsync(_shares, request.Staging, request.FileName, agentPath, request.BytesWritten, cancellationToken).ConfigureAwait(false);
            }

            if (!File.Exists(agentPath))
            {
                throw new EngineOperationException(
                    EngineErrorCodes.StagingFileNotVisible,
                    $"SQL Server wrote the backup to '{path}', but the agent cannot see it at '{agentPath}'. "
                    + "The staging directory and its server-side path must point to the same folder.");
            }
        }

        LogInterruptedCollected(server.DisplayName, database, path);
        return new BackupArtifact(direct is null ? agentPath : "")
        {
            Metadata = metadata,
            CopyOnly = metadata.TryGetValue(SqlServerChainMetadata.CopyOnly, out var flag) ? flag == "true" : known?.CopyOnly,
            Compressed = known?.Compressed ?? request.Compression,
            StoredKey = direct?.Key,
        };
    }

    private static bool IsLost(SqlConnection connection, Exception exception)
        => connection.State != ConnectionState.Open || SqlErrors.EndsConnection(exception);

    private static bool MayHaveFinished(SqlConnection connection, Exception exception, CancellationToken cancellationToken)
        => cancellationToken.IsCancellationRequested
           || IsLost(connection, exception)
           || exception is not SqlException sql
           || SqlErrors.Contains(sql, SqlErrors.Timeout);

    private async Task<IReadOnlyDictionary<string, string>> ResolveInterruptedAsync(
        BackupRequest request,
        BackupArtifact artifact,
        string path,
        ObjectStoreLocation? location,
        Exception interrupted,
        bool connectionLost,
        CancellationToken cancellationToken)
    {
        var server = request.Server;
        var database = request.Database;
        var outcome = LogOutcome.Unknown;
        IReadOnlyDictionary<string, string> metadata = artifact.Metadata;
        try
        {
            using var limit = new CancellationTokenSource(_interruptedCheckLimit);
            var connection = await _connections.OpenAsync(server, cancellationToken: limit.Token).ConfigureAwait(false);
            await using (connection.ConfigureAwait(false))
            {
                var credential = location is null ? null : CredentialNameFor(location, path);
                if (credential is not null)
                {
                    await CreateCredentialAsync(connection, location!, credential, limit.Token).ConfigureAwait(false);
                }

                try
                {
                    (outcome, metadata) = await InspectLogAsync(connection, database, path, (int)_interruptedCheckLimit.TotalSeconds, limit.Token).ConfigureAwait(false);
                }
                finally
                {
                    if (credential is not null)
                    {
                        await DropCredentialAsync(connection, credential, CancellationToken.None).ConfigureAwait(false);
                    }
                }
            }
        }
        catch (Exception ex) when (ex is SqlException or OperationCanceledException or InvalidOperationException)
        {
            outcome = LogOutcome.Unknown;
            LogInterruptedUnknown(ex, server.DisplayName, database, path);
        }

        if (outcome == LogOutcome.Taken)
        {
            LogInterruptedTaken(interrupted, server.DisplayName, database, path);
            if (!cancellationToken.IsCancellationRequested)
            {
                return metadata;
            }

            await ReportTakenAsync(request, artifact with { Metadata = metadata }).ConfigureAwait(false);
        }
        else if (outcome == LogOutcome.Absent && !connectionLost)
        {
            if (location is null)
            {
                TryDeleteFile(request.AgentPath);
                await ShareStaging.RemoveAsync(_shares, request.Staging, request.AgentPath).ConfigureAwait(false);
            }
        }
        else
        {
            await ReportTakenAsync(request, artifact with { Metadata = new Dictionary<string, string>(StringComparer.Ordinal), Unconfirmed = true }).ConfigureAwait(false);
        }

        if (cancellationToken.IsCancellationRequested)
        {
            throw new OperationCanceledException("The backup was cancelled.", interrupted, cancellationToken);
        }

        ExceptionDispatchInfo.Throw(interrupted);
        return metadata;
    }

    private async Task ReportTakenAsync(BackupRequest request, BackupArtifact artifact)
    {
        if (request.Taken is not { } taken)
        {
            return;
        }

        try
        {
            await taken(artifact).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            LogTakenNotRecorded(ex, request.Server.DisplayName, request.Database);
        }
    }

    private async Task<(LogOutcome Outcome, IReadOnlyDictionary<string, string> Metadata)> InspectLogAsync(
        SqlConnection connection,
        string database,
        string path,
        int timeoutSeconds,
        CancellationToken cancellationToken)
    {
        if (await IsLogBackupRunningAsync(connection, database, cancellationToken).ConfigureAwait(false))
        {
            return (LogOutcome.Unknown, new Dictionary<string, string>(StringComparer.Ordinal));
        }

        var (readable, metadata) = await ReadHistoryAsync(connection, database, path, timeoutSeconds, cancellationToken).ConfigureAwait(false);
        metadata ??= await ReadHeaderAsync(connection, database, path, timeoutSeconds, cancellationToken).ConfigureAwait(false);
        if (metadata is not null && metadata.ContainsKey(SqlServerChainMetadata.LastLsn))
        {
            return (LogOutcome.Taken, await WithFilesAsync(connection, database, metadata, cancellationToken).ConfigureAwait(false));
        }

        return (readable && metadata is null ? LogOutcome.Absent : LogOutcome.Unknown, new Dictionary<string, string>(StringComparer.Ordinal));
    }

    private static async Task<bool> IsLogBackupRunningAsync(SqlConnection connection, string database, CancellationToken cancellationToken)
    {
        try
        {
            var command = new SqlCommand(SqlStatements.RunningLogBackups, connection);
            await using (command.ConfigureAwait(false))
            {
                command.Parameters.Add(DatabaseParameter(database));
                return await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is int count && count > 0;
            }
        }
        catch (SqlException) when (!cancellationToken.IsCancellationRequested && connection.State == ConnectionState.Open)
        {
            return false;
        }
    }

    private static async Task VerifyUrlAsync(SqlConnection connection, string url, int timeoutSeconds, CancellationToken cancellationToken)
    {
        try
        {
            await ExecuteAsync(connection, SqlStatements.VerifyUrlWithChecksum, null, url, timeoutSeconds, cancellationToken).ConfigureAwait(false);
        }
        catch (SqlException ex) when (SqlErrors.Contains(ex, SqlErrors.BackupHasNoChecksum))
        {
            await ExecuteAsync(connection, SqlStatements.VerifyUrlWithoutChecksum, null, url, timeoutSeconds, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task<IReadOnlyDictionary<string, string>> ReadBackupSetAsync(
        SqlConnection connection,
        string database,
        string sqlServerPath,
        int timeoutSeconds,
        CancellationToken cancellationToken)
        => (await ReadHistoryAsync(connection, database, sqlServerPath, timeoutSeconds, cancellationToken).ConfigureAwait(false)).Metadata
           ?? await ReadHeaderAsync(connection, database, sqlServerPath, timeoutSeconds, cancellationToken).ConfigureAwait(false)
           ?? new Dictionary<string, string>(StringComparer.Ordinal);

    private async Task<(bool Readable, IReadOnlyDictionary<string, string>? Metadata)> ReadHistoryAsync(
        SqlConnection connection,
        string database,
        string sqlServerPath,
        int timeoutSeconds,
        CancellationToken cancellationToken)
    {
        try
        {
            var command = new SqlCommand(SqlStatements.BackupSetByPath, connection) { CommandTimeout = timeoutSeconds };
            await using (command.ConfigureAwait(false))
            {
                command.Parameters.Add(DatabaseParameter(database));
                command.Parameters.Add(PathParameter(sqlServerPath));
                var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                await using (reader.ConfigureAwait(false))
                {
                    if (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                    {
                        return (true, SqlServerChain.Metadata(
                            Text(reader, 0),
                            Text(reader, 1),
                            Text(reader, 2),
                            Text(reader, 3),
                            Text(reader, 4),
                            Text(reader, 5),
                            Text(reader, 6),
                            Text(reader, 7),
                            !reader.IsDBNull(8) && reader.GetInt32(8) == 1,
                            Text(reader, 9)));
                    }

                    return (true, null);
                }
            }
        }
        catch (SqlException ex)
        {
            LogBackupSetUnreadable(database, ex.Number);
            return (false, null);
        }
    }

    private async Task<IReadOnlyDictionary<string, string>?> ReadHeaderAsync(
        SqlConnection connection,
        string database,
        string sqlServerPath,
        int timeoutSeconds,
        CancellationToken cancellationToken)
    {
        try
        {
            var statement = sqlServerPath.StartsWith("s3:", StringComparison.OrdinalIgnoreCase) ? SqlStatements.HeaderOnlyUrl : SqlStatements.HeaderOnly;
            var command = new SqlCommand(statement, connection) { CommandTimeout = timeoutSeconds };
            await using (command.ConfigureAwait(false))
            {
                command.Parameters.Add(PathParameter(sqlServerPath));
                var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                await using (reader.ConfigureAwait(false))
                {
                    if (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                    {
                        return SqlServerChain.Metadata(
                            Column(reader, "FirstLSN"),
                            Column(reader, "LastLSN"),
                            Column(reader, "CheckpointLSN"),
                            Column(reader, "DatabaseBackupLSN"),
                            Column(reader, "DifferentialBaseLSN"),
                            Column(reader, "DifferentialBaseGUID"),
                            Column(reader, "BackupSetGUID"),
                            Column(reader, "RecoveryModel"),
                            Column(reader, "IsCopyOnly") is "1" or "True",
                            HeaderType(Column(reader, "BackupType")));
                    }
                }
            }
        }
        catch (SqlException ex)
        {
            LogBackupSetUnreadable(database, ex.Number);
        }

        return null;
    }

    private async Task<IReadOnlyDictionary<string, string>> WithFilesAsync(
        SqlConnection connection,
        string database,
        IReadOnlyDictionary<string, string> metadata,
        CancellationToken cancellationToken)
    {
        try
        {
            var files = await SqlServerRestore.ReadFilesAsync(connection, database, cancellationToken).ConfigureAwait(false);
            if (files.Count == 0)
            {
                return metadata;
            }

            var result = new Dictionary<string, string>(metadata, StringComparer.Ordinal)
            {
                [SqlServerChainMetadata.Files] = SqlServerRestore.FilesToJson(files),
            };
            return result;
        }
        catch (SqlException ex)
        {
            LogBackupSetUnreadable(database, ex.Number);
            return metadata;
        }
    }

    private static string? Text(SqlDataReader reader, int ordinal)
        => reader.IsDBNull(ordinal) ? null : Convert.ToString(reader.GetValue(ordinal), System.Globalization.CultureInfo.InvariantCulture);

    private static string? Column(SqlDataReader reader, string name)
    {
        for (var i = 0; i < reader.FieldCount; i++)
        {
            if (string.Equals(reader.GetName(i), name, StringComparison.OrdinalIgnoreCase))
            {
                return Text(reader, i);
            }
        }

        return null;
    }

    private static string? HeaderType(string? backupType) => backupType switch
    {
        "1" => "D",
        "2" => "L",
        "5" => "I",
        _ => backupType,
    };

    public async Task<bool> ProbeBackupAsync(
        ServerProfile server,
        StagingPathMap staging,
        string database,
        string agentPath,
        bool compression,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(server);
        ArgumentNullException.ThrowIfNull(staging);
        SqlStatements.ValidateIdentifier(database, nameof(database));

        var sqlServerPath = staging.ToServerPath(agentPath);
        TryCreateDirectory(Path.GetDirectoryName(Path.GetFullPath(agentPath)));

        var connection = await _connections.OpenAsync(server, cancellationToken: cancellationToken).ConfigureAwait(false);
        await using (connection.ConfigureAwait(false))
        {
            try
            {
                await ExecuteAsync(
                    connection, SqlStatements.ProbeBackup(compression), database, sqlServerPath, ProbeTimeoutSeconds, cancellationToken)
                    .ConfigureAwait(false);
                return compression;
            }
            catch (SqlException ex) when (compression && SqlErrors.Contains(ex, SqlErrors.CompressionNotSupported))
            {
                await ExecuteAsync(
                    connection, SqlStatements.ProbeBackup(compression: false), database, sqlServerPath, ProbeTimeoutSeconds, cancellationToken)
                    .ConfigureAwait(false);
                return false;
            }
        }
    }

    public static string S3Url(ObjectStoreLocation location, string key)
    {
        ArgumentNullException.ThrowIfNull(location);
        var path = location.ObjectPath(key);
        return "s3:" + new string('/', 2) + location.Endpoint.Host + ":" + location.Endpoint.Port.ToString(CultureInfo.InvariantCulture)
               + "/" + location.Bucket + "/" + string.Join('/', path.Split('/').Select(Uri.EscapeDataString));
    }

    public static string CredentialNameFor(ObjectStoreLocation location, string url)
    {
        ArgumentNullException.ThrowIfNull(location);
        ArgumentException.ThrowIfNullOrWhiteSpace(url);
        var folder = url[..url.LastIndexOf('/')];
        if (folder.Length <= SqlStatements.CredentialNameMaxLength)
        {
            return folder;
        }

        var bucket = "s3:" + new string('/', 2) + location.Endpoint.Host + ":" + location.Endpoint.Port.ToString(CultureInfo.InvariantCulture) + "/" + location.Bucket;
        return bucket.Length <= SqlStatements.CredentialNameMaxLength
            ? bucket
            : throw new EngineOperationException(SqlServerDirectWriteCodes.UrlTooLong, $"The storage endpoint and bucket name are longer than the {SqlStatements.CredentialNameMaxLength} characters SQL Server accepts for a credential name.");
    }

    public static long MaxUrlBackupBytes(bool compression)
        => (long)SqlStatements.UrlMaxParts * (compression ? SqlStatements.UrlMaxTransferSize : SqlStatements.UrlDefaultTransferSize);

    private async Task<BackupArtifact> BackupToUrlAsync(
        BackupRequest request,
        DirectWriteTarget direct,
        SqlServerSettings settings,
        bool copyOnly,
        CancellationToken cancellationToken)
    {
        var server = request.Server;
        var database = request.Database;
        var kind = request.Method.Kind;
        var url = S3Url(direct.Location, direct.Key);
        if (url.Length > SqlStatements.UrlMaxLength)
        {
            throw new EngineOperationException(
                SqlServerDirectWriteCodes.UrlTooLong,
                $"The backup URL is {url.Length} characters long; SQL Server accepts at most {SqlStatements.UrlMaxLength}. Use a shorter storage prefix or source id.");
        }

        var credential = CredentialNameFor(direct.Location, url);
        var connection = await _connections.OpenAsync(server, cancellationToken: cancellationToken).ConfigureAwait(false);
        await using (connection.ConfigureAwait(false))
        {
            var major = await ScalarIntAsync(connection, SqlStatements.ProductMajorVersion, cancellationToken).ConfigureAwait(false);
            if (major is < 16)
            {
                throw new EngineOperationException(
                    SqlServerDirectWriteCodes.NeedsSqlServer2022,
                    $"Writing backups directly to S3 needs SQL Server 2022 or later; this server is version {major}.");
            }

            if (kind == BackupKind.Full && !copyOnly && !await IsPrimaryReplicaAsync(connection, database, cancellationToken).ConfigureAwait(false))
            {
                copyOnly = true;
            }

            var compressed = request.Compression;
            await CreateCredentialAsync(connection, direct.Location, credential, cancellationToken).ConfigureAwait(false);

            IReadOnlyDictionary<string, string> metadata = new Dictionary<string, string>(StringComparer.Ordinal);
            var afterwards = kind == BackupKind.Log ? CancellationToken.None : cancellationToken;

            BackupArtifact Taken(bool onServer) => new("")
            {
                Metadata = metadata,
                CopyOnly = metadata.TryGetValue(SqlServerChainMetadata.CopyOnly, out var flag) ? flag == "true" : copyOnly,
                Compressed = compressed,
                StoredKey = direct.Key,
                OnServer = onServer,
            };

            Exception? interrupted = null;
            var connectionLost = false;
            try
            {
                LogBackupStarting(server.DisplayName, database, credential);
                try
                {
                    await ExecuteAsync(connection, SqlStatements.BackupToUrl(kind, copyOnly, settings.Checksum, compressed, direct.NativeEncryptionCertificate), database, url, settings.CommandTimeoutSeconds, cancellationToken)
                        .ConfigureAwait(false);
                }
                catch (SqlException ex) when (compressed && SqlErrors.Contains(ex, SqlErrors.CompressionNotSupported))
                {
                    LogCompressionUnsupported(server.DisplayName, database);
                    compressed = false;
                    await ExecuteAsync(connection, SqlStatements.BackupToUrl(kind, copyOnly, settings.Checksum, false, direct.NativeEncryptionCertificate), database, url, settings.CommandTimeoutSeconds, cancellationToken)
                        .ConfigureAwait(false);
                }
            }
            catch (Exception ex) when (kind == BackupKind.Log && MayHaveFinished(connection, ex, cancellationToken))
            {
                (interrupted, connectionLost) = (ex, IsLost(connection, ex));
            }
            catch
            {
                await DropCredentialAsync(connection, credential, CancellationToken.None).ConfigureAwait(false);
                throw;
            }

            if (interrupted is not null)
            {
                if (!connectionLost)
                {
                    await DropCredentialAsync(connection, credential, CancellationToken.None).ConfigureAwait(false);
                }

                metadata = await ResolveInterruptedAsync(request, Taken(onServer: true), url, direct.Location, interrupted, connectionLost, cancellationToken).ConfigureAwait(false);
                await ReportTakenAsync(request, Taken(onServer: true)).ConfigureAwait(false);
                return await CollectAsync(request, Taken(onServer: true), afterwards).ConfigureAwait(false) ?? Taken(onServer: false);
            }

            try
            {
                metadata = await ReadBackupSetAsync(connection, database, url, settings.CommandTimeoutSeconds, afterwards).ConfigureAwait(false);
                metadata = await WithFilesAsync(connection, database, metadata, afterwards).ConfigureAwait(false);
                if (kind == BackupKind.Log)
                {
                    await ReportTakenAsync(request, Taken(onServer: true)).ConfigureAwait(false);
                }

                if (direct.Verify)
                {
                    await VerifyUrlAsync(connection, url, settings.CommandTimeoutSeconds, afterwards).ConfigureAwait(false);
                }
            }
            finally
            {
                await DropCredentialAsync(connection, credential, CancellationToken.None).ConfigureAwait(false);
            }

            if (kind != BackupKind.Full && !metadata.ContainsKey(SqlServerChainMetadata.LastLsn))
            {
                throw new EngineOperationException(
                    SqlServerChainCodes.MetadataUnavailable,
                    $"SQL Server took the {kind} backup of '{database}', but its log sequence numbers could not be read from msdb or the backup header.");
            }

            return Taken(onServer: false);
        }
    }

    internal static async Task CreateCredentialAsync(SqlConnection connection, ObjectStoreLocation location, string name, CancellationToken cancellationToken)
    {
        await DropCredentialAsync(connection, name, cancellationToken).ConfigureAwait(false);
        var create = new SqlCommand(SqlStatements.CreateCredential(name, "S3 Access Key", location.AccessKeyId + ":" + location.SecretAccessKey), connection);
        await using (create.ConfigureAwait(false))
        {
            await create.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    internal static async Task DropCredentialAsync(SqlConnection connection, string name, CancellationToken cancellationToken)
    {
        try
        {
            var command = new SqlCommand(SqlStatements.DropCredentialIfExists, connection);
            await using (command.ConfigureAwait(false))
            {
                command.Parameters.Add(new SqlParameter(SqlStatements.CredentialNameParameter, System.Data.SqlDbType.NVarChar, 128) { Value = name });
                await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }
        }
        catch (SqlException) when (cancellationToken == CancellationToken.None)
        {
        }
    }

    private static async Task<int?> ScalarIntAsync(SqlConnection connection, string sql, CancellationToken cancellationToken)
    {
        var command = new SqlCommand(sql, connection);
        await using (command.ConfigureAwait(false))
        {
            return await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is int value ? value : null;
        }
    }

    public async Task<bool> CertificateExistsAsync(ServerProfile server, string certificate, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(server);
        var connection = await _connections.OpenAsync(server, cancellationToken: cancellationToken).ConfigureAwait(false);
        await using (connection.ConfigureAwait(false))
        {
            var command = new SqlCommand(SqlStatements.CertificateExists, connection);
            await using (command.ConfigureAwait(false))
            {
                command.Parameters.Add(new SqlParameter("@certificate", SqlDbType.NVarChar, 128) { Value = certificate });
                return await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is int count && count > 0;
            }
        }
    }

    public static async Task<bool> IsPrimaryReplicaAsync(SqlConnection connection, string database, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(connection);
        try
        {
            var command = new SqlCommand(SqlStatements.IsPrimaryReplica, connection);
            await using (command.ConfigureAwait(false))
            {
                command.Parameters.Add(new SqlParameter("@database", System.Data.SqlDbType.NVarChar, 128) { Value = database });
                return await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is not int value || value == 1;
            }
        }
        catch (SqlException)
        {
            return true;
        }
    }

    public async Task VerifyAsync(StagedArtifact artifact, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(artifact);
        await ShareStaging.EnsureOnShareAsync(_shares, artifact.Staging, artifact.Path, cancellationToken).ConfigureAwait(false);
        var server = artifact.Server;
        var sqlServerPath = artifact.Staging.ToServerPath(artifact.Path);
        var timeout = SqlServerSettings.From(server).CommandTimeoutSeconds;

        var connection = await _connections.OpenAsync(server, cancellationToken: cancellationToken).ConfigureAwait(false);
        await using (connection.ConfigureAwait(false))
        {
            try
            {
                await ExecuteAsync(
                    connection, SqlStatements.VerifyWithChecksum, null, sqlServerPath, timeout, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (SqlException ex) when (SqlErrors.Contains(ex, SqlErrors.BackupHasNoChecksum))
            {
                await ExecuteAsync(
                    connection, SqlStatements.VerifyWithoutChecksum, null, sqlServerPath, timeout, cancellationToken)
                    .ConfigureAwait(false);
            }
        }
    }

    public Task ReleaseAsync(StagedArtifact artifact, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(artifact);
        return ShareStaging.RemoveAsync(_shares, artifact.Staging, artifact.Path);
    }

    public async Task RestoreAsNewDatabaseAsync(
        StagedArtifact artifact,
        string newDatabaseName,
        IProgress<int>? percent = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(artifact);
        SqlStatements.ValidateIdentifier(newDatabaseName, nameof(newDatabaseName));
        await ShareStaging.EnsureOnShareAsync(_shares, artifact.Staging, artifact.Path, cancellationToken).ConfigureAwait(false);
        try
        {
            await RestoreAsNewCoreAsync(artifact, newDatabaseName, percent, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            await ShareStaging.RemoveAsync(_shares, artifact.Staging, artifact.Path).ConfigureAwait(false);
        }
    }

    private async Task RestoreAsNewCoreAsync(
        StagedArtifact artifact,
        string newDatabaseName,
        IProgress<int>? percent,
        CancellationToken cancellationToken)
    {
        var server = artifact.Server;
        var sqlServerPath = artifact.Staging.ToServerPath(artifact.Path);
        var timeout = SqlServerSettings.From(server).CommandTimeoutSeconds;

        var connection = await _connections.OpenAsync(server, cancellationToken: cancellationToken).ConfigureAwait(false);
        await using (connection.ConfigureAwait(false))
        {
            if (await DatabaseExistsAsync(connection, newDatabaseName, cancellationToken).ConfigureAwait(false))
            {
                throw new RestoreException(
                    RestoreFailures.TargetDatabaseExists,
                    $"Database '{newDatabaseName}' already exists; restores only create new databases.");
            }

            var (dataDirectory, logDirectory) = await ReadDefaultDirectoriesAsync(connection, cancellationToken).ConfigureAwait(false);
            var files = await ReadFileListAsync(connection, sqlServerPath, timeout, cancellationToken)
                .ConfigureAwait(false);
            var relocations = RestoreFilePlanner.Plan(newDatabaseName, files, dataDirectory, logDirectory);

            var command = new SqlCommand(SqlStatements.RestoreDatabase(relocations.Count), connection)
            {
                CommandTimeout = UnlimitedTimeout,
            };
            await using (command.ConfigureAwait(false))
            {
                command.Parameters.Add(DatabaseParameter(newDatabaseName));
                command.Parameters.Add(PathParameter(sqlServerPath));
                for (var i = 0; i < relocations.Count; i++)
                {
                    command.Parameters.Add(new SqlParameter(SqlStatements.LogicalNameParameter(i), SqlDbType.NVarChar, SqlStatements.MaxIdentifierLength)
                    {
                        Value = relocations[i].LogicalName,
                    });
                    command.Parameters.Add(new SqlParameter(SqlStatements.PhysicalPathParameter(i), SqlDbType.NVarChar, PathParameterLength)
                    {
                        Value = relocations[i].PhysicalPath,
                    });
                }

                var onInfo = PercentHandler(percent);
                connection.InfoMessage += onInfo;
                try
                {
                    LogRestoreStarting(server.DisplayName, newDatabaseName, sqlServerPath);
                    await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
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
    }

    internal static async Task ExecuteAsync(
        SqlConnection connection,
        string sql,
        string? database,
        string sqlServerPath,
        int timeoutSeconds,
        CancellationToken cancellationToken)
    {
        var command = new SqlCommand(sql, connection) { CommandTimeout = timeoutSeconds };
        await using (command.ConfigureAwait(false))
        {
            if (database is not null)
            {
                command.Parameters.Add(DatabaseParameter(database));
            }

            command.Parameters.Add(PathParameter(sqlServerPath));
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    internal static async Task<bool> DatabaseExistsAsync(SqlConnection connection, string database, CancellationToken cancellationToken)
    {
        var command = new SqlCommand(SqlStatements.DatabaseExists, connection);
        await using (command.ConfigureAwait(false))
        {
            command.Parameters.Add(DatabaseParameter(database));
            return await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is not (null or DBNull);
        }
    }

    internal static async Task<(string DataDirectory, string LogDirectory)> ReadDefaultDirectoriesAsync(
        SqlConnection connection,
        CancellationToken cancellationToken)
    {
        var command = new SqlCommand(SqlStatements.DefaultFileDirectories, connection);
        await using (command.ConfigureAwait(false))
        {
            var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            await using (reader.ConfigureAwait(false))
            {
                await reader.ReadAsync(cancellationToken).ConfigureAwait(false);
                var (data, log) = RestoreFilePlanner.ResolveDirectories(
                    reader.IsDBNull(0) ? null : reader.GetString(0),
                    reader.IsDBNull(1) ? null : reader.GetString(1),
                    reader.IsDBNull(2) ? null : reader.GetString(2));
                if (string.IsNullOrWhiteSpace(data))
                {
                    throw new InvalidOperationException("The SQL Server default data directory could not be determined.");
                }

                return (data, log);
            }
        }
    }

    internal static async Task<IReadOnlyList<BackupFileEntry>> ReadFileListAsync(
        SqlConnection connection,
        string sqlServerPath,
        int timeoutSeconds,
        CancellationToken cancellationToken,
        bool fromUrl = false)
    {
        var files = new List<BackupFileEntry>();
        var command = new SqlCommand(fromUrl ? SqlStatements.FromUrl(SqlStatements.FileListOnly) : SqlStatements.FileListOnly, connection) { CommandTimeout = timeoutSeconds };
        await using (command.ConfigureAwait(false))
        {
            command.Parameters.Add(PathParameter(sqlServerPath));
            var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            await using (reader.ConfigureAwait(false))
            {
                var logicalName = reader.GetOrdinal("LogicalName");
                var type = reader.GetOrdinal("Type");
                while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    files.Add(new BackupFileEntry(reader.GetString(logicalName), reader.GetString(type)));
                }
            }
        }

        if (files.Count == 0)
        {
            throw new InvalidDataException("The backup does not list any database files.");
        }

        return files;
    }

    internal static SqlParameter DatabaseParameter(string database)
        => new(SqlStatements.DatabaseParameter, SqlDbType.NVarChar, SqlStatements.MaxIdentifierLength) { Value = database };

    internal static SqlParameter PathParameter(string path)
        => new(SqlStatements.PathParameter, SqlDbType.NVarChar, PathParameterLength) { Value = path };

    internal static SqlInfoMessageEventHandler PercentHandler(IProgress<int>? percent) => (_, e) =>
    {
        if (percent is null)
        {
            return;
        }

        foreach (SqlError error in e.Errors)
        {
            if (SqlErrors.TryParsePercent(error.Number, error.Message, out var value))
            {
                percent.Report(value);
            }
        }
    };

    private static void TryCreateDirectory(string? directory)
    {
        if (string.IsNullOrEmpty(directory))
        {
            return;
        }

        try
        {
            Directory.CreateDirectory(directory);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    internal static void TryDeleteFile(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Backing up database {Database} on {Server} to {SqlServerPath}.")]
    private partial void LogBackupStarting(string server, string database, string sqlServerPath);

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "{Server} does not support backup compression; backing up {Database} without compression.")]
    private partial void LogCompressionUnsupported(string server, string database);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The backup set of {Database} could not be read (SQL error {Number}); trying the next source of its log sequence numbers.")]
    private partial void LogBackupSetUnreadable(string database, int number);

    [LoggerMessage(Level = LogLevel.Error, Message = "The log backup of {Database} on {Server} could not be fetched from the staging share; its file stays at {SqlServerPath}.")]
    private partial void LogLogLeftOnShare(Exception exception, string server, string database, string sqlServerPath);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The answer to the log backup of {Database} on {Server} was interrupted, but SQL Server finished it at {SqlServerPath}; the backup continues.")]
    private partial void LogInterruptedTaken(Exception exception, string server, string database, string sqlServerPath);

    [LoggerMessage(Level = LogLevel.Warning, Message = "It is not known yet whether SQL Server finished the log backup of {Database} on {Server} at {SqlServerPath}; the next run checks it.")]
    private partial void LogInterruptedUnknown(Exception exception, string server, string database, string sqlServerPath);

    [LoggerMessage(Level = LogLevel.Information, Message = "SQL Server did not finish the interrupted log backup of {Database} on {Server} at {SqlServerPath}; a new one is taken.")]
    private partial void LogInterruptedAbsent(string server, string database, string sqlServerPath);

    [LoggerMessage(Level = LogLevel.Information, Message = "The unfinished log backup of {Database} on {Server} at {SqlServerPath} was collected.")]
    private partial void LogInterruptedCollected(string server, string database, string sqlServerPath);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The state of the log backup of {Database} on {Server} could not be saved in the staging folder.")]
    private partial void LogTakenNotRecorded(Exception exception, string server, string database);

    private enum LogOutcome
    {
        Unknown,
        Absent,
        Taken,
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Restoring {SqlServerPath} on {Server} as new database {Database}.")]
    private partial void LogRestoreStarting(string server, string database, string sqlServerPath);
}
