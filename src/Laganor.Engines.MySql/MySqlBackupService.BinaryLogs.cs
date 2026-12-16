using System.Globalization;
using Laganor.Core.Chains;
using Laganor.Core.Engines;
using Laganor.Core.Restore;
using Microsoft.Extensions.Logging;
using MySqlConnector;

namespace Laganor.Engines.MySql;

public sealed partial class MySqlBackupService
{
    public const string ReplicationSlave = "REPLICATION SLAVE";
    public const string BinlogAdmin = "BINLOG_ADMIN";

    public static bool IsBinaryLogArtifact(IReadOnlyDictionary<string, string> metadata, EngineFlavor flavor)
    {
        ArgumentNullException.ThrowIfNull(metadata);
        ArgumentNullException.ThrowIfNull(flavor);
        return metadata.TryGetValue(flavor.Key(MySqlMetadataNames.ArtifactKind), out var kind) && kind == BinaryLogNames.LogArtifact;
    }

    public static BinaryLogPosition? EndOf(ChainArtifact artifact, EngineFlavor flavor)
    {
        ArgumentNullException.ThrowIfNull(artifact);
        ArgumentNullException.ThrowIfNull(flavor);
        if (artifact.Kind == BackupKind.Log)
        {
            return BinaryLogPosition.From(artifact.Metadata, flavor.Key(BinaryLogNames.EndFile), flavor.Key(BinaryLogNames.EndPosition));
        }

        return artifact.Metadata.TryGetValue(flavor.Key(MySqlMetadataNames.BinaryLogPositionSource), out var source) && source == BinaryLogPositionSources.Snapshot
            ? BinaryLogPosition.From(artifact.Metadata, flavor.Key(MySqlMetadataNames.BinaryLogFile), flavor.Key(MySqlMetadataNames.BinaryLogPosition))
            : null;
    }

    public static BinaryLogPosition? StartOf(ChainArtifact artifact, EngineFlavor flavor)
    {
        ArgumentNullException.ThrowIfNull(artifact);
        ArgumentNullException.ThrowIfNull(flavor);
        return BinaryLogPosition.From(artifact.Metadata, flavor.Key(BinaryLogNames.StartFile), flavor.Key(BinaryLogNames.StartPosition));
    }

    internal static async Task<IReadOnlyList<ServerBinaryLog>> ListBinaryLogsAsync(MySqlConnection connection, CancellationToken cancellationToken)
    {
        var logs = new List<ServerBinaryLog>();
        var command = new MySqlCommand(MySqlStatements.ShowBinaryLogs, connection);
        await using (command.ConfigureAwait(false))
        {
            var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            await using (reader.ConfigureAwait(false))
            {
                while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    var name = reader.GetString(0);
                    if (!BinaryLogPosition.IsSafeName(name))
                    {
                        throw new InvalidDataException($"The server names a binary log '{name}' that is not a plain file name.");
                    }

                    logs.Add(new ServerBinaryLog(name, Convert.ToInt64(reader.GetValue(1), CultureInfo.InvariantCulture)));
                }
            }
        }

        return logs;
    }

    internal async Task<string?> ServerIdentityAsync(MySqlConnection connection, CancellationToken cancellationToken)
    {
        var value = await MySqlCatalog.ScalarAsync(connection, _flavor.IsMariaDb ? MySqlStatements.ServerId : MySqlStatements.ServerUuid, cancellationToken).ConfigureAwait(false);
        return value is null or DBNull ? null : Convert.ToString(value, CultureInfo.InvariantCulture);
    }

    private async Task<BackupArtifact> BackupBinaryLogsAsync(BackupRequest request, IProgress<int>? percent, CancellationToken cancellationToken)
    {
        var settings = MySqlSettings.From(request.Server);
        var parent = request.Parent
            ?? throw Error(MySqlErrorNames.BinaryLogPositionNotExact, $"The binary log backup of '{request.Database}' has no base backup to continue from.");
        var start = EndOf(parent, _flavor)
            ?? throw Error(MySqlErrorNames.BinaryLogPositionNotExact, $"The base backup of '{request.Database}' did not record an exact binary log position, so binary logs cannot continue from it.");

        ServerFacts facts;
        BinaryLogFetchPlan plan;
        string? identity;
        var connection = await Connections.OpenAsync(request.Server, cancellationToken: cancellationToken).ConfigureAwait(false);
        await using (connection.ConfigureAwait(false))
        {
            facts = await MySqlCatalog.ReadFactsAsync(connection, cancellationToken).ConfigureAwait(false);
            _catalog.EnsureProduct(facts);
            _catalog.EnsureSupportedVersion(facts);
            if (!facts.BinaryLogEnabled)
            {
                throw Error(MySqlErrorNames.BinaryLogOff, $"Binary logging is off on {facts.ProductDisplayName}; enable log_bin to take binary log backups.");
            }

            if (!string.Equals(facts.BinaryLogFormat, "ROW", StringComparison.OrdinalIgnoreCase))
            {
                throw Error(MySqlErrorNames.BinaryLogFormat, $"binlog_format is {facts.BinaryLogFormat ?? "unknown"}; point-in-time restores of one database need ROW.");
            }

            identity = await ServerIdentityAsync(connection, cancellationToken).ConfigureAwait(false);
            if (parent.Kind == BackupKind.Log
                && parent.Metadata.TryGetValue(_flavor.Key(BinaryLogNames.ServerIdentity), out var previous)
                && identity is not null
                && !string.Equals(previous, identity, StringComparison.Ordinal))
            {
                throw Error(MySqlErrorNames.BinaryLogServerChanged, "The server's identity changed since the previous binary log backup; its binary logs are a different history.");
            }

            try
            {
                var flush = new MySqlCommand(MySqlStatements.FlushBinaryLogs, connection);
                await using (flush.ConfigureAwait(false))
                {
                    await flush.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                }

                plan = BinaryLogPlanner.Plan(start, await ListBinaryLogsAsync(connection, cancellationToken).ConfigureAwait(false), _flavor);
            }
            catch (MySqlException ex) when (ex.Number is 1227 or 1044 or 1045)
            {
                throw Error(MySqlErrorNames.BinaryLogPrivilege, "The backup account may not flush or list the binary logs; it needs RELOAD (or BINLOG_ADMIN) and REPLICATION CLIENT.", ex);
            }
            catch (InvalidDataException ex)
            {
                throw Error(MySqlErrorNames.BinaryLogReadFailed, ex.Message, ex);
            }
        }

        if (!plan.Possible)
        {
            throw new EngineOperationException(plan.GapCode!, $"The binary log {start.File} where the chain of '{request.Database}' continues is no longer on the server; take a full backup to start a new chain.");
        }

        var workDirectory = request.AgentPath + ".files";
        Directory.CreateDirectory(workDirectory);
        try
        {
            var copied = new List<string>();
            if (plan.Files.Count > 0)
            {
                var tool = await RequireToolAsync(ToolKind.BinaryLog, settings, facts, cancellationToken).ConfigureAwait(false);
                var result = await RunToolAsync(
                        tool,
                        request.Server,
                        database: null,
                        optionFile => [optionFile, "--read-from-remote-server", "--raw", "--result-file=" + workDirectory + Path.DirectorySeparatorChar, "--", .. plan.Files],
                        writeInput: null,
                        async (output, token) => await output.CopyToAsync(Stream.Null, token).ConfigureAwait(false),
                        RunTimeoutOverride ?? settings.RunTimeout,
                        cancellationToken)
                    .ConfigureAwait(false);
                if (result.TimedOut || result.ExitCode != 0)
                {
                    var name = ToolErrors.Classify(result.ErrorLines);
                    throw Error(
                        name == MySqlErrorNames.PrivilegeMissing ? MySqlErrorNames.BinaryLogPrivilege : MySqlErrorNames.BinaryLogReadFailed,
                        "The binary logs could not be copied from the server; the account needs REPLICATION SLAVE. " + ToolErrors.Describe(tool.Path, result));
                }

                for (var i = 0; i < plan.Files.Count; i++)
                {
                    var path = Path.Combine(workDirectory, plan.Files[i]);
                    if (!File.Exists(path))
                    {
                        throw Error(MySqlErrorNames.BinaryLogReadFailed, $"The binary log {plan.Files[i]} was not written by the copy tool.");
                    }

                    var stream = File.OpenRead(path);
                    await using (stream.ConfigureAwait(false))
                    {
                        try
                        {
                            foreach (var unused in BinaryLogScanner.Events(plan.Files[i], stream))
                            {
                            }
                        }
                        catch (InvalidDataException ex)
                        {
                            throw Error(MySqlErrorNames.BinaryLogReadFailed, ex.Message, ex);
                        }
                    }

                    copied.Add(path);
                    percent?.Report((i + 1) * 90 / plan.Files.Count);
                }
            }

            await BinaryLogArchive.WriteAsync(request.AgentPath, copied, cancellationToken).ConfigureAwait(false);
            percent?.Report(100);
            var metadata = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                [_flavor.Key(MySqlMetadataNames.ArtifactKind)] = BinaryLogNames.LogArtifact,
                [_flavor.Key(MySqlMetadataNames.ServerProduct)] = facts.ProductDisplayName,
                [_flavor.Key(MySqlMetadataNames.ServerVersion)] = facts.VersionText,
                [_flavor.Key(MySqlMetadataNames.Schema)] = request.Database,
                [_flavor.Key(BinaryLogNames.StartFile)] = plan.Start.File,
                [_flavor.Key(BinaryLogNames.StartPosition)] = plan.Start.Position.ToString(CultureInfo.InvariantCulture),
                [_flavor.Key(BinaryLogNames.EndFile)] = plan.End.File,
                [_flavor.Key(BinaryLogNames.EndPosition)] = plan.End.Position.ToString(CultureInfo.InvariantCulture),
                [_flavor.Key(BinaryLogNames.Files)] = string.Join(',', plan.Files),
            };
            if (identity is not null)
            {
                metadata[_flavor.Key(BinaryLogNames.ServerIdentity)] = identity;
            }

            LogBinaryLogsCopied(_flavor.EngineId, request.Database, plan.Files.Count, plan.Start.File, plan.End.File);
            return new BackupArtifact(request.AgentPath) { Metadata = metadata };
        }
        finally
        {
            try
            {
                Directory.Delete(workDirectory, recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                LogWorkDirectoryLeft(ex, workDirectory);
            }
        }
    }

    private async Task VerifyBinaryLogsAsync(string path, CancellationToken cancellationToken)
    {
        var directory = path + ".verify";
        try
        {
            foreach (var file in await BinaryLogArchive.ExtractAsync(path, directory, cancellationToken).ConfigureAwait(false))
            {
                var stream = File.OpenRead(file);
                await using (stream.ConfigureAwait(false))
                {
                    foreach (var unused in BinaryLogScanner.Events(Path.GetFileName(file), stream))
                    {
                    }
                }
            }
        }
        catch (InvalidDataException ex)
        {
            throw Error(MySqlErrorNames.BinaryLogReadFailed, ex.Message, ex);
        }
        finally
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }
    }

    internal async Task ApplyBinaryLogsAsync(
        Core.Configuration.ServerProfile server,
        BinaryLogPosition from,
        IReadOnlyList<string> archives,
        string sourceSchema,
        string targetSchema,
        DateTimeOffset? stopAtUtc,
        string workDirectory,
        CancellationToken cancellationToken)
    {
        var files = new List<string>();
        for (var i = 0; i < archives.Count; i++)
        {
            files.AddRange(await BinaryLogArchive.ExtractAsync(archives[i], Path.Combine(workDirectory, i.ToString("D4", CultureInfo.InvariantCulture)), cancellationToken).ConfigureAwait(false));
        }

        var ordered = files
            .GroupBy(Path.GetFileName, StringComparer.Ordinal)
            .Select(g => g.First())
            .Where(f => BinaryLogPosition.SequenceOf(Path.GetFileName(f)) >= BinaryLogPosition.SequenceOf(from.File))
            .OrderBy(f => BinaryLogPosition.SequenceOf(Path.GetFileName(f)))
            .ToList();
        if (ordered.Count == 0)
        {
            return;
        }

        if (!string.Equals(Path.GetFileName(ordered[0]), from.File, StringComparison.Ordinal))
        {
            throw new RestoreException(_flavor.Code(MySqlErrorNames.BinaryLogApplyFailed), $"The binary log {from.File} where the restore continues is not among the log backups.");
        }

        BinaryLogStop? stop = null;
        if (stopAtUtc is { } point)
        {
            stop = BinaryLogScanner.FindStop(ScanAll(ordered), from, point);
            if (stop is not null)
            {
                ordered = [.. ordered.TakeWhile(f => BinaryLogPosition.SequenceOf(Path.GetFileName(f)) <= BinaryLogPosition.SequenceOf(stop.File))];
            }
        }

        var settings = MySqlSettings.From(server);
        ServerFacts facts;
        var connection = await Connections.OpenAsync(server, cancellationToken: cancellationToken).ConfigureAwait(false);
        await using (connection.ConfigureAwait(false))
        {
            facts = await MySqlCatalog.ReadFactsAsync(connection, cancellationToken).ConfigureAwait(false);
        }

        var decoder = await RequireToolAsync(ToolKind.BinaryLog, settings, facts, cancellationToken).ConfigureAwait(false);
        var client = await RequireToolAsync(ToolKind.Client, settings, facts, cancellationToken).ConfigureAwait(false);
        var arguments = new List<string>
        {
            "--no-defaults",
            "--database=" + (_flavor.IsMariaDb ? sourceSchema : targetSchema),
            "--start-position=" + from.Position.ToString(CultureInfo.InvariantCulture),
        };
        if (!_flavor.IsMariaDb)
        {
            arguments.Add("--skip-gtids");
        }

        if (!string.Equals(sourceSchema, targetSchema, StringComparison.Ordinal))
        {
            arguments.Add("--rewrite-db=" + sourceSchema + "->" + targetSchema);
        }

        if (stop is not null)
        {
            arguments.Add("--stop-position=" + stop.Position.ToString(CultureInfo.InvariantCulture));
        }

        arguments.AddRange(ordered);
        var decoded = Path.Combine(workDirectory, "apply.sql");
        var decode = await ToolProcess.RunAsync(
                decoder.Path,
                arguments,
                null,
                async (output, token) =>
                {
                    var file = new FileStream(decoded, FileMode.CreateNew, FileAccess.Write, FileShare.None, 256 * 1024, FileOptions.Asynchronous);
                    await using (file.ConfigureAwait(false))
                    {
                        await output.CopyToAsync(file, token).ConfigureAwait(false);
                    }
                },
                RunTimeoutOverride ?? settings.RunTimeout,
                cancellationToken)
            .ConfigureAwait(false);
        if (decode.TimedOut || decode.ExitCode != 0)
        {
            throw new RestoreException(_flavor.Code(MySqlErrorNames.BinaryLogApplyFailed), "The binary logs could not be decoded. " + ToolErrors.Describe(decoder.Path, decode));
        }

        var apply = await RunToolAsync(
                client,
                server,
                database: targetSchema,
                optionFile => [optionFile, "--binary-mode", "--database=" + targetSchema],
                async (input, token) =>
                {
                    var file = File.OpenRead(decoded);
                    await using (file.ConfigureAwait(false))
                    {
                        await file.CopyToAsync(input, token).ConfigureAwait(false);
                    }
                },
                async (output, token) => await output.CopyToAsync(Stream.Null, token).ConfigureAwait(false),
                RunTimeoutOverride ?? settings.RunTimeout,
                cancellationToken)
            .ConfigureAwait(false);
        if (apply.TimedOut || apply.ExitCode != 0)
        {
            throw new RestoreException(_flavor.Code(MySqlErrorNames.BinaryLogApplyFailed), "The binary logs could not be applied. " + ToolErrors.Describe(client.Path, apply));
        }

        LogBinaryLogsApplied(_flavor.EngineId, targetSchema, ordered.Count, stop?.File, stop?.Position);
    }

    private static IEnumerable<BinaryLogEvent> ScanAll(IReadOnlyList<string> files)
    {
        foreach (var file in files)
        {
            using var stream = File.OpenRead(file);
            foreach (var e in BinaryLogScanner.Events(Path.GetFileName(file), stream))
            {
                yield return e;
            }
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "{Engine}: copied {Count} binary log files for {Schema}, from {StartFile} to {EndFile}.")]
    private partial void LogBinaryLogsCopied(string engine, string schema, int count, string startFile, string endFile);

    [LoggerMessage(Level = LogLevel.Information, Message = "{Engine}: applied {Count} binary log files to {Schema}; stopped at {StopFile} {StopPosition}.")]
    private partial void LogBinaryLogsApplied(string engine, string schema, int count, string? stopFile, long? stopPosition);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The binary log work folder {Path} could not be removed.")]
    private partial void LogWorkDirectoryLeft(Exception exception, string path);
}
