using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Laganor.Core.Catalog;
using Laganor.Core.Configuration;
using Laganor.Core.Engines;
using Laganor.Engines.PostgreSql.Physical;
using Laganor.Engines.PostgreSql.Tools;
using Microsoft.Extensions.Logging;
using Npgsql;
using Npgsql.Replication;

namespace Laganor.Engines.PostgreSql;

public sealed record ServerIdentity(string SystemId, int Timeline, Lsn Position);

public sealed record PhysicalSettings(string WalLevel, int MaxWalSenders, string? MaxSlotWalKeepSize);

public sealed record ReplicationSlotState(Lsn? RestartLsn, bool Active, string? WalStatus, long? RetainedBytes);

public sealed partial class PostgreSqlBackupService
{
    public const string BackupLabel = "laganor";
    public const int WalCompressionLevel = 5;

    private const string SlotSql = """
        SELECT restart_lsn::text, active, wal_status::text,
               CASE WHEN restart_lsn IS NULL THEN NULL
                    WHEN pg_is_in_recovery() THEN pg_wal_lsn_diff(pg_last_wal_receive_lsn(), restart_lsn)::bigint
                    ELSE pg_wal_lsn_diff(pg_current_wal_lsn(), restart_lsn)::bigint END
        FROM pg_replication_slots WHERE slot_name = $1 AND slot_type = 'physical'
        """;

    private const string DatabasesSql = "SELECT datname::text FROM pg_database WHERE datallowconn AND NOT datistemplate ORDER BY datname";

    private const string SegmentSizeSql = "SELECT setting::bigint FROM pg_settings WHERE name = 'wal_segment_size'";

    public static bool WantsSlot(ServerProfile server)
    {
        ArgumentNullException.ThrowIfNull(server);
        return server.Jobs.Any(j => j.Enabled && j.Kind == BackupKind.Log && j.Unit == BackupUnit.Instance);
    }

    public static bool IsPhysical(IReadOnlyDictionary<string, string> metadata)
    {
        ArgumentNullException.ThrowIfNull(metadata);
        return metadata.TryGetValue(PhysicalNames.Format, out var format) && format is PhysicalNames.PhysicalFormat or PhysicalNames.WalFormat;
    }

    public static Lsn? StartOf(Core.Chains.ChainArtifact artifact)
    {
        ArgumentNullException.ThrowIfNull(artifact);
        return artifact.Metadata.TryGetValue(PhysicalNames.StartLsn, out var text) && Lsn.TryParse(text, out var lsn) ? lsn : null;
    }

    public static Lsn? EndOf(Core.Chains.ChainArtifact artifact)
    {
        ArgumentNullException.ThrowIfNull(artifact);
        return artifact.Metadata.TryGetValue(PhysicalNames.EndLsn, out var text) && Lsn.TryParse(text, out var lsn) ? lsn : null;
    }

    public static IReadOnlyList<string> DatabasesOf(IReadOnlyDictionary<string, string> metadata)
    {
        ArgumentNullException.ThrowIfNull(metadata);
        if (!metadata.TryGetValue(PhysicalNames.Databases, out var json) || string.IsNullOrWhiteSpace(json))
        {
            return [];
        }

        try
        {
            return JsonSerializer.Deserialize<List<string>>(json) ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    public async Task<ServerIdentity> IdentifyAsync(ServerProfile server, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(server);
        var parameters = _connections.Describe(server, database: PostgreSqlSettings.From(server).MaintenanceDatabase);
        try
        {
            var connection = new PhysicalReplicationConnection(PostgreSqlConnectionFactory.Build(parameters).ConnectionString);
            await using (connection.ConfigureAwait(false))
            {
                await connection.Open(cancellationToken).ConfigureAwait(false);
                var identity = await connection.IdentifySystem(cancellationToken).ConfigureAwait(false);
                return new ServerIdentity(identity.SystemId, (int)identity.Timeline, new Lsn((ulong)identity.XLogPos));
            }
        }
        catch (PostgresException ex)
        {
            throw ReplicationFailure(ex.SqlState, ex.MessageText, ex);
        }
    }

    public async Task<ReplicationSlotState?> ReadSlotAsync(ServerProfile server, string slot, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(server);
        var connection = await _connections.OpenAsync(server, cancellationToken: cancellationToken).ConfigureAwait(false);
        await using (connection.ConfigureAwait(false))
        {
            var command = new NpgsqlCommand(SlotSql, connection);
            await using (command.ConfigureAwait(false))
            {
                command.Parameters.AddWithValue(slot);
                var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                await using (reader.ConfigureAwait(false))
                {
                    if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                    {
                        return null;
                    }

                    Lsn? restart = !reader.IsDBNull(0) && Lsn.TryParse(reader.GetString(0), out var lsn) ? lsn : null;
                    return new ReplicationSlotState(
                        restart,
                        reader.GetBoolean(1),
                        reader.IsDBNull(2) ? null : reader.GetString(2),
                        reader.IsDBNull(3) ? null : reader.GetInt64(3));
                }
            }
        }
    }

    public async Task<PhysicalSettings> ReadPhysicalSettingsAsync(ServerProfile server, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(server);
        var connection = await _connections.OpenAsync(server, cancellationToken: cancellationToken).ConfigureAwait(false);
        await using (connection.ConfigureAwait(false))
        {
            var command = new NpgsqlCommand(
                "SELECT current_setting('wal_level'), current_setting('max_wal_senders')::int, current_setting('max_slot_wal_keep_size', true)",
                connection);
            await using (command.ConfigureAwait(false))
            {
                var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                await using (reader.ConfigureAwait(false))
                {
                    await reader.ReadAsync(cancellationToken).ConfigureAwait(false);
                    return new PhysicalSettings(reader.GetString(0), reader.GetInt32(1), reader.IsDBNull(2) ? null : reader.GetString(2));
                }
            }
        }
    }

    private async Task DropSlotAsync(ServerProfile server, string slot, CancellationToken cancellationToken)
    {
        var connection = await _connections.OpenAsync(server, cancellationToken: cancellationToken).ConfigureAwait(false);
        await using (connection.ConfigureAwait(false))
        {
            var command = new NpgsqlCommand("SELECT pg_drop_replication_slot($1)", connection);
            await using (command.ConfigureAwait(false))
            {
                command.Parameters.AddWithValue(slot);
                try
                {
                    await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                    LogSlotDropped(server.DisplayName, slot);
                }
                catch (PostgresException ex)
                {
                    LogSlotDropFailed(ex, server.DisplayName, slot);
                }
            }
        }
    }

    private async Task<(IReadOnlyList<string> Databases, long SegmentSize)> ReadClusterAsync(ServerProfile server, CancellationToken cancellationToken)
    {
        var connection = await _connections.OpenAsync(server, cancellationToken: cancellationToken).ConfigureAwait(false);
        await using (connection.ConfigureAwait(false))
        {
            var databases = new List<string>();
            var command = new NpgsqlCommand(DatabasesSql, connection);
            await using (command.ConfigureAwait(false))
            {
                var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                await using (reader.ConfigureAwait(false))
                {
                    while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                    {
                        databases.Add(reader.GetString(0));
                    }
                }
            }

            var size = new NpgsqlCommand(SegmentSizeSql, connection);
            await using (size.ConfigureAwait(false))
            {
                return (databases, Convert.ToInt64(await size.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false), CultureInfo.InvariantCulture));
            }
        }
    }

    private async Task<ClientToolSet> RequirePhysicalToolsAsync(PostgreSqlSettings settings, int serverMajor, CancellationToken cancellationToken)
    {
        var selection = await _tools.SelectAsync(settings.ClientToolsPaths, serverMajor, cancellationToken).ConfigureAwait(false);
        var physical = selection.Installed
            .Where(t => t.IsCompatibleWith(serverMajor) && t.HasAll(ClientToolSet.PhysicalBackupTools))
            .OrderBy(t => t.Version.Major)
            .ThenBy(t => t.Source)
            .FirstOrDefault();
        if (physical is not null)
        {
            return physical;
        }

        if (selection.Selected is null)
        {
            throw ToolsUnavailable(selection, asRestore: false);
        }

        throw new EngineOperationException(
            PostgreSqlErrorCodes.PhysicalToolsNotFound,
            $"The PostgreSQL {serverMajor} client tools (or newer) were found without pg_basebackup and pg_receivewal; install the full client package.");
    }

    internal static IReadOnlyList<string> BaseBackupArguments(string directory, bool compress, string? slot, bool createSlot)
    {
        var arguments = new List<string>
        {
            "--pgdata=" + directory,
            "--format=tar",
            "--wal-method=stream",
            "--checkpoint=fast",
            "--no-password",
            "--label=" + BackupLabel,
            "--progress",
        };
        if (compress)
        {
            arguments.Add("--gzip");
        }

        if (slot is not null)
        {
            arguments.Add("--slot=" + slot);
            if (createSlot)
            {
                arguments.Add("--create-slot");
            }
        }

        return arguments;
    }

    internal static IReadOnlyList<string> ReceiveWalArguments(string directory, string slot, Lsn endPosition, bool compress)
    {
        var arguments = new List<string>
        {
            "--directory=" + directory,
            "--slot=" + slot,
            "--endpos=" + endPosition,
            "--no-loop",
            "--no-password",
        };
        if (compress)
        {
            arguments.Add("--compress=" + WalCompressionLevel.ToString(CultureInfo.InvariantCulture));
        }

        return arguments;
    }

    internal static int? ProgressPercent(string line)
    {
        var match = ProgressPattern().Match(line);
        return match.Success && int.TryParse(match.Groups["percent"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var value)
            ? Math.Clamp(value, 0, 99)
            : null;
    }

    private async Task<BackupArtifact> BackupInstanceAsync(BackupRequest request, IProgress<int>? percent, CancellationToken cancellationToken)
    {
        var server = request.Server;
        var settings = PostgreSqlSettings.From(server);
        var (info, _, _) = await ProbeSourceAsync(server, settings.MaintenanceDatabase, globals: true, cancellationToken).ConfigureAwait(false);
        var tools = await RequirePhysicalToolsAsync(settings, info.Major, cancellationToken).ConfigureAwait(false);
        var identity = await IdentifyAsync(server, cancellationToken).ConfigureAwait(false);
        var (databases, segmentSize) = await ReadClusterAsync(server, cancellationToken).ConfigureAwait(false);
        var slot = PhysicalNames.SlotFor(server.Id);
        var existing = await ReadSlotAsync(server, slot, cancellationToken).ConfigureAwait(false);
        var wantsSlot = WantsSlot(server);
        if (!wantsSlot && existing is not null)
        {
            await DropSlotAsync(server, slot, cancellationToken).ConfigureAwait(false);
        }

        if (!wantsSlot)
        {
            DeleteWalFolders(request.Staging.AgentDirectory, slot, null);
        }

        Directory.CreateDirectory(request.Staging.AgentDirectory);
        var directory = Path.Combine(request.Staging.AgentDirectory, PartialPrefix + Guid.NewGuid().ToString("N"));
        var agentPath = request.AgentPath;
        LogInstanceBackupStarting(server.DisplayName, tools.Version.Text);
        try
        {
            var arguments = BaseBackupArguments(directory, request.Compression, wantsSlot ? slot : null, wantsSlot && existing is null);
            await RunPhysicalToolAsync(server, settings, tools, ClientTool.PgBaseBackup, arguments, request.Staging.AgentDirectory, percent, request.BytesWritten, directory, cancellationToken).ConfigureAwait(false);
            var manifestPath = Path.Combine(directory, PhysicalNames.ManifestEntry);
            if (!File.Exists(manifestPath))
            {
                throw new EngineOperationException(PostgreSqlErrorCodes.PhysicalBackupDamaged, "pg_basebackup reported success but wrote no backup manifest.");
            }

            var manifestText = await File.ReadAllTextAsync(manifestPath, cancellationToken).ConfigureAwait(false);
            var ranges = BaseBackupManifest.WalRanges(manifestText);
            var dataBytes = BaseBackupManifest.FileSizes(manifestText).Values.Sum();
            var end = ranges[^1].End;
            if (wantsSlot && await ReadSlotAsync(server, slot, cancellationToken).ConfigureAwait(false) is { RestartLsn: { } held })
            {
                end = Lsn.Max(end, held);
            }

            var files = Directory.GetFiles(directory).Order(StringComparer.Ordinal).ToList();
            if (!files.Any(f => Path.GetFileName(f).StartsWith(PhysicalNames.BaseEntry, StringComparison.Ordinal)))
            {
                throw new EngineOperationException(PostgreSqlErrorCodes.PhysicalBackupDamaged, "pg_basebackup reported success but wrote no base.tar.");
            }

            await PhysicalArchive.WriteAsync(agentPath, [.. files.Select(f => (f, Path.GetFileName(f)))], cancellationToken).ConfigureAwait(false);
            var metadata = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                [PhysicalNames.Format] = PhysicalNames.PhysicalFormat,
                [PostgreSqlMetadataKeys.ServerVersion] = info.Version,
                [PostgreSqlMetadataKeys.DumpVersion] = tools.Version.Text,
                [PostgreSqlMetadataKeys.FromStandby] = EngineSettingValues.Format(info.IsStandby),
                [PhysicalNames.ServerMajor] = info.Major.ToString(CultureInfo.InvariantCulture),
                [PhysicalNames.StartLsn] = ranges[0].Start.ToString(),
                [PhysicalNames.EndLsn] = end.ToString(),
                [PhysicalNames.Timeline] = ranges[^1].Timeline.ToString(CultureInfo.InvariantCulture),
                [PhysicalNames.SystemId] = identity.SystemId,
                [PhysicalNames.Databases] = JsonSerializer.Serialize(databases),
                [PhysicalNames.WalSegmentSize] = segmentSize.ToString(CultureInfo.InvariantCulture),
                [PhysicalNames.DataBytes] = dataBytes.ToString(CultureInfo.InvariantCulture),
            };
            if (wantsSlot)
            {
                metadata[PhysicalNames.Slot] = slot;
            }

            request.BytesWritten?.Report(new FileInfo(agentPath).Length);
            percent?.Report(100);
            return new BackupArtifact(agentPath) { Metadata = metadata, Compressed = request.Compression };
        }
        catch
        {
            TryDelete(agentPath);
            throw;
        }
        finally
        {
            TryDeleteDirectory(directory);
        }
    }

    private async Task<BackupArtifact> BackupWalAsync(BackupRequest request, IProgress<int>? percent, CancellationToken cancellationToken)
    {
        var server = request.Server;
        var settings = PostgreSqlSettings.From(server);
        var (info, _, _) = await ProbeSourceAsync(server, settings.MaintenanceDatabase, globals: true, cancellationToken).ConfigureAwait(false);
        var tools = await RequirePhysicalToolsAsync(settings, info.Major, cancellationToken).ConfigureAwait(false);
        var identity = await IdentifyAsync(server, cancellationToken).ConfigureAwait(false);
        if (request.Parent is { } parent
            && parent.Metadata.TryGetValue(PhysicalNames.SystemId, out var previousSystem)
            && !string.Equals(previousSystem, identity.SystemId, StringComparison.Ordinal))
        {
            throw new EngineOperationException(PostgreSqlErrorCodes.WalServerChanged, "The server's system identifier changed since the previous backup of the chain.");
        }

        var slot = PhysicalNames.SlotFor(server.Id);
        var state = await ReadSlotAsync(server, slot, cancellationToken).ConfigureAwait(false);
        if (state?.RestartLsn is not { } restart)
        {
            throw new EngineOperationException(PostgreSqlErrorCodes.WalSlotMissing, $"The replication slot '{slot}' that keeps the WAL for Laganor does not exist or holds no WAL.");
        }

        if (state.Active)
        {
            throw new EngineOperationException(PostgreSqlErrorCodes.WalSlotBusy, $"The replication slot '{slot}' is in use by another connection.");
        }

        var (_, segmentSize) = await ReadClusterAsync(server, cancellationToken).ConfigureAwait(false);
        var directory = WalFolder.For(request.Staging.AgentDirectory, slot, identity.SystemId, identity.Timeline);
        var start = request.Parent is { } link && EndOf(link) is { } previousEnd && restart > previousEnd && WalFolder.Covers(directory, previousEnd, restart, segmentSize)
            ? previousEnd
            : restart;
        DeleteWalFolders(request.Staging.AgentDirectory, slot, directory);
        var next = WalFolder.Prepare(directory, identity.Timeline, start, restart, segmentSize);
        var end = Lsn.Max(identity.Position, Lsn.Max(start, next));
        var agentPath = request.AgentPath;
        var startText = start.ToString();
        var endText = end.ToString();
        LogWalBackupStarting(server.DisplayName, startText, endText);
        try
        {
            if (end > Lsn.Max(start, next))
            {
                var arguments = ReceiveWalArguments(directory, slot, end, request.Compression);
                await RunPhysicalToolAsync(server, settings, tools, ClientTool.PgReceiveWal, arguments, request.Staging.AgentDirectory, null, request.BytesWritten, directory, cancellationToken).ConfigureAwait(false);
            }

            var after = await ReadSlotAsync(server, slot, CancellationToken.None).ConfigureAwait(false);
            if (after?.RestartLsn is { } advanced)
            {
                end = Lsn.Max(end, advanced);
            }

            var files = WalFolder.Received(directory);
            try
            {
                foreach (var file in files)
                {
                    await CheckSegmentAsync(file, segmentSize, CancellationToken.None).ConfigureAwait(false);
                }

                var expected = WalFolder.SegmentsBetween(start, end, segmentSize);
                if (files.Count < expected)
                {
                    throw new EngineOperationException(
                        PostgreSqlErrorCodes.PhysicalBackupDamaged,
                        string.Create(CultureInfo.InvariantCulture, $"pg_receivewal delivered {files.Count} of the {expected} WAL segments between {start} and {end}."));
                }
            }
            catch (Exception ex) when (ex is EngineOperationException or InvalidDataException)
            {
                TryDeleteDirectory(directory);
                throw;
            }

            await PhysicalArchive.WriteAsync(agentPath, [.. files.Select(f => (f, Path.GetFileName(f)))], CancellationToken.None).ConfigureAwait(false);
            var metadata = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                [PhysicalNames.Format] = PhysicalNames.WalFormat,
                [PostgreSqlMetadataKeys.ServerVersion] = info.Version,
                [PostgreSqlMetadataKeys.FromStandby] = EngineSettingValues.Format(info.IsStandby),
                [PhysicalNames.ServerMajor] = info.Major.ToString(CultureInfo.InvariantCulture),
                [PhysicalNames.StartLsn] = start.ToString(),
                [PhysicalNames.EndLsn] = end.ToString(),
                [PhysicalNames.Timeline] = identity.Timeline.ToString(CultureInfo.InvariantCulture),
                [PhysicalNames.SystemId] = identity.SystemId,
                [PhysicalNames.Slot] = slot,
                [PhysicalNames.WalFiles] = files.Count.ToString(CultureInfo.InvariantCulture),
                [PhysicalNames.WalSegmentSize] = segmentSize.ToString(CultureInfo.InvariantCulture),
            };
            var artifact = new BackupArtifact(agentPath) { Metadata = metadata, Compressed = request.Compression };
            if (request.Taken is { } taken)
            {
                await taken(artifact).ConfigureAwait(false);
            }

            TryDeleteDirectory(directory);
            request.BytesWritten?.Report(new FileInfo(agentPath).Length);
            percent?.Report(100);
            return artifact;
        }
        catch (Exception ex)
        {
            TryDelete(agentPath);
            LogWalKept(ex, server.DisplayName, directory);
            throw;
        }
    }

    private static void DeleteWalFolders(string stagingDirectory, string slot, string? current)
    {
        foreach (var folder in WalFolder.Others(stagingDirectory, slot, current))
        {
            TryDeleteDirectory(folder);
        }
    }

    private static async Task VerifyPhysicalAsync(StagedArtifact artifact, CancellationToken cancellationToken)
    {
        var directory = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(artifact.Path))!, PartialPrefix + Guid.NewGuid().ToString("N"));
        try
        {
            if (PhysicalNames.IsWalArtifact(artifact.Path))
            {
                var segmentSize = artifact.Metadata.TryGetValue(PhysicalNames.WalSegmentSize, out var text)
                                  && long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed) ? parsed : 0;
                var files = await PhysicalArchive.ExtractFlatAsync(artifact.Path, directory, WalSegmentFile.IsSegmentName, cancellationToken).ConfigureAwait(false);
                foreach (var file in files)
                {
                    await CheckSegmentAsync(file, segmentSize, cancellationToken).ConfigureAwait(false);
                }

                return;
            }

            var names = await PhysicalArchive.EntryNamesAsync(artifact.Path, cancellationToken).ConfigureAwait(false);
            if (!names.Contains(PhysicalNames.ManifestEntry) || !names.Any(n => n.StartsWith(PhysicalNames.BaseEntry, StringComparison.Ordinal)))
            {
                throw new EngineOperationException(PostgreSqlErrorCodes.PhysicalBackupDamaged, "The cluster backup has no backup manifest or no base.tar.");
            }

            var extracted = await PhysicalArchive.ExtractFlatAsync(artifact.Path, directory, IsInstanceEntry, cancellationToken).ConfigureAwait(false);
            var manifest = BaseBackupManifest.FileSizes(await File.ReadAllTextAsync(Path.Combine(directory, PhysicalNames.ManifestEntry), cancellationToken).ConfigureAwait(false));
            BaseBackupManifest.WalRanges(await File.ReadAllTextAsync(Path.Combine(directory, PhysicalNames.ManifestEntry), cancellationToken).ConfigureAwait(false));
            var found = new Dictionary<string, long>(StringComparer.Ordinal);
            foreach (var tar in extracted.Where(f => !Path.GetFileName(f).Equals(PhysicalNames.ManifestEntry, StringComparison.Ordinal)))
            {
                var name = Path.GetFileName(tar);
                var stem = name.Replace(PhysicalNames.GzipSuffix, "", StringComparison.Ordinal).Replace(".tar", "", StringComparison.Ordinal);
                if (stem == "pg_wal")
                {
                    continue;
                }

                var prefix = stem == "base" ? "" : "pg_tblspc/" + stem + "/";
                foreach (var (path, size) in await TarSizesAsync(tar, cancellationToken).ConfigureAwait(false))
                {
                    found[prefix + path] = size;
                }
            }

            var damaged = manifest.Where(m => !found.TryGetValue(m.Key, out var size) || size != m.Value).Select(m => m.Key).Take(5).ToList();
            if (damaged.Count > 0)
            {
                throw new EngineOperationException(PostgreSqlErrorCodes.PhysicalBackupDamaged, "The cluster backup does not match its manifest: " + string.Join(", ", damaged));
            }
        }
        catch (Exception ex) when (ex is InvalidDataException or JsonException or FormatException or KeyNotFoundException or IOException)
        {
            throw new EngineOperationException(PostgreSqlErrorCodes.PhysicalBackupDamaged, "The physical backup cannot be read: " + ex.Message, ex);
        }
        finally
        {
            TryDeleteDirectory(directory);
        }
    }

    internal static bool IsInstanceEntry(string name)
        => name == PhysicalNames.ManifestEntry || InstanceTarPattern().IsMatch(name);

    private static async Task<IReadOnlyList<(string Path, long Size)>> TarSizesAsync(string tar, CancellationToken cancellationToken)
    {
        var sizes = new List<(string, long)>();
        var file = new FileStream(tar, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024, FileOptions.Asynchronous);
        await using (file.ConfigureAwait(false))
        {
            Stream input = tar.EndsWith(PhysicalNames.GzipSuffix, StringComparison.Ordinal)
                ? new System.IO.Compression.GZipStream(file, System.IO.Compression.CompressionMode.Decompress, leaveOpen: true)
                : file;
            await using (input.ConfigureAwait(false))
            {
                var reader = new System.Formats.Tar.TarReader(input);
                await using (reader.ConfigureAwait(false))
                {
                    while (await reader.GetNextEntryAsync(copyData: false, cancellationToken).ConfigureAwait(false) is { } entry)
                    {
                        if (entry.EntryType is System.Formats.Tar.TarEntryType.RegularFile or System.Formats.Tar.TarEntryType.V7RegularFile)
                        {
                            sizes.Add((entry.Name.Replace('\\', '/').TrimStart('/'), entry.Length));
                        }
                    }
                }
            }
        }

        return sizes;
    }

    private static async Task CheckSegmentAsync(string file, long segmentSize, CancellationToken cancellationToken)
    {
        var segment = WalSegmentFile.From(file, 0) ?? throw new InvalidDataException($"'{Path.GetFileName(file)}' is not a WAL segment.");
        long length;
        if (segment.Compressed)
        {
            var input = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024, FileOptions.Asynchronous);
            await using (input.ConfigureAwait(false))
            {
                var gzip = new System.IO.Compression.GZipStream(input, System.IO.Compression.CompressionMode.Decompress);
                await using (gzip.ConfigureAwait(false))
                {
                    length = 0;
                    var buffer = new byte[64 * 1024];
                    int read;
                    while ((read = await gzip.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
                    {
                        length += read;
                    }
                }
            }
        }
        else
        {
            length = new FileInfo(file).Length;
        }

        if (segmentSize > 0 && (segment.Partial ? length > segmentSize : length != segmentSize))
        {
            throw new EngineOperationException(
                PostgreSqlErrorCodes.PhysicalBackupDamaged,
                string.Create(CultureInfo.InvariantCulture, $"WAL segment {segment.Segment} holds {length} bytes instead of {segmentSize}."));
        }
    }

    private async Task RunPhysicalToolAsync(
        ServerProfile server,
        PostgreSqlSettings settings,
        ClientToolSet tools,
        ClientTool tool,
        IReadOnlyList<string> arguments,
        string workingDirectory,
        IProgress<int>? percent,
        IProgress<long>? bytesWritten,
        string outputDirectory,
        CancellationToken cancellationToken)
    {
        var parameters = _connections.Describe(server, database: settings.MaintenanceDatabase);
        using var files = ToolConnectionFiles.Create(parameters, _hardening);
        var result = await _runner.RunAsync(
            new ToolInvocation(tools.PathOf(tool), arguments)
            {
                WorkingDirectory = workingDirectory,
                Environment = files.Environment,
                Timeout = settings.BackupTimeoutSeconds > 0 ? TimeSpan.FromSeconds(settings.BackupTimeoutSeconds) : null,
                StandardErrorLine = line =>
                {
                    if (ProgressPercent(line) is { } value)
                    {
                        percent?.Report(value);
                    }
                },
                WhileRunning = token => ReportDirectoryAsync(outputDirectory, bytesWritten, token),
            },
            cancellationToken).ConfigureAwait(false);
        if (!result.Succeeded)
        {
            throw PhysicalToolFailure(ClientToolSet.ExecutableName(tool), result);
        }
    }

    private async Task ReportDirectoryAsync(string directory, IProgress<long>? bytesWritten, CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            await Task.Delay(ProgressInterval, _time, cancellationToken).ConfigureAwait(false);
            try
            {
                if (Directory.Exists(directory))
                {
                    bytesWritten?.Report(Directory.EnumerateFiles(directory).Sum(f => new FileInfo(f).Length));
                }
            }
            catch (IOException)
            {
            }
        }
    }

    internal static EngineOperationException PhysicalToolFailure(string tool, ToolResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        var text = result.ErrorText;
        string? code = null;
        if (text.Contains("no pg_hba.conf entry for replication connection", StringComparison.OrdinalIgnoreCase))
        {
            code = PostgreSqlErrorCodes.ReplicationNotAllowed;
        }
        else if (text.Contains("must be superuser or replication role", StringComparison.OrdinalIgnoreCase)
                 || text.Contains("permission denied to start WAL sender", StringComparison.OrdinalIgnoreCase)
                 || text.Contains("REPLICATION attribute", StringComparison.OrdinalIgnoreCase))
        {
            code = PostgreSqlErrorCodes.ReplicationPrivilegeMissing;
        }
        else if (text.Contains("exceeds max_wal_senders", StringComparison.OrdinalIgnoreCase)
                 || text.Contains("max_wal_senders", StringComparison.OrdinalIgnoreCase) && text.Contains("number of requested standby connections", StringComparison.OrdinalIgnoreCase))
        {
            code = PostgreSqlErrorCodes.WalSendersExhausted;
        }
        else if (text.Contains("replication slot", StringComparison.OrdinalIgnoreCase) && text.Contains("does not exist", StringComparison.OrdinalIgnoreCase))
        {
            code = PostgreSqlErrorCodes.WalSlotMissing;
        }
        else if (text.Contains("requested WAL segment", StringComparison.OrdinalIgnoreCase) && text.Contains("has already been removed", StringComparison.OrdinalIgnoreCase))
        {
            code = PostgreSqlErrorCodes.WalLost;
        }

        return code is null
            ? ToolFailures.ToException(tool, result)
            : new EngineOperationException(code, $"{tool} failed: {string.Join(" | ", result.ErrorLines.TakeLast(5))}");
    }

    private static EngineOperationException ReplicationFailure(string sqlState, string message, Exception inner)
    {
        var code = sqlState switch
        {
            "28000" when message.Contains("replication", StringComparison.OrdinalIgnoreCase) => PostgreSqlErrorCodes.ReplicationNotAllowed,
            "42501" => PostgreSqlErrorCodes.ReplicationPrivilegeMissing,
            "53300" => PostgreSqlErrorCodes.WalSendersExhausted,
            _ => PostgreSqlErrorCodes.ConnectionFailed,
        };
        return new EngineOperationException(code, "The replication connection failed: " + message, inner);
    }

    internal static void TryDeleteDirectory(string directory)
    {
        for (var attempt = 0; attempt < 5; attempt++)
        {
            try
            {
                if (Directory.Exists(directory))
                {
                    Directory.Delete(directory, recursive: true);
                }

                return;
            }
            catch (IOException)
            {
                Thread.Sleep(200 * (attempt + 1));
            }
            catch (UnauthorizedAccessException)
            {
                Thread.Sleep(200 * (attempt + 1));
            }
        }
    }

    [GeneratedRegex(@"\((?<percent>\d{1,3})%\)", RegexOptions.CultureInvariant)]
    private static partial Regex ProgressPattern();

    [GeneratedRegex(@"^(base|pg_wal|\d+)\.tar(\.gz)?$", RegexOptions.CultureInvariant)]
    private static partial Regex InstanceTarPattern();

    [LoggerMessage(Level = LogLevel.Warning, Message = "The WAL backup of {Server} did not finish; the segments received so far stay in {Folder} and the next WAL backup continues with them.")]
    private partial void LogWalKept(Exception exception, string server, string folder);

    [LoggerMessage(Level = LogLevel.Information, Message = "Cluster backup of {Server} starting with pg_basebackup {ToolVersion}.")]
    private partial void LogInstanceBackupStarting(string server, string toolVersion);

    [LoggerMessage(Level = LogLevel.Information, Message = "WAL backup of {Server} from {Start} to {End} starting.")]
    private partial void LogWalBackupStarting(string server, string start, string end);

    [LoggerMessage(Level = LogLevel.Information, Message = "Replication slot {Slot} on {Server} was dropped because no log job uses it.")]
    private partial void LogSlotDropped(string server, string slot);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Replication slot {Slot} on {Server} could not be dropped.")]
    private partial void LogSlotDropFailed(Exception exception, string server, string slot);
}
