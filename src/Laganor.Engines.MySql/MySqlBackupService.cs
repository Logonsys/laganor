using System.Globalization;
using System.Text;
using Laganor.Core.Catalog;
using Laganor.Core.Configuration;
using Laganor.Core.Engines;
using Laganor.Core.Restore;
using Microsoft.Extensions.Logging;
using MySqlConnector;

namespace Laganor.Engines.MySql;

public enum ExistingAccountHandling
{
    Skip,
    Fail,
}

public sealed record AccountsRestoreOptions
{
    public ExistingAccountHandling ExistingAccounts { get; init; } = ExistingAccountHandling.Skip;

    public IReadOnlyCollection<string>? OnlyAccounts { get; init; }
}

public sealed record AccountRestoreFailure(string Account, string Error);

public sealed record AccountsRestoreResult(
    IReadOnlyList<string> Created,
    IReadOnlyList<string> Skipped,
    IReadOnlyList<AccountRestoreFailure> Failed)
{
    public bool Success => Failed.Count == 0;
}

public sealed record DumpPlan
{
    public required EngineFlavor Flavor { get; init; }

    public required ClientToolIdentity Tool { get; init; }

    public required string Schema { get; init; }

    public ConsistencyMode Consistency { get; init; } = ConsistencyMode.SingleTransaction;

    public bool NoTablespaces { get; init; }

    public bool ColumnStatisticsOff { get; init; }

    public bool CaptureSnapshotPosition { get; init; }

    public bool GtidCommented { get; init; }

    public bool NoData { get; init; }
}

public static class DumpCommand
{
    public static readonly ServerVersion SourceDataSince = new(8, 0, 26);
    public static readonly ServerVersion GtidCommentedSince = new(8, 0, 32);

    public static IReadOnlyList<string> Arguments(DumpPlan plan, string optionFileArgument)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentException.ThrowIfNullOrWhiteSpace(optionFileArgument);

        var arguments = new List<string> { optionFileArgument };
        arguments.Add(plan.Consistency == ConsistencyMode.LockTables ? "--lock-tables" : "--single-transaction");
        arguments.AddRange(["--routines", "--triggers", "--events", "--hex-blob", "--default-character-set=utf8mb4", "--quick"]);
        if (plan.NoTablespaces)
        {
            arguments.Add("--no-tablespaces");
        }

        if (plan.NoData)
        {
            arguments.AddRange(["--no-data", "--skip-routines", "--skip-triggers", "--skip-events"]);
        }

        if (!plan.Flavor.IsMariaDb)
        {
            arguments.Add(plan.GtidCommented && plan.Tool.Version >= GtidCommentedSince ? "--set-gtid-purged=COMMENTED" : "--set-gtid-purged=OFF");
            if (plan.ColumnStatisticsOff)
            {
                arguments.Add("--column-statistics=0");
            }
        }

        if (plan.CaptureSnapshotPosition)
        {
            if (plan.Flavor.IsMariaDb)
            {
                arguments.AddRange(["--master-data=2", "--gtid"]);
            }
            else
            {
                arguments.Add(plan.Tool.Version >= SourceDataSince ? "--source-data=2" : "--master-data=2");
            }
        }

        arguments.Add("--");
        arguments.Add(plan.Schema);
        return arguments;
    }

    public static IReadOnlyList<string> RestoreArguments(string optionFileArgument, bool force = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(optionFileArgument);
        var arguments = new List<string> { optionFileArgument, "--binary-mode", "--batch", "--skip-auto-rehash" };
        if (force)
        {
            arguments.Add("--force");
        }

        return arguments;
    }
}

public sealed partial class MySqlBackupService : IEngineBackup
{
    public const long MinimumPlausibleEstimateBytes = 256L * 1024 * 1024;
    public const double MinimumPlausibleRatio = 0.01;
    public const int MaxListedTables = 50;
    public const string ScratchPrefix = "laganor_verify_";

    private readonly EngineFlavor _flavor;
    private readonly MySqlCatalog _catalog;
    private readonly IClientToolLocator _tools;
    private readonly ClientOptionFileFactory _optionFiles;
    private readonly TimeProvider _time;
    private readonly ILogger _logger;

    public MySqlBackupService(
        EngineFlavor flavor,
        MySqlCatalog catalog,
        IClientToolLocator tools,
        ClientOptionFileFactory optionFiles,
        TimeProvider time,
        ILogger logger)
    {
        ArgumentNullException.ThrowIfNull(flavor);
        ArgumentNullException.ThrowIfNull(catalog);
        _flavor = flavor;
        _catalog = catalog;
        _tools = tools;
        _optionFiles = optionFiles;
        _time = time;
        _logger = logger;
    }

    internal TimeSpan? RunTimeoutOverride { get; set; }

    private MySqlConnectionFactory Connections => _catalog.Connections;

    public async Task<BackupArtifact> BackupAsync(
        BackupRequest request,
        IProgress<int>? percent = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Method is not ({ Kind: BackupKind.Full, Unit: BackupUnit.Database or BackupUnit.Globals } or { Kind: BackupKind.Log, Unit: BackupUnit.Database }))
        {
            throw new EngineOperationException(
                EngineErrorCodes.CapabilityNotSupported,
                $"The '{_flavor.EngineId}' engine takes full logical backups of a schema or of the accounts, and binary log backups of a schema.");
        }

        var path = request.AgentPath;
        try
        {
            return request.Method switch
            {
                { Unit: BackupUnit.Globals } => await BackupAccountsAsync(request, cancellationToken).ConfigureAwait(false),
                { Kind: BackupKind.Log } => await BackupBinaryLogsAsync(request, percent, cancellationToken).ConfigureAwait(false),
                _ => await BackupSchemaAsync(request, percent, cancellationToken).ConfigureAwait(false),
            };
        }
        catch
        {
            DeleteQuietly(path);
            throw;
        }
    }

    public async Task VerifyAsync(StagedArtifact artifact, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(artifact);
        if (IsBinaryLogArtifact(artifact.Metadata, _flavor))
        {
            await VerifyBinaryLogsAsync(artifact.Path, cancellationToken).ConfigureAwait(false);
            return;
        }

        if (IsGlobals(artifact) || await IsAccountsDumpAsync(artifact.Path, cancellationToken).ConfigureAwait(false))
        {
            var document = AccountsDump.Parse(await File.ReadAllTextAsync(artifact.Path, Encoding.UTF8, cancellationToken).ConfigureAwait(false));
            if (!document.Completed)
            {
                throw Error(MySqlErrorNames.DumpIncomplete, "The accounts dump has no completion marker; it is truncated.");
            }

            return;
        }

        var (header, completed) = await DumpInspector.InspectFileAsync(artifact.Path, cancellationToken).ConfigureAwait(false);
        if (!header)
        {
            throw Error(MySqlErrorNames.DumpNotRecognized, $"'{Path.GetFileName(artifact.Path)}' is not a {_flavor.ProductName} dump.");
        }

        if (!completed)
        {
            throw Error(MySqlErrorNames.DumpIncomplete, $"'{Path.GetFileName(artifact.Path)}' does not end with the dump tool's completion marker; it is truncated.");
        }

        if (MySqlSettings.From(artifact.Server).TrialLoad)
        {
            await TrialLoadAsync(artifact, cancellationToken).ConfigureAwait(false);
        }
    }

    public async Task RestoreAsNewDatabaseAsync(
        StagedArtifact artifact,
        string newDatabaseName,
        IProgress<int>? percent = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(artifact);
        if (IsGlobals(artifact) || await IsAccountsDumpAsync(artifact.Path, cancellationToken).ConfigureAwait(false))
        {
            throw Error(
                MySqlErrorNames.GlobalsRestoreIsSeparate,
                "This artifact holds accounts and grants, not a schema; restore it with the separate accounts restore, which must be requested explicitly.");
        }

        if (!MySqlStatements.IsValidSchemaName(newDatabaseName))
        {
            throw Error(MySqlErrorNames.InvalidName, $"'{newDatabaseName}' is not a valid schema name.");
        }

        var metadata = artifact.Metadata;
        await LoadIntoNewSchemaAsync(
                artifact,
                newDatabaseName,
                metadata.GetValueOrDefault(_flavor.Key(MySqlMetadataNames.CharacterSet)),
                metadata.GetValueOrDefault(_flavor.Key(MySqlMetadataNames.Collation)),
                percent,
                dropOnSuccess: false,
                cancellationToken)
            .ConfigureAwait(false);
    }

    internal Task LoadSchemaAsync(StagedArtifact artifact, string schema, IProgress<int>? percent, CancellationToken cancellationToken)
        => LoadIntoNewSchemaAsync(
            artifact,
            schema,
            artifact.Metadata.GetValueOrDefault(_flavor.Key(MySqlMetadataNames.CharacterSet)),
            artifact.Metadata.GetValueOrDefault(_flavor.Key(MySqlMetadataNames.Collation)),
            percent,
            dropOnSuccess: false,
            cancellationToken);

    internal Task DropSchemaAsync(ServerProfile server, string schema, CancellationToken cancellationToken)
        => ExecuteAsync(server, MySqlStatements.DropSchema(schema), cancellationToken);

    public async Task<AccountsRestoreResult> RestoreAccountsAsync(
        StagedArtifact artifact,
        AccountsRestoreOptions options,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(artifact);
        ArgumentNullException.ThrowIfNull(options);

        var document = AccountsDump.Parse(await File.ReadAllTextAsync(artifact.Path, Encoding.UTF8, cancellationToken).ConfigureAwait(false));
        if (!document.Completed)
        {
            throw Error(MySqlErrorNames.DumpIncomplete, "The accounts dump has no completion marker; it is truncated.");
        }

        if (!string.Equals(document.EngineId, _flavor.EngineId, StringComparison.Ordinal))
        {
            throw Error(
                MySqlErrorNames.ServerProductMismatch,
                $"The accounts dump was taken by the '{document.EngineId}' engine and cannot be restored with the '{_flavor.EngineId}' engine.");
        }

        var only = options.OnlyAccounts is { Count: > 0 } list ? new HashSet<string>(list, StringComparer.Ordinal) : null;
        var created = new List<string>();
        var skipped = new List<string>();
        var failed = new List<AccountRestoreFailure>();
        var connection = await Connections.OpenAsync(artifact.Server, cancellationToken: cancellationToken).ConfigureAwait(false);
        await using (connection.ConfigureAwait(false))
        {
            var facts = await MySqlCatalog.ReadFactsAsync(connection, cancellationToken).ConfigureAwait(false);
            _catalog.EnsureProduct(facts);
            var existing = new HashSet<string>(
                (await AccountsDump.ReadAccountNamesAsync(connection, _flavor, cancellationToken).ConfigureAwait(false)).Select(a => a.Display),
                StringComparer.Ordinal);
            var applied = new List<AccountStatements>();
            foreach (var entry in document.Accounts)
            {
                var name = entry.Account.Display;
                if (only is not null && !only.Contains(name))
                {
                    continue;
                }

                if (existing.Contains(name))
                {
                    if (options.ExistingAccounts == ExistingAccountHandling.Fail)
                    {
                        failed.Add(new AccountRestoreFailure(name, _flavor.Code(MySqlErrorNames.AccountExists)));
                    }
                    else
                    {
                        skipped.Add(name);
                    }

                    continue;
                }

                if (await TryExecuteAsync(connection, [entry.Create ?? ""], cancellationToken).ConfigureAwait(false) is { } error)
                {
                    failed.Add(new AccountRestoreFailure(name, error));
                    continue;
                }

                created.Add(name);
                applied.Add(entry);
            }

            foreach (var entry in applied)
            {
                if (await TryExecuteAsync(connection, entry.Grants, cancellationToken).ConfigureAwait(false) is { } error)
                {
                    failed.Add(new AccountRestoreFailure(entry.Account.Display, error));
                }
            }

            foreach (var entry in applied)
            {
                if (await TryExecuteAsync(connection, entry.Defaults, cancellationToken).ConfigureAwait(false) is { } error)
                {
                    failed.Add(new AccountRestoreFailure(entry.Account.Display, error));
                }
            }
        }

        LogAccountsRestored(_flavor.EngineId, created.Count, skipped.Count, failed.Count);
        return new AccountsRestoreResult(created, skipped, failed);
    }

    public static bool IsGlobals(StagedArtifact artifact)
    {
        ArgumentNullException.ThrowIfNull(artifact);
        return string.Equals(artifact.UnitKind, ArtifactNames.GlobalsUnit, StringComparison.Ordinal);
    }

    public static async Task<bool> IsAccountsDumpAsync(string path, CancellationToken cancellationToken)
    {
        var buffer = new byte[AccountsDump.Header.Length];
        var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1, FileOptions.Asynchronous);
        await using (stream.ConfigureAwait(false))
        {
            var read = await stream.ReadAtLeastAsync(buffer, buffer.Length, throwOnEndOfStream: false, cancellationToken).ConfigureAwait(false);
            return read == buffer.Length && AccountsDump.LooksLikeAccountsDump(buffer);
        }
    }

    private async Task<BackupArtifact> BackupAccountsAsync(BackupRequest request, CancellationToken cancellationToken)
    {
        IReadOnlyList<AccountStatements> accounts;
        ServerFacts facts;
        var connection = await Connections.OpenAsync(request.Server, cancellationToken: cancellationToken).ConfigureAwait(false);
        await using (connection.ConfigureAwait(false))
        {
            facts = await MySqlCatalog.ReadFactsAsync(connection, cancellationToken).ConfigureAwait(false);
            _catalog.EnsureProduct(facts);
            _catalog.EnsureSupportedVersion(facts);
            try
            {
                accounts = await AccountsDump.ReadAsync(connection, _flavor, cancellationToken).ConfigureAwait(false);
            }
            catch (MySqlException ex)
            {
                throw Error(
                    MySqlErrorNames.PrivilegeMissing,
                    $"The accounts and grants could not be read ({ex.Message}); the backup account needs SELECT on the mysql schema.",
                    ex);
            }
        }

        var text = AccountsDump.Write(_flavor.EngineId, $"{facts.ProductDisplayName} {facts.VersionText}", accounts, _time.GetUtcNow());
        var bytes = Encoding.UTF8.GetBytes(text);
        try
        {
            var stream = new FileStream(request.AgentPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.Asynchronous);
            await using (stream.ConfigureAwait(false))
            {
                await stream.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
                await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            Array.Clear(bytes);
        }

        request.BytesWritten?.Report(bytes.Length);
        return new BackupArtifact(request.AgentPath)
        {
            Metadata = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                [_flavor.Key(MySqlMetadataNames.ArtifactKind)] = MySqlArtifactKinds.Accounts,
                [_flavor.Key(MySqlMetadataNames.ServerProduct)] = facts.ProductDisplayName,
                [_flavor.Key(MySqlMetadataNames.ServerVersion)] = facts.VersionText,
                [_flavor.Key(MySqlMetadataNames.Accounts)] = accounts.Count.ToString(CultureInfo.InvariantCulture),
            },
        };
    }

    private async Task<BackupArtifact> BackupSchemaAsync(BackupRequest request, IProgress<int>? percent, CancellationToken cancellationToken)
    {
        var settings = MySqlSettings.From(request.Server);
        ServerFacts facts;
        SchemaDetails details;
        BinaryLogStatus? before = null;
        ClientToolIdentity tool;
        BinaryLogCaptureMode captureMode;
        var connection = await Connections.OpenAsync(request.Server, cancellationToken: cancellationToken).ConfigureAwait(false);
        await using (connection.ConfigureAwait(false))
        {
            facts = await MySqlCatalog.ReadFactsAsync(connection, cancellationToken).ConfigureAwait(false);
            _catalog.EnsureProduct(facts);
            _catalog.EnsureSupportedVersion(facts);
            details = await MySqlCatalog.GetSchemaDetailsAsync(connection, request.Database, cancellationToken).ConfigureAwait(false)
                ?? throw Error(MySqlErrorNames.SchemaNotFound, $"Schema '{request.Database}' does not exist or is not visible to the backup account.");
            tool = await RequireToolAsync(ToolKind.Dump, settings, facts, cancellationToken).ConfigureAwait(false);
            captureMode = BinaryLogCapture.Decide(_flavor, facts, settings, tool.Version);
            var capture = captureMode;
            if (capture == BinaryLogCaptureMode.BeforeSnapshot)
            {
                before = await MySqlCatalog.TryReadBinaryLogStatusAsync(connection, facts, cancellationToken).ConfigureAwait(false);
            }
            else if (capture == BinaryLogCaptureMode.GtidOnly && _flavor.IsMariaDb)
            {
                before = new BinaryLogStatus("", 0, null, await MySqlCatalog.ScalarAsync(connection, MySqlStatements.GtidBinlogPos, cancellationToken).ConfigureAwait(false) as string);
            }
        }

        var plan = new DumpPlan
        {
            Flavor = _flavor,
            Tool = tool,
            Schema = request.Database,
            Consistency = settings.Consistency,
            NoTablespaces = !facts.GrantsKnown || !facts.Grants.HasGlobal(Privileges.Process),
            ColumnStatisticsOff = !facts.HasColumnStatistics,
            CaptureSnapshotPosition = captureMode == BinaryLogCaptureMode.Snapshot,
            GtidCommented = captureMode == BinaryLogCaptureMode.Snapshot && IsGtidOn(facts),
        };

        var inspector = new DumpInspector();
        var estimate = Math.Max(1, details.Schema.SizeBytes);
        long written = 0;
        var result = await RunToolAsync(
                tool,
                request.Server,
                database: null,
                optionFile => DumpCommand.Arguments(plan, optionFile),
                writeInput: null,
                async (output, token) =>
                {
                    var file = new FileStream(request.AgentPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.Asynchronous);
                    await using (file.ConfigureAwait(false))
                    {
                        var buffer = new byte[256 * 1024];
                        int read;
                        while ((read = await output.ReadAsync(buffer, token).ConfigureAwait(false)) > 0)
                        {
                            inspector.Observe(buffer.AsSpan(0, read));
                            await file.WriteAsync(buffer.AsMemory(0, read), token).ConfigureAwait(false);
                            written += read;
                            request.BytesWritten?.Report(written);
                            percent?.Report((int)Math.Clamp(written * 100 / estimate, 0, 99));
                        }

                        await file.FlushAsync(token).ConfigureAwait(false);
                    }
                },
                RunTimeoutOverride ?? settings.RunTimeout,
                cancellationToken)
            .ConfigureAwait(false);
        inspector.Complete();

        if (result.TimedOut)
        {
            throw Error(MySqlErrorNames.ToolTimeout, $"The dump of '{request.Database}' did not finish within {settings.RunTimeoutMinutes} minutes and was stopped.");
        }

        if (result.ExitCode != 0)
        {
            var name = ToolErrors.Classify(result.ErrorLines);
            if (name == MySqlErrorNames.SchemaNotFound && !IsAscii(request.Database))
            {
                name = MySqlErrorNames.ToolArgumentsNotUnicode;
            }

            throw Error(name, ToolErrors.Describe(tool.Path, result));
        }

        var facts2 = inspector.Facts;
        if (facts2.InsufficientPrivileges.Count > 0)
        {
            throw Error(MySqlErrorNames.PrivilegeMissing, "The dump tool could not read some objects: " + string.Join("; ", facts2.InsufficientPrivileges));
        }

        if (!facts2.HeaderRecognized)
        {
            throw Error(MySqlErrorNames.DumpNotRecognized, "The dump tool's output does not start with a dump header.");
        }

        if (!facts2.Completed)
        {
            throw Error(MySqlErrorNames.DumpIncomplete, "The dump tool exited without writing its completion marker; the dump is incomplete. " + ToolErrors.Describe(tool.Path, result));
        }

        if (details.Schema.SizeBytes >= MinimumPlausibleEstimateBytes && written < details.Schema.SizeBytes * MinimumPlausibleRatio)
        {
            throw Error(
                MySqlErrorNames.DumpImplausiblySmall,
                string.Create(CultureInfo.InvariantCulture, $"The dump of '{request.Database}' has {written} bytes, implausibly small for a schema of about {details.Schema.SizeBytes} bytes."));
        }

        percent?.Report(100);
        var metadata = Metadata(facts, tool, details, settings, captureMode, facts2, before, ToolErrors.Warnings(result.ErrorLines));
        LogDumped(_flavor.EngineId, request.Database, written);
        return new BackupArtifact(request.AgentPath) { Metadata = metadata };
    }

    private Dictionary<string, string> Metadata(
        ServerFacts facts,
        ClientToolIdentity tool,
        SchemaDetails details,
        MySqlSettings settings,
        BinaryLogCaptureMode capture,
        DumpFacts dump,
        BinaryLogStatus? before,
        IReadOnlyList<string> warnings)
    {
        var metadata = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [_flavor.Key(MySqlMetadataNames.ArtifactKind)] = MySqlArtifactKinds.SchemaDump,
            [_flavor.Key(MySqlMetadataNames.ServerProduct)] = facts.ProductDisplayName,
            [_flavor.Key(MySqlMetadataNames.ServerVersion)] = facts.VersionText,
            [_flavor.Key(MySqlMetadataNames.Schema)] = details.Schema.Name,
            [_flavor.Key(MySqlMetadataNames.ToolProduct)] = tool.Product.DisplayName(),
            [_flavor.Key(MySqlMetadataNames.ToolVersion)] = tool.Version.ToString(),
            [_flavor.Key(MySqlMetadataNames.Consistency)] = settings.Consistency == ConsistencyMode.LockTables ? "lock-tables" : "single-transaction",
            [_flavor.Key(MySqlMetadataNames.SnapshotConsistent)] = details.NonTransactionalTables.Count == 0 || settings.Consistency == ConsistencyMode.LockTables ? "true" : "false",
        };

        if (details.Schema.CharacterSet is { } characterSet)
        {
            metadata[_flavor.Key(MySqlMetadataNames.CharacterSet)] = characterSet;
        }

        if (details.Schema.Collation is { } collation)
        {
            metadata[_flavor.Key(MySqlMetadataNames.Collation)] = collation;
        }

        if (details.NonTransactionalTables.Count > 0)
        {
            metadata[_flavor.Key(MySqlMetadataNames.NonTransactionalTables)] = DescribeTables(details.NonTransactionalTables);
        }

        if (capture == BinaryLogCaptureMode.Snapshot && dump.BinaryLogFile is not null)
        {
            metadata[_flavor.Key(MySqlMetadataNames.BinaryLogFile)] = dump.BinaryLogFile;
            metadata[_flavor.Key(MySqlMetadataNames.BinaryLogPosition)] = dump.BinaryLogPosition!.Value.ToString(CultureInfo.InvariantCulture);
            metadata[_flavor.Key(MySqlMetadataNames.BinaryLogPositionSource)] = BinaryLogPositionSources.Snapshot;
            if (dump.GtidPurged is { Length: > 0 } gtid)
            {
                metadata[_flavor.Key(MySqlMetadataNames.GtidExecuted)] = gtid;
            }

            if (dump.GtidSlavePos is { Length: > 0 } slavePos)
            {
                metadata[_flavor.Key(MySqlMetadataNames.GtidBinlogPos)] = slavePos;
            }
        }
        else if (before is not null)
        {
            if (before.File.Length > 0)
            {
                metadata[_flavor.Key(MySqlMetadataNames.BinaryLogFile)] = before.File;
                metadata[_flavor.Key(MySqlMetadataNames.BinaryLogPosition)] = before.Position.ToString(CultureInfo.InvariantCulture);
            }

            metadata[_flavor.Key(MySqlMetadataNames.BinaryLogPositionSource)] = BinaryLogPositionSources.BeforeSnapshot;
            if (before.GtidExecuted is { Length: > 0 } gtid)
            {
                metadata[_flavor.Key(MySqlMetadataNames.GtidExecuted)] = gtid;
            }

            if (before.GtidBinlogPos is { Length: > 0 } binlogPos)
            {
                metadata[_flavor.Key(MySqlMetadataNames.GtidBinlogPos)] = binlogPos;
            }
        }

        if (warnings.Count > 0)
        {
            metadata[_flavor.Key(MySqlMetadataNames.ToolWarnings)] = string.Join(" | ", warnings.Take(ToolErrors.MaxReportedLines));
        }

        return metadata;
    }

    private async Task LoadIntoNewSchemaAsync(
        StagedArtifact artifact,
        string schema,
        string? characterSet,
        string? collation,
        IProgress<int>? percent,
        bool dropOnSuccess,
        CancellationToken cancellationToken)
    {
        var settings = MySqlSettings.From(artifact.Server);
        ServerFacts facts;
        var connection = await Connections.OpenAsync(artifact.Server, cancellationToken: cancellationToken).ConfigureAwait(false);
        await using (connection.ConfigureAwait(false))
        {
            facts = await MySqlCatalog.ReadFactsAsync(connection, cancellationToken).ConfigureAwait(false);
            _catalog.EnsureProduct(facts);
            var exists = new MySqlCommand(MySqlStatements.SchemaExists, connection);
            await using (exists.ConfigureAwait(false))
            {
                exists.Parameters.AddWithValue(MySqlStatements.SchemaParameter, schema);
                if (Convert.ToInt64(await exists.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false), CultureInfo.InvariantCulture) > 0)
                {
                    throw new RestoreException(RestoreFailures.TargetDatabaseExists, $"Schema '{schema}' already exists; restore into a new schema.");
                }
            }
        }

        var tool = await RequireToolAsync(ToolKind.Client, settings, facts, cancellationToken).ConfigureAwait(false);
        await ExecuteAsync(artifact.Server, MySqlStatements.CreateSchema(schema, characterSet, collation), cancellationToken).ConfigureAwait(false);
        var succeeded = false;
        try
        {
            var original = artifact.Metadata.GetValueOrDefault(_flavor.Key(MySqlMetadataNames.Schema))
                ?? await DumpInspector.ReadSchemaNameAsync(artifact.Path, cancellationToken).ConfigureAwait(false);
            var filter = new DumpRestoreFilter(new RestoreFilterOptions(
                settings.RestoreDefiners == DefinerHandling.Strip,
                settings.RestoredEvents == RestoredEventState.Disabled,
                string.Equals(original, schema, StringComparison.Ordinal) ? null : original));
            var length = Math.Max(1, new FileInfo(artifact.Path).Length);
            var result = await RunToolAsync(
                    tool,
                    artifact.Server,
                    schema,
                    optionFile => DumpCommand.RestoreArguments(optionFile),
                    async (input, token) =>
                    {
                        var source = new FileStream(artifact.Path, FileMode.Open, FileAccess.Read, FileShare.Read, 1, FileOptions.Asynchronous | FileOptions.SequentialScan);
                        await using (source.ConfigureAwait(false))
                        {
                            var read = new InlineProgressOf<long>(bytes => percent?.Report((int)Math.Clamp(bytes * 100 / length, 0, 99)));
                            await filter.CopyAsync(source, input, read, token).ConfigureAwait(false);
                        }
                    },
                    (output, token) => output.CopyToAsync(Stream.Null, token),
                    RunTimeoutOverride ?? settings.RunTimeout,
                    cancellationToken)
                .ConfigureAwait(false);
            if (result.TimedOut)
            {
                throw Error(MySqlErrorNames.ToolTimeout, $"Loading into '{schema}' did not finish within {settings.RunTimeoutMinutes} minutes and was stopped.");
            }

            if (result.ExitCode != 0)
            {
                throw Error(MySqlErrorNames.RestoreFailed, $"Loading the dump into '{schema}' failed. " + ToolErrors.Describe(tool.Path, result));
            }

            if (settings.RestoredEvents == RestoredEventState.Disabled)
            {
                await DisableEventsAsync(artifact.Server, schema, cancellationToken).ConfigureAwait(false);
            }

            percent?.Report(100);
            succeeded = true;
            LogRestored(_flavor.EngineId, schema, filter.DefinersRemoved, filter.EventsDisabled, filter.StatementsDropped, filter.SchemaReferencesRewritten);
        }
        finally
        {
            if (!succeeded || dropOnSuccess)
            {
                await DropQuietlyAsync(artifact.Server, schema).ConfigureAwait(false);
            }
        }
    }

    private async Task TrialLoadAsync(StagedArtifact artifact, CancellationToken cancellationToken)
    {
        var scratch = ScratchPrefix + Guid.NewGuid().ToString("N")[..12];
        try
        {
            await LoadIntoNewSchemaAsync(
                    artifact,
                    scratch,
                    artifact.Metadata.GetValueOrDefault(_flavor.Key(MySqlMetadataNames.CharacterSet)),
                    artifact.Metadata.GetValueOrDefault(_flavor.Key(MySqlMetadataNames.Collation)),
                    percent: null,
                    dropOnSuccess: true,
                    cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw Error(MySqlErrorNames.TrialLoadFailed, $"The trial load into a scratch schema failed: {ex.Message}", ex);
        }
    }

    private async Task DisableEventsAsync(ServerProfile server, string schema, CancellationToken cancellationToken)
    {
        var connection = await Connections.OpenAsync(server, cancellationToken: cancellationToken).ConfigureAwait(false);
        await using (connection.ConfigureAwait(false))
        {
            var names = new List<string>();
            var list = new MySqlCommand(MySqlStatements.EventsOfSchema, connection);
            await using (list.ConfigureAwait(false))
            {
                list.Parameters.AddWithValue(MySqlStatements.SchemaParameter, schema);
                var reader = await list.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                await using (reader.ConfigureAwait(false))
                {
                    while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                    {
                        names.Add(reader.GetString(0));
                    }
                }
            }

            foreach (var name in names)
            {
                var disable = new MySqlCommand(MySqlStatements.DisableEvent(schema, name), connection);
                await using (disable.ConfigureAwait(false))
                {
                    await disable.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                }
            }
        }
    }

    private async Task<ClientToolIdentity> RequireToolAsync(ToolKind kind, MySqlSettings settings, ServerFacts facts, CancellationToken cancellationToken)
    {
        var selection = await _tools.LocateAsync(_flavor, kind, settings.ClientToolsDirectory, facts.Version, cancellationToken).ConfigureAwait(false);
        if (selection.Tool is { } tool)
        {
            return tool;
        }

        var names = string.Join(" or ", _flavor.ToolNames(kind));
        var rejected = selection.Rejected.Count == 0
            ? ""
            : " Rejected: " + string.Join("; ", selection.Rejected.Select(r => $"{r.Path} ({r.Reason})")) + ".";
        throw Error(
            selection.FailureName ?? MySqlErrorNames.ToolNotFound,
            $"No usable {names} for {facts.ProductDisplayName} {facts.VersionText} was found; the tool must be {_flavor.ProductName}'s own and at least as new as the server's release series.{rejected}");
    }

    private async Task<ToolRunResult> RunToolAsync(
        ClientToolIdentity tool,
        ServerProfile server,
        string? database,
        Func<string, IReadOnlyList<string>> arguments,
        Func<Stream, CancellationToken, Task>? writeInput,
        Func<Stream, CancellationToken, Task> readOutput,
        TimeSpan? timeout,
        CancellationToken cancellationToken)
    {
        var content = OptionFileContent.Build(
            _flavor,
            MySqlConnectionFactory.TargetOf(server),
            Connections.CredentialFor(server),
            database);
        using var optionFile = _optionFiles.Create(content);
        try
        {
            return await ToolProcess.RunAsync(tool.Path, arguments(optionFile.Argument), writeInput, readOutput, timeout, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (ToolStartException ex)
        {
            throw Error(MySqlErrorNames.ToolFailed, ex.Message, ex);
        }
    }

    private static async Task<string?> TryExecuteAsync(MySqlConnection connection, IReadOnlyList<string> statements, CancellationToken cancellationToken)
    {
        foreach (var statement in statements.Where(s => !string.IsNullOrWhiteSpace(s)))
        {
            try
            {
                var command = new MySqlCommand(statement, connection);
                await using (command.ConfigureAwait(false))
                {
                    await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                }
            }
            catch (MySqlException ex)
            {
                return string.Create(CultureInfo.InvariantCulture, $"{ex.Number}: {ex.Message}");
            }
        }

        return null;
    }

    private async Task ExecuteAsync(ServerProfile server, string sql, CancellationToken cancellationToken)
    {
        var connection = await Connections.OpenAsync(server, cancellationToken: cancellationToken).ConfigureAwait(false);
        await using (connection.ConfigureAwait(false))
        {
            var command = new MySqlCommand(sql, connection);
            await using (command.ConfigureAwait(false))
            {
                await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private async Task DropQuietlyAsync(ServerProfile server, string schema)
    {
        try
        {
            await ExecuteAsync(server, MySqlStatements.DropSchema(schema), CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is MySqlException or EngineOperationException or InvalidOperationException)
        {
            LogDropFailed(ex, _flavor.EngineId, schema);
        }
    }

    private static bool IsGtidOn(ServerFacts facts)
        => facts.GtidMode is { } mode && mode.StartsWith("ON", StringComparison.OrdinalIgnoreCase);

    private static bool IsAscii(string text) => text.All(char.IsAscii);

    private static string DescribeTables(IReadOnlyList<NonTransactionalTable> tables)
    {
        var listed = string.Join(",", tables.Take(MaxListedTables).Select(t => $"{t.Name}:{t.Engine}"));
        return tables.Count > MaxListedTables
            ? string.Create(CultureInfo.InvariantCulture, $"{listed},+{tables.Count - MaxListedTables}")
            : listed;
    }

    private static void DeleteQuietly(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _ = ex;
        }
    }

    private EngineOperationException Error(string name, string message, Exception? inner = null)
        => new(_flavor.Code(name), message, inner);

    [LoggerMessage(Level = LogLevel.Information, Message = "{Engine}: dumped schema {Schema} ({Bytes} bytes).")]
    private partial void LogDumped(string engine, string schema, long bytes);

    [LoggerMessage(Level = LogLevel.Information,
        Message = "{Engine}: loaded schema {Schema}; definers removed {Definers}, events disabled {Events}, replication statements dropped {Dropped}, lines with references to the original schema rewritten {References}.")]
    private partial void LogRestored(string engine, string schema, int definers, int events, int dropped, int references);

    [LoggerMessage(Level = LogLevel.Information, Message = "{Engine}: accounts restored: created {Created}, skipped {Skipped}, failed {Failed}.")]
    private partial void LogAccountsRestored(string engine, int created, int skipped, int failed);

    [LoggerMessage(Level = LogLevel.Warning, Message = "{Engine}: the schema {Schema} could not be dropped after an unsuccessful or trial load.")]
    private partial void LogDropFailed(Exception exception, string engine, string schema);
}

public enum BinaryLogCaptureMode
{
    None,
    Snapshot,
    BeforeSnapshot,
    GtidOnly,
}

public static class BinaryLogCapture
{
    public static readonly ServerVersion BinaryLogStatusSyntaxSince = new(8, 2, 0);

    public static BinaryLogCaptureMode Decide(EngineFlavor flavor, ServerFacts facts, MySqlSettings settings, ServerVersion? toolVersion = null)
    {
        ArgumentNullException.ThrowIfNull(flavor);
        ArgumentNullException.ThrowIfNull(facts);
        ArgumentNullException.ThrowIfNull(settings);

        if (!settings.RecordBinaryLogPosition || !facts.BinaryLogEnabled)
        {
            return BinaryLogCaptureMode.None;
        }

        var singleTransaction = settings.Consistency == ConsistencyMode.SingleTransaction;
        if (flavor.IsMariaDb)
        {
            if (facts.CanReadBinaryLogStatus)
            {
                return singleTransaction ? BinaryLogCaptureMode.Snapshot : BinaryLogCaptureMode.BeforeSnapshot;
            }

            return BinaryLogCaptureMode.GtidOnly;
        }

        var canLock = facts.GrantsKnown && (facts.Grants.HasGlobal(Privileges.Reload) || facts.Grants.HasGlobal(Privileges.All));
        var toolSpeaksServerSyntax = toolVersion is not { } tool
                                     || (tool >= BinaryLogStatusSyntaxSince) == (facts.Version >= BinaryLogStatusSyntaxSince);
        if (singleTransaction && canLock && facts.CanReadBinaryLogStatus && !facts.IsManaged && toolSpeaksServerSyntax)
        {
            return BinaryLogCaptureMode.Snapshot;
        }

        return facts.CanReadBinaryLogStatus ? BinaryLogCaptureMode.BeforeSnapshot : BinaryLogCaptureMode.None;
    }
}

internal sealed class InlineProgressOf<T>(Action<T> report) : IProgress<T>
{
    public void Report(T value) => report(value);
}
