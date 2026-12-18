using System.Globalization;
using Laganor.Core;
using Laganor.Core.Configuration;
using Laganor.Core.Engines;
using Laganor.Core.Platform;
using Laganor.Core.Preflight;
using Microsoft.Extensions.Options;
using MySqlConnector;

namespace Laganor.Engines.MySql;

public sealed record PrivilegeRequirement(string Schema, IReadOnlyList<string> Missing);

public sealed class MySqlPreflight : IEnginePreflight
{
    public const string WriteTestFilePrefix = "laganor-write-test-";
    public const double DumpSizeRatio = 1.0;
    public const int HexExpansion = 2;

    private readonly EngineFlavor _flavor;
    private readonly MySqlCatalog _catalog;
    private readonly IClientToolLocator _tools;
    private readonly ClientOptionFileFactory _optionFiles;
    private readonly IOptionsMonitor<LaganorOptions> _options;
    private readonly AppPaths _paths;
    private readonly IStorageFileSystem? _fileSystem;

    public MySqlPreflight(
        EngineFlavor flavor,
        MySqlCatalog catalog,
        IClientToolLocator tools,
        ClientOptionFileFactory optionFiles,
        IOptionsMonitor<LaganorOptions> options,
        AppPaths paths,
        IStorageFileSystem? fileSystem = null)
    {
        ArgumentNullException.ThrowIfNull(flavor);
        _flavor = flavor;
        _catalog = catalog;
        _tools = tools;
        _optionFiles = optionFiles;
        _options = options;
        _paths = paths;
        _fileSystem = fileSystem;
    }

    public async Task<PreflightReport> RunAsync(
        ServerProfile server,
        IProgress<PreflightCheck>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(server);

        var run = new PreflightReportBuilder(progress);
        MySqlSettings settings;
        try
        {
            settings = MySqlSettings.From(server);
        }
        catch (EngineOperationException ex)
        {
            run.Add(PreflightCheckKinds.Connection, CheckStatus.Error, PreflightFindings.ConnectionFailed, detail: ex.Message);
            return run.Build(null);
        }

        ServerFacts facts;
        var selected = new List<SchemaDetails>();
        IReadOnlyList<DatabaseInfo> scope;
        bool? accountsReadable = null;
        string? accountsError = null;
        try
        {
            var connection = await _catalog.Connections.OpenAsync(server, cancellationToken: cancellationToken).ConfigureAwait(false);
            await using (connection.ConfigureAwait(false))
            {
                facts = await MySqlCatalog.ReadFactsAsync(connection, cancellationToken).ConfigureAwait(false);
                if (!ReportServer(run, facts, settings))
                {
                    return run.Build(_catalog.ToEnvironment(facts));
                }

                try
                {
                    scope = await _catalog.ListSelectedDatabasesAsync(server, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is MySqlException or EngineOperationException)
                {
                    run.Add(PreflightCheckKinds.Scope, CheckStatus.Error, PreflightFindings.DatabaseListFailed, detail: ex.Message);
                    return run.Build(_catalog.ToEnvironment(facts));
                }

                foreach (var unit in scope.Where(u => u.Unit == BackupUnit.Database))
                {
                    if (await MySqlCatalog.GetSchemaDetailsAsync(connection, unit.Name, cancellationToken).ConfigureAwait(false) is { } details)
                    {
                        selected.Add(details);
                    }
                }

                if (settings.BackupGlobals)
                {
                    try
                    {
                        await AccountsDump.ReadAccountNamesAsync(connection, _flavor, cancellationToken).ConfigureAwait(false);
                        accountsReadable = true;
                    }
                    catch (MySqlException ex)
                    {
                        accountsReadable = false;
                        accountsError = ex.Message;
                    }
                }
            }
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested && ex is MySqlException or EngineOperationException or InvalidOperationException or IOException)
        {
            run.Add(PreflightCheckKinds.Connection, CheckStatus.Error, PreflightFindings.ConnectionFailed, detail: ex.Message);
            return run.Build(null);
        }

        CheckScope(run, scope);
        var dumpTool = await CheckToolsAsync(run, server, settings, facts, selected, cancellationToken).ConfigureAwait(false);
        CheckPrivileges(run, facts, settings, selected);
        CheckRoutines(run, facts, selected);
        CheckConsistency(run, settings, selected);
        CheckPacket(run, facts, selected);
        CheckReplication(run, facts);
        CheckBinaryLog(run, facts, settings, dumpTool?.Version);
        await CheckLogBackupsAsync(run, server, facts, settings, dumpTool?.Version, cancellationToken).ConfigureAwait(false);
        if (accountsReadable is { } readable)
        {
            run.Add(
                _flavor.Code(MySqlCheckNames.Accounts),
                readable ? CheckStatus.Ok : CheckStatus.Error,
                _flavor.Code(readable ? MySqlFindingNames.AccountsReadable : MySqlFindingNames.AccountsNotReadable),
                detail: accountsError);
        }

        var staging = _options.CurrentValue.StagingMapFor(server, _paths);
        if (await CheckStagingAsync(run, staging.AgentDirectory, cancellationToken).ConfigureAwait(false))
        {
            CheckDiskSpace(run, staging.AgentDirectory, selected, StagingSpace.ConcurrentBackups(server));
        }

        return run.Build(_catalog.ToEnvironment(facts));
    }

    public static IReadOnlyList<PrivilegeRequirement> MissingPrivileges(
        GrantSet grants,
        ConsistencyMode consistency,
        IEnumerable<SchemaDetails> schemas)
    {
        ArgumentNullException.ThrowIfNull(grants);
        ArgumentNullException.ThrowIfNull(schemas);

        var result = new List<PrivilegeRequirement>();
        foreach (var schema in schemas)
        {
            var required = new List<string> { Privileges.Select, Privileges.Trigger, Privileges.Event };
            if (schema.ViewCount > 0)
            {
                required.Add(Privileges.ShowView);
            }

            if (consistency == ConsistencyMode.LockTables)
            {
                required.Add(Privileges.LockTables);
            }

            var missing = required.Where(p => !grants.Has(p, schema.Schema.Name)).ToList();
            if (missing.Count > 0)
            {
                result.Add(new PrivilegeRequirement(schema.Schema.Name, missing));
            }
        }

        return result;
    }

    public bool CanReadAllRoutines(GrantSet grants)
    {
        ArgumentNullException.ThrowIfNull(grants);
        if (grants.HasGlobal(Privileges.Select))
        {
            return true;
        }

        return _flavor.IsMariaDb
            ? grants.HasGlobal(Privileges.ShowCreateRoutine) || grants.HasOnTable(Privileges.Select, "mysql", "proc")
            : grants.HasGlobal(Privileges.ShowRoutine);
    }

    private bool ReportServer(PreflightReportBuilder run, ServerFacts facts, MySqlSettings settings)
    {
        run.Add(PreflightCheckKinds.Connection, CheckStatus.Ok, PreflightFindings.Connected, new Dictionary<string, string>
        {
            [PreflightArguments.MachineName] = facts.HostName,
            [PreflightArguments.Edition] = facts.ProductDisplayName,
            [PreflightArguments.ProductVersion] = facts.VersionText,
            [PreflightArguments.LoginName] = facts.CurrentUser,
        });

        if (facts.TlsVersion is { } tls)
        {
            run.Add(_flavor.Code(MySqlCheckNames.Tls), CheckStatus.Ok, _flavor.Code(MySqlFindingNames.TlsOn),
                new Dictionary<string, string> { [MySqlArgumentNames.Version] = tls });
        }
        else
        {
            run.Add(_flavor.Code(MySqlCheckNames.Tls), CheckStatus.Warning, _flavor.Code(MySqlFindingNames.TlsOff),
                new Dictionary<string, string> { [MySqlArgumentNames.Limit] = MySqlSettings.Name(settings.TlsMode) });
        }

        var productArguments = new Dictionary<string, string>
        {
            [MySqlArgumentNames.Product] = facts.ProductDisplayName,
            [MySqlArgumentNames.ExpectedProduct] = _flavor.ProductName,
            [MySqlArgumentNames.Version] = facts.VersionText,
        };
        if (_catalog.ProductProblem(facts) is { } problem)
        {
            run.Add(_flavor.Code(MySqlCheckNames.Product), CheckStatus.Error, _flavor.Code(MySqlFindingNames.ProductMismatch), productArguments, problem.Message);
            return false;
        }

        run.Add(_flavor.Code(MySqlCheckNames.Product), CheckStatus.Ok, _flavor.Code(MySqlFindingNames.ProductMatches), productArguments);
        var versionArguments = new Dictionary<string, string>
        {
            [MySqlArgumentNames.Version] = facts.VersionText,
            [MySqlArgumentNames.MinimumVersion] = _flavor.MinimumServerVersion.ToString(),
        };
        if (facts.Version < _flavor.MinimumServerVersion)
        {
            run.Add(_flavor.Code(MySqlCheckNames.ServerVersion), CheckStatus.Error, _flavor.Code(MySqlFindingNames.VersionUnsupported), versionArguments);
            return false;
        }

        run.Add(_flavor.Code(MySqlCheckNames.ServerVersion), CheckStatus.Ok, _flavor.Code(MySqlFindingNames.VersionSupported), versionArguments);
        if (facts.ManagedService is { } service)
        {
            run.Add(_flavor.Code(MySqlCheckNames.ManagedService), CheckStatus.Ok, _flavor.Code(MySqlFindingNames.ManagedServiceDetected),
                new Dictionary<string, string> { [MySqlArgumentNames.Service] = service });
        }

        return true;
    }

    private static void CheckScope(PreflightReportBuilder run, IReadOnlyList<DatabaseInfo> scope)
    {
        if (scope.Count == 0)
        {
            run.Add(PreflightCheckKinds.Scope, CheckStatus.Error, PreflightFindings.ScopeEmpty);
            return;
        }

        var total = scope.Sum(d => d.SizeBytes);
        run.Add(PreflightCheckKinds.Scope, CheckStatus.Ok, total > 0 ? PreflightFindings.ScopeOk : PreflightFindings.ScopeOkSizeUnknown, new Dictionary<string, string>
        {
            [PreflightArguments.DatabaseCount] = Format(scope.Count),
            [PreflightArguments.TotalBytes] = Format(total),
            [PreflightArguments.Databases] = string.Join(PreflightArguments.Separator, scope.Select(d => d.Name)),
        });
    }

    private async Task<ClientToolIdentity?> CheckToolsAsync(
        PreflightReportBuilder run,
        ServerProfile server,
        MySqlSettings settings,
        ServerFacts facts,
        IReadOnlyList<SchemaDetails> selected,
        CancellationToken cancellationToken)
    {
        var dump = await _tools.LocateAsync(_flavor, ToolKind.Dump, settings.ClientToolsDirectory, facts.Version, cancellationToken).ConfigureAwait(false);
        ReportTool(run, MySqlCheckNames.DumpTool, dump, facts, CheckStatus.Error);
        if (dump.Tool is { } tool)
        {
            var nonAscii = selected.FirstOrDefault(s => !s.Schema.Name.All(char.IsAscii));
            if (nonAscii is not null && !await ProbeSchemaArgumentAsync(server, tool, nonAscii.Schema.Name, cancellationToken).ConfigureAwait(false))
            {
                run.Add(_flavor.Code(MySqlCheckNames.DumpTool), CheckStatus.Error, _flavor.Code(MySqlFindingNames.ToolArgumentsNotUnicode),
                    new Dictionary<string, string>
                    {
                        [MySqlArgumentNames.ToolPath] = tool.Path,
                        [PreflightArguments.Database] = nonAscii.Schema.Name,
                    });
            }
        }

        var client = await _tools.LocateAsync(_flavor, ToolKind.Client, settings.ClientToolsDirectory, facts.Version, cancellationToken).ConfigureAwait(false);
        ReportTool(run, MySqlCheckNames.RestoreTool, client, facts, settings.TrialLoad ? CheckStatus.Error : CheckStatus.Warning);
        return dump.Tool;
    }

    private async Task<bool> ProbeSchemaArgumentAsync(ServerProfile server, ClientToolIdentity tool, string schema, CancellationToken cancellationToken)
    {
        var plan = new DumpPlan { Flavor = _flavor, Tool = tool, Schema = schema, NoData = true, NoTablespaces = true, ColumnStatisticsOff = true };
        var content = OptionFileContent.Build(_flavor, MySqlConnectionFactory.TargetOf(server), _catalog.Connections.CredentialFor(server));
        using var optionFile = _optionFiles.Create(content);
        var result = await ToolProcess.RunAsync(
                tool.Path,
                DumpCommand.Arguments(plan, optionFile.Argument),
                writeInput: null,
                (output, token) => output.CopyToAsync(Stream.Null, token),
                TimeSpan.FromMinutes(2),
                cancellationToken)
            .ConfigureAwait(false);
        return result.ExitCode == 0 || ToolErrors.Classify(result.ErrorLines) != MySqlErrorNames.SchemaNotFound;
    }

    private void ReportTool(PreflightReportBuilder run, string check, ToolSelection selection, ServerFacts facts, CheckStatus failureStatus)
    {
        if (selection.Tool is { } tool)
        {
            run.Add(_flavor.Code(check), CheckStatus.Ok, _flavor.Code(MySqlFindingNames.ToolOk), new Dictionary<string, string>
            {
                [MySqlArgumentNames.ToolPath] = tool.Path,
                [MySqlArgumentNames.ToolProduct] = tool.Product.DisplayName(),
                [MySqlArgumentNames.ToolVersion] = tool.Version.ToString(),
            });
            return;
        }

        var finding = selection.FailureName switch
        {
            MySqlErrorNames.ToolWrongProduct => MySqlFindingNames.ToolWrongProduct,
            MySqlErrorNames.ToolIncompatible => MySqlFindingNames.ToolIncompatible,
            _ => MySqlFindingNames.ToolNotFound,
        };
        run.Add(
            _flavor.Code(check),
            failureStatus,
            _flavor.Code(finding),
            new Dictionary<string, string>
            {
                [MySqlArgumentNames.Version] = facts.VersionText,
                [MySqlArgumentNames.Searched] = string.Join(PreflightArguments.Separator, selection.Searched.Take(20)),
            },
            selection.Rejected.Count == 0 ? null : string.Join("; ", selection.Rejected.Select(r => $"{r.Path}: {r.Reason}")));
    }

    private void CheckPrivileges(PreflightReportBuilder run, ServerFacts facts, MySqlSettings settings, List<SchemaDetails> selected)
    {
        var arguments = new Dictionary<string, string> { [PreflightArguments.LoginName] = facts.CurrentUser };
        if (selected.Count == 0)
        {
            run.Add(PreflightCheckKinds.BackupPermission, CheckStatus.Skipped, PreflightFindings.BackupPermissionSkippedNoOnlineDatabases, arguments);
            return;
        }

        if (!facts.GrantsKnown)
        {
            run.Add(PreflightCheckKinds.BackupPermission, CheckStatus.Warning, _flavor.Code(MySqlFindingNames.PrivilegesUnknown), arguments);
            return;
        }

        var missing = MissingPrivileges(facts.Grants, settings.Consistency, selected)
            .Where(m => !facts.Grants.HasTableLevelGrants(m.Schema) || m.Missing.Any(p => p != Privileges.Select))
            .ToList();
        if (missing.Count > 0)
        {
            arguments[PreflightArguments.Databases] = string.Join(PreflightArguments.Separator, missing.Select(m => m.Schema));
            arguments[MySqlArgumentNames.Privileges] = string.Join(
                "; ",
                missing.Select(m => $"{m.Schema}: {string.Join(", ", m.Missing)}"));
            run.Add(PreflightCheckKinds.BackupPermission, CheckStatus.Error, _flavor.Code(MySqlFindingNames.PrivilegeMissing), arguments);
            return;
        }

        arguments[PreflightArguments.DatabaseCount] = Format(selected.Count);
        run.Add(PreflightCheckKinds.BackupPermission, CheckStatus.Ok, _flavor.Code(MySqlFindingNames.PrivilegesSufficient), arguments);
    }

    private void CheckRoutines(PreflightReportBuilder run, ServerFacts facts, List<SchemaDetails> selected)
    {
        var hidden = selected.Where(s => s.RoutinesWithoutDefinition > 0).Select(s => s.Schema.Name).ToList();
        var check = _flavor.Code(MySqlCheckNames.Routines);
        if (hidden.Count > 0)
        {
            run.Add(check, CheckStatus.Error, _flavor.Code(MySqlFindingNames.RoutineVisibilityLimited),
                new Dictionary<string, string> { [PreflightArguments.Databases] = string.Join(PreflightArguments.Separator, hidden) });
        }
        else if (facts.GrantsKnown && !CanReadAllRoutines(facts.Grants))
        {
            run.Add(check, CheckStatus.Warning, _flavor.Code(MySqlFindingNames.RoutineVisibilityLimited));
        }
        else
        {
            run.Add(check, CheckStatus.Ok, _flavor.Code(MySqlFindingNames.RoutinesVisible));
        }
    }

    private void CheckConsistency(PreflightReportBuilder run, MySqlSettings settings, List<SchemaDetails> selected)
    {
        var tables = selected
            .SelectMany(s => s.NonTransactionalTables.Select(t => $"{s.Schema.Name}.{t.Name} ({t.Engine})"))
            .ToList();
        var check = _flavor.Code(MySqlCheckNames.Consistency);
        if (tables.Count == 0)
        {
            run.Add(check, CheckStatus.Ok, _flavor.Code(MySqlFindingNames.AllTransactional));
            return;
        }

        var arguments = new Dictionary<string, string> { [MySqlArgumentNames.Tables] = string.Join(PreflightArguments.Separator, tables.Take(MySqlBackupService.MaxListedTables)) };
        if (settings.Consistency == ConsistencyMode.LockTables)
        {
            run.Add(check, CheckStatus.Ok, _flavor.Code(MySqlFindingNames.NonTransactionalTablesLocked), arguments);
        }
        else
        {
            run.Add(check, CheckStatus.Warning, _flavor.Code(MySqlFindingNames.NonTransactionalTables), arguments);
        }
    }

    private void CheckPacket(PreflightReportBuilder run, ServerFacts facts, List<SchemaDetails> selected)
    {
        var largest = selected.Count == 0 ? 0 : selected.Max(s => s.LargestAverageRowBytes) * HexExpansion;
        var arguments = new Dictionary<string, string>
        {
            [MySqlArgumentNames.Bytes] = Format(largest),
            [MySqlArgumentNames.Limit] = Format(facts.MaxAllowedPacket),
        };
        var tooSmall = facts.MaxAllowedPacket > 0 && largest > facts.MaxAllowedPacket;
        run.Add(
            _flavor.Code(MySqlCheckNames.PacketSize),
            tooSmall ? CheckStatus.Warning : CheckStatus.Ok,
            _flavor.Code(tooSmall ? MySqlFindingNames.PacketTooSmall : MySqlFindingNames.PacketOk),
            arguments);
    }

    private void CheckReplication(PreflightReportBuilder run, ServerFacts facts)
    {
        var check = _flavor.Code(MySqlCheckNames.Replication);
        switch (facts.IsReplica)
        {
            case true:
                run.Add(check, CheckStatus.Warning, _flavor.Code(MySqlFindingNames.Replica));
                break;
            case false:
                run.Add(check, CheckStatus.Ok, _flavor.Code(MySqlFindingNames.NotReplica));
                break;
            default:
                run.Add(check, CheckStatus.Skipped, _flavor.Code(MySqlFindingNames.ReplicaUnknown));
                break;
        }
    }

    private void CheckBinaryLog(PreflightReportBuilder run, ServerFacts facts, MySqlSettings settings, ServerVersion? toolVersion)
    {
        var check = _flavor.Code(MySqlCheckNames.BinaryLog);
        if (!settings.RecordBinaryLogPosition)
        {
            run.Add(check, CheckStatus.Ok, _flavor.Code(MySqlFindingNames.BinaryLogPositionDisabled));
            return;
        }

        if (!facts.BinaryLogEnabled)
        {
            run.Add(check, CheckStatus.Ok, _flavor.Code(MySqlFindingNames.BinaryLogOff));
            return;
        }

        var (status, finding) = BinaryLogCapture.Decide(_flavor, facts, settings, toolVersion) switch
        {
            BinaryLogCaptureMode.Snapshot => (CheckStatus.Ok, MySqlFindingNames.BinaryLogPositionExact),
            BinaryLogCaptureMode.BeforeSnapshot or BinaryLogCaptureMode.GtidOnly => (CheckStatus.Warning, MySqlFindingNames.BinaryLogPositionApproximate),
            _ => (CheckStatus.Warning, MySqlFindingNames.BinaryLogPositionUnavailable),
        };
        run.Add(check, status, _flavor.Code(finding));
    }

    public static double? LongestLogGapHours(IEnumerable<Core.Jobs.JobSchedule> schedules)
    {
        ArgumentNullException.ThrowIfNull(schedules);
        var reference = new DateTimeOffset(2026, 1, 5, 0, 0, 0, TimeSpan.Zero);
        var times = schedules
            .SelectMany(s => Core.Jobs.JobScheduleEvaluator.Between(s, TimeZoneInfo.Utc, reference, reference.AddDays(15)))
            .Order()
            .ToList();
        if (times.Count < 2)
        {
            return null;
        }

        return times.Zip(times.Skip(1), (a, b) => (b - a).TotalHours).Max();
    }

    public static IReadOnlyList<string> MissingLogPrivileges(EngineFlavor flavor, ServerFacts facts)
    {
        ArgumentNullException.ThrowIfNull(flavor);
        ArgumentNullException.ThrowIfNull(facts);
        if (!facts.GrantsKnown)
        {
            return [];
        }

        var grants = facts.Grants;
        var missing = new List<string>();
        if (!grants.HasGlobal(MySqlBackupService.ReplicationSlave) && !grants.HasGlobal("REPLICATION REPLICA"))
        {
            missing.Add(MySqlBackupService.ReplicationSlave);
        }

        var list = flavor.IsMariaDb ? Privileges.BinlogMonitor : Privileges.ReplicationClient;
        if (!grants.HasGlobal(list) && !grants.HasGlobal(Privileges.ReplicationClient) && !grants.HasGlobal(Privileges.Super))
        {
            missing.Add(list);
        }

        if (!grants.HasGlobal(Privileges.Reload) && !grants.HasGlobal(MySqlBackupService.BinlogAdmin) && !grants.HasGlobal("BINLOG ADMIN"))
        {
            missing.Add(Privileges.Reload);
        }

        return missing;
    }

    private async Task CheckLogBackupsAsync(PreflightReportBuilder run, Core.Configuration.ServerProfile server, ServerFacts facts, MySqlSettings settings, ServerVersion? toolVersion, CancellationToken cancellationToken)
    {
        var logJobs = server.Jobs.Where(j => j.Enabled && j.Kind == BackupKind.Log).ToList();
        if (logJobs.Count == 0)
        {
            return;
        }

        var check = _flavor.Code(MySqlCheckNames.BinaryLogBackup);
        if (!facts.BinaryLogEnabled)
        {
            run.Add(check, CheckStatus.Error, _flavor.Code(MySqlFindingNames.LogBackupBinlogOff));
            return;
        }

        if (!string.Equals(facts.BinaryLogFormat, "ROW", StringComparison.OrdinalIgnoreCase))
        {
            run.Add(check, CheckStatus.Error, _flavor.Code(MySqlFindingNames.LogBackupFormat), new Dictionary<string, string> { [MySqlArgumentNames.Format] = facts.BinaryLogFormat ?? "" }, "binlog_format = " + (facts.BinaryLogFormat ?? "?"));
            return;
        }

        if (BinaryLogCapture.Decide(_flavor, facts, settings, toolVersion) != BinaryLogCaptureMode.Snapshot)
        {
            run.Add(check, CheckStatus.Error, _flavor.Code(MySqlFindingNames.LogBackupPositionNotExact));
            return;
        }

        var missing = MissingLogPrivileges(_flavor, facts);
        if (missing.Count > 0)
        {
            run.Add(check, CheckStatus.Error, _flavor.Code(MySqlFindingNames.LogBackupPrivilege), new Dictionary<string, string> { [MySqlArgumentNames.Privileges] = string.Join(", ", missing) }, "Missing: " + string.Join(", ", missing));
            return;
        }

        var tool = await _tools.LocateAsync(_flavor, ToolKind.BinaryLog, settings.ClientToolsDirectory, facts.Version, cancellationToken).ConfigureAwait(false);
        if (!tool.Found)
        {
            run.Add(check, CheckStatus.Error, _flavor.Code(MySqlFindingNames.LogBackupTool), new Dictionary<string, string> { [MySqlArgumentNames.Names] = string.Join(", ", _flavor.BinaryLogToolNames) }, "Looked for: " + string.Join(", ", _flavor.BinaryLogToolNames));
            return;
        }

        var gap = LongestLogGapHours(logJobs.Select(j => j.Schedule));
        object? expire = null;
        try
        {
            var connection = await _catalog.Connections.OpenAsync(server, cancellationToken: cancellationToken).ConfigureAwait(false);
            await using (connection.ConfigureAwait(false))
            {
                expire = await MySqlCatalog.ScalarAsync(connection, MySqlStatements.BinaryLogExpireSeconds, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (MySqlException)
        {
            expire = null;
        }

        if (gap is { } hours && expire is not null && long.TryParse(Convert.ToString(expire, System.Globalization.CultureInfo.InvariantCulture), out var seconds) && seconds > 0 && seconds < hours * 3600 * 2)
        {
            run.Add(
                check,
                CheckStatus.Warning,
                _flavor.Code(MySqlFindingNames.LogBackupRetentionShort),
                new Dictionary<string, string>
                {
                    [MySqlArgumentNames.KeptHours] = Math.Round(seconds / 3600.0, 1).ToString(System.Globalization.CultureInfo.InvariantCulture),
                    [MySqlArgumentNames.GapHours] = Math.Round(hours, 1).ToString(System.Globalization.CultureInfo.InvariantCulture),
                },
                string.Create(System.Globalization.CultureInfo.InvariantCulture, $"Binary logs are kept {seconds / 3600.0:0.#} h; the longest gap between log backups is {hours:0.#} h."));
            return;
        }

        run.Add(check, CheckStatus.Ok, _flavor.Code(MySqlFindingNames.LogBackupReady));
    }

    private static async Task<bool> CheckStagingAsync(PreflightReportBuilder run, string directory, CancellationToken cancellationToken)
    {
        var arguments = new Dictionary<string, string> { [PreflightArguments.AgentPath] = directory };
        try
        {
            Directory.CreateDirectory(directory);
            var probe = Path.Combine(directory, $"{WriteTestFilePrefix}{Guid.NewGuid():N}.tmp");
            await File.WriteAllTextAsync(probe, WriteTestFilePrefix, cancellationToken).ConfigureAwait(false);
            File.Delete(probe);
            run.Add(PreflightCheckKinds.Staging, CheckStatus.Ok, PreflightFindings.StagingWritable, arguments);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
        {
            run.Add(PreflightCheckKinds.Staging, CheckStatus.Error, PreflightFindings.StagingNotWritable, arguments, ex.Message);
            return false;
        }
    }

    private void CheckDiskSpace(PreflightReportBuilder run, string directory, List<SchemaDetails> selected, int concurrentBackups)
    {
        var sizes = selected.Select(s => s.Schema.SizeBytes).ToList();
        if (sizes.Count == 0 || sizes.Sum() <= 0)
        {
            run.Add(PreflightCheckKinds.DiskSpace, CheckStatus.Skipped, PreflightFindings.DiskSpaceSkippedSizesUnknown);
            return;
        }

        var free = FreeBytes(directory);
        if (free is null)
        {
            run.Add(PreflightCheckKinds.DiskSpace, CheckStatus.Skipped, PreflightFindings.DiskSpaceSkippedFreeSpaceUnknown,
                new Dictionary<string, string> { [PreflightArguments.AgentPath] = directory });
            return;
        }

        var required = StagingSpace.Required(sizes.Select(size => (long)(size * DumpSizeRatio)), concurrentBackups);
        var (status, finding) = StagingSpace.Verdict(free.Value, required);
        run.Add(PreflightCheckKinds.DiskSpace, status, finding, new Dictionary<string, string>
        {
            [PreflightArguments.AgentPath] = directory,
            [PreflightArguments.FreeBytes] = Format(free.Value),
            [PreflightArguments.RequiredBytes] = Format(required),
            [PreflightArguments.ConcurrentBackups] = Format(Math.Max(1, concurrentBackups)),
        });
    }

    private long? FreeBytes(string directory)
    {
        if (_fileSystem?.TryGetAvailableFreeSpace(directory) is { } known)
        {
            return known;
        }

        try
        {
            return new DriveInfo(Path.GetFullPath(directory)).AvailableFreeSpace;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }

    private static string Format(long value) => value.ToString(CultureInfo.InvariantCulture);
}
