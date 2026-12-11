using System.Globalization;
using Laganor.Core.Configuration;
using Laganor.Core.Engines;
using Laganor.Core.Platform;
using Laganor.Core.Restore;
using Laganor.Core.Staging;
using Laganor.Engines.PostgreSql.Archive;
using Laganor.Engines.PostgreSql.Physical;
using Laganor.Engines.PostgreSql.Tools;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace Laganor.Engines.PostgreSql;

public sealed partial class PostgreSqlBackupService : IPostgreSqlBackup
{
    public const string PartialPrefix = "laganor-partial-";
    public const string ListFilePrefix = "laganor-list-";
    public const string AliasPrefix = "laganor-restore-";
    public const int MaxCollectedErrors = 100;
    public const int CompressionSinceMajor = 16;
    public static readonly TimeSpan ProgressInterval = TimeSpan.FromMilliseconds(500);
    public static readonly TimeSpan AuxiliaryTimeout = TimeSpan.FromMinutes(30);

    private readonly PostgreSqlConnectionFactory _connections;
    private readonly IClientToolLocator _tools;
    private readonly IToolProcessRunner _runner;
    private readonly IDataDirectoryHardening _hardening;
    private readonly TimeProvider _time;
    private readonly ILogger<PostgreSqlBackupService> _logger;

    public PostgreSqlBackupService(
        PostgreSqlConnectionFactory connections,
        IClientToolLocator tools,
        IToolProcessRunner runner,
        IDataDirectoryHardening hardening,
        TimeProvider time,
        ILogger<PostgreSqlBackupService> logger)
    {
        _connections = connections;
        _tools = tools;
        _runner = runner;
        _hardening = hardening;
        _time = time;
        _logger = logger;
    }

    public static bool IsGlobalsArtifact(string path)
        => Path.GetFileName(path).EndsWith(PostgreSqlEngine.GlobalsExtension, StringComparison.Ordinal);

    public async Task<BackupArtifact> BackupAsync(
        BackupRequest request,
        IProgress<int>? percent = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        switch (request.Method)
        {
            case { Kind: BackupKind.Full, Unit: BackupUnit.Instance }:
                return await BackupInstanceAsync(request, percent, cancellationToken).ConfigureAwait(false);
            case { Kind: BackupKind.Log, Unit: BackupUnit.Instance }:
                return await BackupWalAsync(request, percent, cancellationToken).ConfigureAwait(false);
        }

        var globals = request.Method is { Kind: BackupKind.Full, Unit: BackupUnit.Globals };
        if (!globals && request.Method is not { Kind: BackupKind.Full, Unit: BackupUnit.Database })
        {
            throw new EngineOperationException(
                EngineErrorCodes.CapabilityNotSupported,
                $"PostgreSQL backups support full database and globals backups only, not {request.Method.Kind} of {request.Method.Unit}.");
        }

        if (!globals)
        {
            PostgreSqlStatements.ValidateIdentifier(request.Database);
        }

        var server = request.Server;
        var settings = PostgreSqlSettings.From(server);
        var database = globals ? settings.MaintenanceDatabase : request.Database;
        var (info, estimate, largeObjects) = await ProbeSourceAsync(server, database, globals, cancellationToken).ConfigureAwait(false);
        var tools = await RequireToolsAsync(settings, info.Major, cancellationToken).ConfigureAwait(false);

        Directory.CreateDirectory(request.Staging.AgentDirectory);
        var agentPath = request.AgentPath;
        var partialName = PartialPrefix + Guid.NewGuid().ToString("N");
        var partialPath = Path.Combine(request.Staging.AgentDirectory, partialName);
        var metadata = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [PostgreSqlMetadataKeys.ServerVersion] = info.Version,
            [PostgreSqlMetadataKeys.DumpVersion] = tools.Version.Text,
            [PostgreSqlMetadataKeys.FromStandby] = EngineSettingValues.Format(info.IsStandby),
        };
        var compressed = false;

        try
        {
            if (globals)
            {
                var omitPasswords = settings.RolePasswords == RolePasswordMode.Omit
                                    || (settings.RolePasswords == RolePasswordMode.Auto && !info.CanReadPasswordHashes);
                if (omitPasswords)
                {
                    LogRolePasswordsOmitted(server.DisplayName);
                }

                LogGlobalsStarting(server.DisplayName, tools.Version.Text);
                await RunDumpAsync(
                    server, tools, ClientTool.PgDumpAll, GlobalsArguments(partialName, omitPasswords, settings), database, request,
                    estimate, partialPath, settings, percent, cancellationToken).ConfigureAwait(false);
                File.Move(partialPath, agentPath, overwrite: true);
                var script = await GlobalsScript.ReadAsync(agentPath, cancellationToken).ConfigureAwait(false);
                metadata[PostgreSqlMetadataKeys.Format] = PostgreSqlMetadataKeys.GlobalsFormat;
                metadata[PostgreSqlMetadataKeys.RolePasswords] = omitPasswords
                    ? PostgreSqlMetadataKeys.RolePasswordsOmitted
                    : PostgreSqlMetadataKeys.RolePasswordsIncluded;
                metadata[PostgreSqlMetadataKeys.Roles] = Format(script.Roles);
                metadata[PostgreSqlMetadataKeys.Tablespaces] = Format(script.Tablespaces);
            }
            else
            {
                var compression = CompressionArgument(request.Compression, settings, tools.Version.Major);
                LogBackupStarting(server.DisplayName, request.Database, tools.Version.Text);
                try
                {
                    await RunDumpAsync(
                        server, tools, ClientTool.PgDump, DumpArguments(partialName, compression, settings), database, request,
                        estimate, partialPath, settings, percent, cancellationToken).ConfigureAwait(false);
                }
                catch (EngineOperationException ex) when (ex.Code == PostgreSqlErrorCodes.CompressionUnsupported
                                                          && settings.DumpCompression is DumpCompressionMethod.Lz4 or DumpCompressionMethod.Zstd)
                {
                    LogCompressionFallback(server.DisplayName, request.Database, settings.DumpCompression);
                    compression = null;
                    await RunDumpAsync(
                        server, tools, ClientTool.PgDump, DumpArguments(partialName, compression, settings), database, request,
                        estimate, partialPath, settings, percent, cancellationToken).ConfigureAwait(false);
                }

                compressed = compression is not null;
                var toc = await ListArchiveAsync(tools, partialPath, cancellationToken).ConfigureAwait(false);
                File.Move(partialPath, agentPath, overwrite: true);
                metadata[PostgreSqlMetadataKeys.Format] = PostgreSqlMetadataKeys.CustomFormat;
                metadata[PostgreSqlMetadataKeys.ArchiveVersion] = toc.ArchiveVersion ?? "";
                metadata[PostgreSqlMetadataKeys.TocEntries] = Format(toc.ObjectCount);
                metadata[PostgreSqlMetadataKeys.Compression] = toc.Compression ?? "";
                metadata[PostgreSqlMetadataKeys.Extensions] = string.Join(',', toc.Extensions);
                metadata[PostgreSqlMetadataKeys.LargeObjects] = Format(largeObjects);
                metadata[PostgreSqlMetadataKeys.Encoding] = await ReadEncodingAsync(server, database, cancellationToken).ConfigureAwait(false);
            }
        }
        catch
        {
            TryDelete(partialPath);
            TryDelete(agentPath);
            throw;
        }

        var size = new FileInfo(agentPath).Length;
        request.BytesWritten?.Report(size);
        percent?.Report(100);
        return new BackupArtifact(agentPath) { Metadata = metadata, Compressed = compressed };
    }

    public async Task VerifyAsync(StagedArtifact artifact, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(artifact);
        if (IsGlobalsArtifact(artifact.Path))
        {
            await GlobalsScript.ReadAsync(artifact.Path, cancellationToken).ConfigureAwait(false);
            return;
        }

        if (PhysicalNames.IsInstanceArtifact(artifact.Path) || PhysicalNames.IsWalArtifact(artifact.Path))
        {
            await VerifyPhysicalAsync(artifact, cancellationToken).ConfigureAwait(false);
            return;
        }

        var settings = PostgreSqlSettings.From(artifact.Server);
        await ReadArchiveAsync(artifact.Path, settings.ClientToolsPaths, cancellationToken).ConfigureAwait(false);
    }

    public async Task<ArchiveToc> ReadArchiveAsync(
        string path,
        IReadOnlyList<string> clientToolsPaths,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentNullException.ThrowIfNull(clientToolsPaths);
        var installed = await _tools.DiscoverAsync(clientToolsPaths, cancellationToken).ConfigureAwait(false);
        var newest = installed.MaxBy(t => t.Version.Rank)
                     ?? throw new EngineOperationException(
                         PostgreSqlErrorCodes.ClientToolsNotFound,
                         "No PostgreSQL client tools (pg_dump, pg_dumpall, pg_restore, psql) were found.");
        return await ListArchiveAsync(newest, path, cancellationToken).ConfigureAwait(false);
    }

    public async Task RestoreAsNewDatabaseAsync(
        StagedArtifact artifact,
        string newDatabaseName,
        IProgress<int>? percent = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(artifact);
        if (IsGlobalsArtifact(artifact.Path))
        {
            throw new RestoreException(
                PostgreSqlErrorCodes.GlobalsNotADatabase,
                "This artifact holds the roles and tablespaces of the cluster, not a database; restore it as globals instead.");
        }

        var options = PostgreSqlRestoreOptions.From(PostgreSqlSettings.From(artifact.Server));
        var result = await RestoreDatabaseAsync(artifact, newDatabaseName, options, percent, cancellationToken).ConfigureAwait(false);
        if (!result.Succeeded)
        {
            throw new RestoreException(
                PostgreSqlErrorCodes.RestoreCompletedWithErrors,
                $"Database '{newDatabaseName}' was restored, but pg_restore reported {result.ErrorCount} error(s): {string.Join(" | ", result.Errors.Take(10))}");
        }
    }

    public async Task<PostgreSqlRestoreResult> RestoreDatabaseAsync(
        StagedArtifact artifact,
        string newDatabaseName,
        PostgreSqlRestoreOptions options,
        IProgress<int>? percent = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(artifact);
        ArgumentNullException.ThrowIfNull(options);
        PostgreSqlStatements.ValidateIdentifier(newDatabaseName);
        if (IsGlobalsArtifact(artifact.Path))
        {
            throw new RestoreException(
                PostgreSqlErrorCodes.GlobalsNotADatabase,
                "This artifact holds the roles and tablespaces of the cluster, not a database; restore it as globals instead.");
        }

        var server = artifact.Server;
        var settings = PostgreSqlSettings.From(server);
        var installed = await _tools.DiscoverAsync(settings.ClientToolsPaths, cancellationToken).ConfigureAwait(false);
        var newest = installed.MaxBy(t => t.Version.Rank)
                     ?? throw new RestoreException(
                         PostgreSqlErrorCodes.ClientToolsNotFound,
                         "No PostgreSQL client tools (pg_dump, pg_dumpall, pg_restore, psql) were found.");

        using var alias = ArchiveAlias.Create(artifact.Path);
        var toc = await ListArchiveAsync(newest, alias.Path, cancellationToken).ConfigureAwait(false);

        var maintenance = await _connections.OpenAsync(server, cancellationToken: cancellationToken).ConfigureAwait(false);
        string? owner;
        DatabaseDefinition definition;
        ClientToolSet tools;
        int targetMajor;
        await using (maintenance.ConfigureAwait(false))
        {
            var info = await PostgreSqlCatalog.ReadServerInfoAsync(maintenance, cancellationToken).ConfigureAwait(false);
            RequireSupported(info);
            targetMajor = info.Major;
            if (await ExistsAsync(maintenance, PostgreSqlStatements.DatabaseExists, newDatabaseName, cancellationToken).ConfigureAwait(false))
            {
                throw new RestoreException(
                    RestoreFailures.TargetDatabaseExists,
                    $"Database '{newDatabaseName}' already exists; restores only create new databases.");
            }

            var required = Math.Max(info.Major, toc.DumpMajor ?? 0);
            var selection = ClientToolLocator.Select(installed, required);
            tools = selection.Selected ?? throw ToolsUnavailable(selection, asRestore: true);

            var missing = await MissingExtensionsAsync(maintenance, toc.Extensions, cancellationToken).ConfigureAwait(false);
            if (missing.Count > 0)
            {
                throw new RestoreException(
                    PostgreSqlErrorCodes.ExtensionsMissing,
                    $"The backup uses extensions that are not available on the target server: {string.Join(", ", missing)}. Install them on the target first.");
            }

            definition = await ReadDefinitionAsync(tools, alias.Path, toc, cancellationToken).ConfigureAwait(false);
            owner = await ChooseOwnerAsync(maintenance, info, definition.Owner, options, cancellationToken).ConfigureAwait(false);
            string statement;
            try
            {
                statement = definition.CreateStatement(newDatabaseName, owner, info.Major);
            }
            catch (NotSupportedException ex)
            {
                throw new RestoreException(PostgreSqlErrorCodes.LocaleUnavailable, ex.Message, ex);
            }

            await CreateDatabaseAsync(maintenance, statement, cancellationToken).ConfigureAwait(false);
        }

        LogRestoreStarting(server.DisplayName, newDatabaseName, tools.Version.Text);
        var errors = new List<string>();
        var errorCount = 0;
        var toleratedCount = 0;
        var processed = 0;
        var restoreOptions = RestoreSettingTolerance.Applies(targetMajor) ? options with { ExitOnError = false } : options;
        ToolResult result;
        try
        {
            var parameters = _connections.Describe(server, database: newDatabaseName);
            using var files = ToolConnectionFiles.Create(parameters, _hardening);
            result = await _runner.RunAsync(
                new ToolInvocation(tools.PathOf(ClientTool.PgRestore), RestoreArguments(alias.FileName, restoreOptions))
                {
                    WorkingDirectory = alias.Directory,
                    Environment = files.Environment,
                    StandardErrorLine = line =>
                    {
                        if (IsProgressLine(line))
                        {
                            var done = Interlocked.Increment(ref processed);
                            if (toc.ObjectCount > 0)
                            {
                                percent?.Report((int)Math.Clamp(done * 100L / toc.ObjectCount, 0, 99));
                            }
                        }
                        else if (ToolFailures.IsErrorLine(line) && !line.Contains("errors ignored on restore", StringComparison.Ordinal))
                        {
                            lock (errors)
                            {
                                if (RestoreSettingTolerance.IsTolerated(line, targetMajor))
                                {
                                    toleratedCount++;
                                }
                                else
                                {
                                    errorCount++;
                                    if (errors.Count < MaxCollectedErrors)
                                    {
                                        errors.Add(line.Trim());
                                    }
                                }
                            }
                        }
                    },
                },
                cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            await TryDropDatabaseAsync(server, newDatabaseName).ConfigureAwait(false);
            throw;
        }

        if (RestoreFailed(result.TimedOut, result.ExitCode, options.ExitOnError, errorCount, toleratedCount))
        {
            await TryDropDatabaseAsync(server, newDatabaseName).ConfigureAwait(false);
            var failure = ToolFailures.ToException("pg_restore", result, PostgreSqlErrorCodes.RestoreFailed);
            throw new RestoreException(failure.Code, failure.Message, failure);
        }

        percent?.Report(100);
        string[] collected;
        lock (errors)
        {
            collected = [.. errors];
        }

        if (errorCount > 0)
        {
            LogRestoreErrors(server.DisplayName, newDatabaseName, errorCount);
        }

        return new PostgreSqlRestoreResult(newDatabaseName)
        {
            Owner = owner,
            OriginalOwner = definition.Owner,
            ErrorCount = errorCount,
            Errors = collected,
            Archive = toc,
        };
    }

    public async Task<GlobalsRestoreResult> RestoreGlobalsAsync(
        StagedArtifact artifact,
        bool stopOnError = false,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(artifact);
        if (!IsGlobalsArtifact(artifact.Path))
        {
            throw new RestoreException(
                RestoreFailures.ArtifactNotSupported,
                "Only a globals artifact can be restored as globals.");
        }

        var script = await GlobalsScript.ReadAsync(artifact.Path, cancellationToken).ConfigureAwait(false);
        var server = artifact.Server;
        var settings = PostgreSqlSettings.From(server);
        PostgreSqlServerInfo info;
        var connection = await _connections.OpenAsync(server, cancellationToken: cancellationToken).ConfigureAwait(false);
        await using (connection.ConfigureAwait(false))
        {
            info = await PostgreSqlCatalog.ReadServerInfoAsync(connection, cancellationToken).ConfigureAwait(false);
        }

        RequireSupported(info);
        var tools = await RequireToolsAsync(settings, info.Major, cancellationToken).ConfigureAwait(false);
        LogGlobalsRestoreStarting(server.DisplayName, script.Roles, script.Tablespaces);

        using var alias = ArchiveAlias.Create(artifact.Path);
        var errors = new List<string>();
        var errorCount = 0;
        var existing = 0;
        var parameters = _connections.Describe(server);
        using var files = ToolConnectionFiles.Create(parameters, _hardening);
        var result = await _runner.RunAsync(
            new ToolInvocation(
                tools.PathOf(ClientTool.Psql),
                ["--no-psqlrc", "--no-password", "--quiet", "--set=ON_ERROR_STOP=" + (stopOnError ? "1" : "0"), "--file=" + alias.FileName, "--dbname=service=" + ToolConnectionFiles.ServiceName])
            {
                WorkingDirectory = alias.Directory,
                Environment = files.Environment,
                Timeout = AuxiliaryTimeout,
                StandardErrorLine = line =>
                {
                    if (!line.Contains("ERROR:", StringComparison.Ordinal))
                    {
                        return;
                    }

                    lock (errors)
                    {
                        errorCount++;
                        if (line.Contains("already exists", StringComparison.Ordinal))
                        {
                            existing++;
                        }

                        if (errors.Count < MaxCollectedErrors)
                        {
                            errors.Add(line.Trim());
                        }
                    }
                },
            },
            cancellationToken).ConfigureAwait(false);

        if (result.TimedOut || (result.ExitCode != 0 && errorCount == 0))
        {
            var failure = ToolFailures.ToException("psql", result, PostgreSqlErrorCodes.RestoreFailed);
            throw new RestoreException(failure.Code, failure.Message, failure);
        }

        lock (errors)
        {
            return new GlobalsRestoreResult
            {
                ErrorCount = errorCount,
                AlreadyExisted = existing,
                Errors = [.. errors],
                Script = script,
            };
        }
    }

    internal static IReadOnlyList<string> DumpArguments(string fileName, string? compression, PostgreSqlSettings settings)
    {
        var arguments = new List<string> { "--format=custom", "--no-password", "--file=" + fileName };
        if (compression is not null)
        {
            arguments.Add("--compress=" + compression);
        }

        if (settings.LockWaitTimeoutSeconds > 0)
        {
            arguments.Add("--lock-wait-timeout=" + Format(settings.LockWaitTimeoutSeconds * 1000L));
        }

        arguments.Add("--dbname=service=" + ToolConnectionFiles.ServiceName);
        return arguments;
    }

    internal static IReadOnlyList<string> GlobalsArguments(string fileName, bool omitRolePasswords, PostgreSqlSettings settings)
    {
        var arguments = new List<string> { "--globals-only", "--no-password", "--file=" + fileName };
        if (omitRolePasswords)
        {
            arguments.Add("--no-role-passwords");
        }

        arguments.Add("--database=" + settings.MaintenanceDatabase);
        arguments.Add("--dbname=service=" + ToolConnectionFiles.ServiceName);
        return arguments;
    }

    internal static bool RestoreFailed(bool timedOut, int exitCode, bool exitOnError, int errorCount, int toleratedCount)
        => timedOut || (exitCode != 0 && (errorCount > 0 ? exitOnError : toleratedCount == 0));

    internal static IReadOnlyList<string> RestoreArguments(string fileName, PostgreSqlRestoreOptions options)
    {
        var arguments = new List<string> { "--dbname=service=" + ToolConnectionFiles.ServiceName, "--no-password", "--verbose" };
        if (options.Jobs > 1)
        {
            arguments.Add("--jobs=" + Format(options.Jobs));
        }

        if (options.NoOwner)
        {
            arguments.Add("--no-owner");
        }

        if (options.NoPrivileges)
        {
            arguments.Add("--no-privileges");
        }

        if (options.ExitOnError)
        {
            arguments.Add("--exit-on-error");
        }

        arguments.Add(fileName);
        return arguments;
    }

    internal static string? CompressionArgument(bool compress, PostgreSqlSettings settings, int toolMajor)
    {
        if (!compress || settings.DumpCompression == DumpCompressionMethod.None)
        {
            return "0";
        }

        var level = settings.DumpCompressionLevel;
        switch (settings.DumpCompression)
        {
            case DumpCompressionMethod.Gzip:
                if (level > 9)
                {
                    throw InvalidLevel(settings, 9);
                }

                return level < 0 ? null : Format(level);
            case DumpCompressionMethod.Lz4:
            case DumpCompressionMethod.Zstd:
                if (toolMajor < CompressionSinceMajor)
                {
                    throw new EngineOperationException(
                        PostgreSqlErrorCodes.CompressionUnsupported,
                        $"{settings.DumpCompression} compression needs pg_dump {CompressionSinceMajor} or later; the selected pg_dump is version {toolMajor}.");
                }

                var maximum = settings.DumpCompression == DumpCompressionMethod.Lz4 ? 12 : 22;
                if (level > maximum)
                {
                    throw InvalidLevel(settings, maximum);
                }

                var method = settings.DumpCompression.ToString().ToLowerInvariant();
                return level < 1 ? method : method + ":" + Format(level);
            default:
                return null;
        }
    }

    internal static bool IsProgressLine(string line)
        => line.StartsWith("pg_restore: creating ", StringComparison.Ordinal)
           || line.StartsWith("pg_restore: processing data for table", StringComparison.Ordinal)
           || line.StartsWith("pg_restore: processing item", StringComparison.Ordinal)
           || line.StartsWith("pg_restore: executing ", StringComparison.Ordinal)
           || line.StartsWith("pg_restore: restoring large object", StringComparison.Ordinal);

    private static EngineOperationException InvalidLevel(PostgreSqlSettings settings, int maximum)
        => new(
            EngineErrorCodes.InvalidSetting,
            $"Engine setting '{PostgreSqlSettings.DumpCompressionLevelKey}' is {settings.DumpCompressionLevel}, but {settings.DumpCompression} accepts at most {maximum}.");

    private async Task RunDumpAsync(
        ServerProfile server,
        ClientToolSet tools,
        ClientTool tool,
        IReadOnlyList<string> arguments,
        string database,
        BackupRequest request,
        long estimate,
        string partialPath,
        PostgreSqlSettings settings,
        IProgress<int>? percent,
        CancellationToken cancellationToken)
    {
        var parameters = _connections.Describe(server, database: database);
        using var files = ToolConnectionFiles.Create(parameters, _hardening);
        var result = await _runner.RunAsync(
            new ToolInvocation(tools.PathOf(tool), arguments)
            {
                WorkingDirectory = request.Staging.AgentDirectory,
                Environment = files.Environment,
                Timeout = settings.BackupTimeoutSeconds > 0 ? TimeSpan.FromSeconds(settings.BackupTimeoutSeconds) : null,
                WhileRunning = token => ReportProgressAsync(partialPath, estimate, request.BytesWritten, percent, token),
            },
            cancellationToken).ConfigureAwait(false);
        if (!result.Succeeded)
        {
            TryDelete(partialPath);
            throw ToolFailures.ToException(ClientToolSet.ExecutableName(tool), result);
        }

        if (!File.Exists(partialPath))
        {
            throw new EngineOperationException(
                PostgreSqlErrorCodes.StagingWriteFailed,
                $"{ClientToolSet.ExecutableName(tool)} reported success but wrote no file.");
        }
    }

    private async Task ReportProgressAsync(
        string path,
        long estimate,
        IProgress<long>? bytesWritten,
        IProgress<int>? percent,
        CancellationToken cancellationToken)
    {
        var last = -1L;
        while (!cancellationToken.IsCancellationRequested)
        {
            await Task.Delay(ProgressInterval, _time, cancellationToken).ConfigureAwait(false);
            long size;
            try
            {
                var file = new FileInfo(path);
                if (!file.Exists)
                {
                    continue;
                }

                size = file.Length;
            }
            catch (IOException)
            {
                continue;
            }

            if (size == last)
            {
                continue;
            }

            last = size;
            bytesWritten?.Report(size);
            if (estimate > 0)
            {
                percent?.Report((int)Math.Clamp(size * 100 / estimate, 0, 99));
            }
        }
    }

    private async Task<ArchiveToc> ListArchiveAsync(ClientToolSet tools, string path, CancellationToken cancellationToken)
    {
        var lines = new List<string>();
        var full = Path.GetFullPath(path);
        var result = await _runner.RunAsync(
            new ToolInvocation(tools.PathOf(ClientTool.PgRestore), ["--list", "--create", Path.GetFileName(full)])
            {
                WorkingDirectory = Path.GetDirectoryName(full),
                Environment = ToolEnvironment(),
                Timeout = AuxiliaryTimeout,
                StandardOutputLine = line =>
                {
                    lock (lines)
                    {
                        lines.Add(line);
                    }
                },
            },
            cancellationToken).ConfigureAwait(false);
        if (!result.Succeeded)
        {
            throw ToolFailures.ToException("pg_restore --list", result, PostgreSqlErrorCodes.ArchiveUnreadable);
        }

        ArchiveToc toc;
        lock (lines)
        {
            toc = ArchiveToc.Parse(lines);
        }

        if (toc.Entries == 0 || !string.Equals(toc.Format, "CUSTOM", StringComparison.OrdinalIgnoreCase))
        {
            throw new EngineOperationException(
                PostgreSqlErrorCodes.ArchiveUnreadable,
                "pg_restore could not read a table of contents from the archive.");
        }

        return toc;
    }

    private async Task<DatabaseDefinition> ReadDefinitionAsync(
        ClientToolSet tools,
        string archivePath,
        ArchiveToc toc,
        CancellationToken cancellationToken)
    {
        if (toc.DatabaseEntryId is not { } entry)
        {
            throw new RestoreException(PostgreSqlErrorCodes.ArchiveUnreadable, "The archive has no DATABASE entry to take the encoding and locale from.");
        }

        var directory = Path.GetDirectoryName(Path.GetFullPath(archivePath))!;
        var listName = ListFilePrefix + Guid.NewGuid().ToString("N");
        var listPath = Path.Combine(directory, listName);
        await File.WriteAllTextAsync(listPath, Format(entry) + ";\n", cancellationToken).ConfigureAwait(false);
        try
        {
            var lines = new List<string>();
            var result = await _runner.RunAsync(
                new ToolInvocation(
                    tools.PathOf(ClientTool.PgRestore),
                    ["--create", "--schema-only", "--use-list=" + listName, "--file=-", Path.GetFileName(archivePath)])
                {
                    WorkingDirectory = directory,
                    Environment = ToolEnvironment(),
                    Timeout = AuxiliaryTimeout,
                    StandardOutputLine = line =>
                    {
                        lock (lines)
                        {
                            lines.Add(line);
                        }
                    },
                },
                cancellationToken).ConfigureAwait(false);
            if (!result.Succeeded)
            {
                var failure = ToolFailures.ToException("pg_restore", result, PostgreSqlErrorCodes.ArchiveUnreadable);
                throw new RestoreException(failure.Code, failure.Message, failure);
            }

            lock (lines)
            {
                try
                {
                    return DatabaseDefinition.Parse(lines);
                }
                catch (FormatException ex)
                {
                    throw new RestoreException(PostgreSqlErrorCodes.ArchiveUnreadable, ex.Message, ex);
                }
            }
        }
        finally
        {
            TryDelete(listPath);
        }
    }

    private static async Task<string?> ChooseOwnerAsync(
        NpgsqlConnection connection,
        PostgreSqlServerInfo info,
        string? originalOwner,
        PostgreSqlRestoreOptions options,
        CancellationToken cancellationToken)
    {
        if (options.NoOwner || string.IsNullOrEmpty(originalOwner))
        {
            return null;
        }

        if (!await ExistsAsync(connection, PostgreSqlStatements.RoleExists, originalOwner, cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        if (info.IsSuperuser || string.Equals(info.CurrentUser, originalOwner, StringComparison.Ordinal))
        {
            return originalOwner;
        }

        var command = new NpgsqlCommand(PostgreSqlStatements.CanSetRole, connection);
        await using (command.ConfigureAwait(false))
        {
            command.Parameters.AddWithValue(originalOwner);
            return await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is true ? originalOwner : null;
        }
    }

    private static async Task CreateDatabaseAsync(NpgsqlConnection connection, string statement, CancellationToken cancellationToken)
    {
        try
        {
            var command = new NpgsqlCommand(statement, connection) { CommandTimeout = 0 };
            await using (command.ConfigureAwait(false))
            {
                await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }
        }
        catch (PostgresException ex) when (ex.SqlState == PostgreSqlErrors.DuplicateDatabase)
        {
            throw new RestoreException(RestoreFailures.TargetDatabaseExists, ex.MessageText, ex);
        }
        catch (PostgresException ex) when (ex.SqlState == PostgreSqlErrors.InvalidParameterValue
                                           || ex.MessageText.Contains("locale", StringComparison.OrdinalIgnoreCase)
                                           || ex.MessageText.Contains("collation", StringComparison.OrdinalIgnoreCase))
        {
            throw new RestoreException(PostgreSqlErrorCodes.LocaleUnavailable, ex.MessageText, ex);
        }
        catch (PostgresException ex)
        {
            throw new RestoreException(PostgreSqlErrors.CodeOf(ex), ex.MessageText, ex);
        }
    }

    private static async Task<List<string>> MissingExtensionsAsync(
        NpgsqlConnection connection,
        IReadOnlyList<string> required,
        CancellationToken cancellationToken)
    {
        if (required.Count == 0)
        {
            return [];
        }

        var available = new HashSet<string>(StringComparer.Ordinal);
        var command = new NpgsqlCommand(PostgreSqlStatements.AvailableExtensions, connection);
        await using (command.ConfigureAwait(false))
        {
            var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            await using (reader.ConfigureAwait(false))
            {
                while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    available.Add(reader.GetString(0));
                }
            }
        }

        return [.. required.Where(e => !available.Contains(e)).Order(StringComparer.Ordinal)];
    }

    private static async Task<bool> ExistsAsync(NpgsqlConnection connection, string sql, string value, CancellationToken cancellationToken)
    {
        var command = new NpgsqlCommand(sql, connection);
        await using (command.ConfigureAwait(false))
        {
            command.Parameters.AddWithValue(value);
            return await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is not (null or DBNull);
        }
    }

    private async Task TryDropDatabaseAsync(ServerProfile server, string database)
    {
        try
        {
            var connection = await _connections.OpenAsync(server, cancellationToken: CancellationToken.None).ConfigureAwait(false);
            await using (connection.ConfigureAwait(false))
            {
                var terminate = new NpgsqlCommand(PostgreSqlStatements.TerminateConnections, connection);
                await using (terminate.ConfigureAwait(false))
                {
                    terminate.Parameters.AddWithValue(database);
                    await terminate.ExecuteNonQueryAsync(CancellationToken.None).ConfigureAwait(false);
                }

                var drop = new NpgsqlCommand("DROP DATABASE IF EXISTS " + PostgreSqlStatements.QuoteIdentifier(database), connection);
                await using (drop.ConfigureAwait(false))
                {
                    await drop.ExecuteNonQueryAsync(CancellationToken.None).ConfigureAwait(false);
                }
            }
        }
        catch (Exception ex) when (ex is PostgresException or NpgsqlException or EngineOperationException)
        {
            LogDropFailed(ex, server.DisplayName, database);
        }
    }

    private async Task<(PostgreSqlServerInfo Info, long Estimate, long LargeObjects)> ProbeSourceAsync(
        ServerProfile server,
        string database,
        bool globals,
        CancellationToken cancellationToken)
    {
        var connection = await _connections.OpenAsync(server, database: database, cancellationToken: cancellationToken).ConfigureAwait(false);
        await using (connection.ConfigureAwait(false))
        {
            var info = await PostgreSqlCatalog.ReadServerInfoAsync(connection, cancellationToken).ConfigureAwait(false);
            RequireSupported(info);
            if (globals)
            {
                return (info, 0, 0);
            }

            try
            {
                var command = new NpgsqlCommand(
                    "SELECT pg_database_size(current_database()), (" + PostgreSqlStatements.LargeObjectCount + ")",
                    connection);
                await using (command.ConfigureAwait(false))
                {
                    var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                    await using (reader.ConfigureAwait(false))
                    {
                        await reader.ReadAsync(cancellationToken).ConfigureAwait(false);
                        return (info, reader.GetInt64(0), reader.GetInt64(1));
                    }
                }
            }
            catch (PostgresException ex)
            {
                throw PostgreSqlErrors.Translate(ex);
            }
        }
    }

    private async Task<string> ReadEncodingAsync(ServerProfile server, string database, CancellationToken cancellationToken)
    {
        var connection = await _connections.OpenAsync(server, database: database, cancellationToken: cancellationToken).ConfigureAwait(false);
        await using (connection.ConfigureAwait(false))
        {
            var command = new NpgsqlCommand("SELECT pg_encoding_to_char(encoding)::text FROM pg_database WHERE datname = current_database()", connection);
            await using (command.ConfigureAwait(false))
            {
                return await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) as string ?? "";
            }
        }
    }

    private async Task<ClientToolSet> RequireToolsAsync(PostgreSqlSettings settings, int serverMajor, CancellationToken cancellationToken)
    {
        var selection = await _tools.SelectAsync(settings.ClientToolsPaths, serverMajor, cancellationToken).ConfigureAwait(false);
        return selection.Selected ?? throw ToolsUnavailable(selection, asRestore: false);
    }

    private static Exception ToolsUnavailable(ToolSelection selection, bool asRestore)
    {
        var code = selection.Installed.Count == 0 ? PostgreSqlErrorCodes.ClientToolsNotFound : PostgreSqlErrorCodes.ClientToolsTooOld;
        var message = selection.Installed.Count == 0
            ? $"No PostgreSQL client tools were found. Install the PostgreSQL {selection.RequiredMajor} client tools (or newer) or set '{PostgreSqlSettings.ClientToolsPathKey}'."
            : $"The newest PostgreSQL client tools found are version {selection.NewestInstalled!.Version}, but major version {selection.RequiredMajor} or newer is required. Install the PostgreSQL {selection.RequiredMajor} client tools.";
        return asRestore ? new RestoreException(code, message) : new EngineOperationException(code, message);
    }

    private static void RequireSupported(PostgreSqlServerInfo info)
    {
        if (!info.IsSupportedVersion)
        {
            throw new EngineOperationException(
                PostgreSqlErrorCodes.ServerVersionUnsupported,
                $"PostgreSQL {info.Version} is not supported; Laganor supports PostgreSQL {PostgreSqlServerInfo.SupportedRange}.");
        }
    }

    private static Dictionary<string, string> ToolEnvironment() => new(StringComparer.Ordinal)
    {
        ["LC_ALL"] = "C",
        ["LC_MESSAGES"] = "C",
        ["LANGUAGE"] = "C",
    };

    private static string Format(long value) => value.ToString(CultureInfo.InvariantCulture);

    internal static void TryDelete(string path)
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

    [LoggerMessage(Level = LogLevel.Information, Message = "Dumping database {Database} on {Server} with pg_dump {ToolVersion}.")]
    private partial void LogBackupStarting(string server, string database, string toolVersion);

    [LoggerMessage(Level = LogLevel.Information, Message = "Dumping roles and tablespaces of {Server} with pg_dumpall {ToolVersion}.")]
    private partial void LogGlobalsStarting(string server, string toolVersion);

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "The role used for {Server} cannot read password hashes; roles are backed up without their passwords.")]
    private partial void LogRolePasswordsOmitted(string server);

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "pg_dump on {Server} cannot use {Method} compression; dumping {Database} with gzip instead.")]
    private partial void LogCompressionFallback(string server, string database, DumpCompressionMethod method);

    [LoggerMessage(Level = LogLevel.Information, Message = "Restoring a dump on {Server} as new database {Database} with pg_restore {ToolVersion}.")]
    private partial void LogRestoreStarting(string server, string database, string toolVersion);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Restoring {Database} on {Server} finished with {Errors} ignored error(s).")]
    private partial void LogRestoreErrors(string server, string database, int errors);

    [LoggerMessage(Level = LogLevel.Information, Message = "Restoring globals on {Server}: {Roles} role(s), {Tablespaces} tablespace(s).")]
    private partial void LogGlobalsRestoreStarting(string server, int roles, int tablespaces);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The partially restored database {Database} on {Server} could not be dropped.")]
    private partial void LogDropFailed(Exception exception, string server, string database);

    private sealed class ArchiveAlias : IDisposable
    {
        private readonly string? _originalPath;

        private ArchiveAlias(string path, string? originalPath)
        {
            Path = path;
            _originalPath = originalPath;
        }

        public string Path { get; }

        public string Directory => System.IO.Path.GetDirectoryName(Path)!;

        public string FileName => System.IO.Path.GetFileName(Path);

        public static ArchiveAlias Create(string path)
        {
            var full = System.IO.Path.GetFullPath(path);
            var name = System.IO.Path.GetFileName(full);
            if (name.All(c => c is >= ' ' and <= '~'))
            {
                return new ArchiveAlias(full, null);
            }

            var alias = System.IO.Path.Combine(System.IO.Path.GetDirectoryName(full)!, AliasPrefix + Guid.NewGuid().ToString("N"));
            File.Move(full, alias);
            return new ArchiveAlias(alias, full);
        }

        public void Dispose()
        {
            if (_originalPath is not null && File.Exists(Path))
            {
                File.Move(Path, _originalPath, overwrite: true);
            }
        }
    }
}
