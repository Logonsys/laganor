using System.Globalization;
using Laganor.Core;
using Laganor.Core.Catalog;
using Laganor.Core.Configuration;
using Laganor.Core.Engines;
using Laganor.Core.Preflight;
using Laganor.Engines.PostgreSql.Tools;
using Microsoft.Extensions.Options;
using Npgsql;

namespace Laganor.Engines.PostgreSql;

public sealed class PostgreSqlPreflight : IEnginePreflight
{
    public const string WriteTestFilePrefix = "laganor-write-test-";
    public const double CompressedSizeRatio = 0.5;
    public const double UncompressedSizeRatio = 1.0;

    private readonly IOptionsMonitor<LaganorOptions> _options;
    private readonly IPostgreSqlCatalog _catalog;
    private readonly IClientToolLocator _tools;
    private readonly AppPaths _paths;
    private readonly IPostgreSqlBackup? _backup;
    private readonly IToolProcessRunner? _runner;

    public PostgreSqlPreflight(
        IOptionsMonitor<LaganorOptions> options,
        IPostgreSqlCatalog catalog,
        IClientToolLocator tools,
        AppPaths paths,
        IPostgreSqlBackup? backup = null,
        IToolProcessRunner? runner = null)
    {
        _options = options;
        _catalog = catalog;
        _tools = tools;
        _paths = paths;
        _backup = backup;
        _runner = runner;
    }

    public async Task<PreflightReport> RunAsync(
        ServerProfile server,
        IProgress<PreflightCheck>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(server);

        var options = _options.CurrentValue;
        var run = new PreflightReportBuilder(progress);
        PostgreSqlSettings settings;
        try
        {
            settings = PostgreSqlSettings.From(server);
        }
        catch (EngineOperationException ex)
        {
            run.Add(PreflightCheckKinds.Connection, CheckStatus.Error, PreflightFindings.ConnectionFailed, detail: ex.Message);
            return run.Build(null);
        }

        PostgreSqlServerInfo info;
        try
        {
            info = await _catalog.GetServerInfoAsync(server, cancellationToken: cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested && ex is not ArgumentNullException)
        {
            run.Add(PreflightCheckKinds.Connection, CheckStatus.Error, PreflightFindings.ConnectionFailed,
                new Dictionary<string, string> { [PostgreSqlPreflightArguments.SslMode] = PostgreSqlSettings.FormatSslMode(settings.SslMode) },
                Describe(ex));
            return run.Build(null);
        }

        var environment = info.ToEngineEnvironment(server.Connection.Host);
        run.Add(PreflightCheckKinds.Connection, CheckStatus.Ok, PreflightFindings.Connected, new Dictionary<string, string>
        {
            [PreflightArguments.MachineName] = server.Connection.Host,
            [PreflightArguments.ProductVersion] = info.Version,
            [PreflightArguments.Edition] = info.Summary,
            [PreflightArguments.LoginName] = info.CurrentUser,
        });
        CheckTls(run, settings, info);
        CheckVersion(run, info);
        CheckManagedService(run, info);
        await CheckToolsAsync(run, settings, info, cancellationToken).ConfigureAwait(false);
        CheckStandby(run, info);
        CheckGlobals(run, settings, info, server);
        await CheckPhysicalAsync(run, server, settings, info, cancellationToken).ConfigureAwait(false);

        IReadOnlyList<DatabaseInfo> scope;
        try
        {
            scope = [.. (await _catalog.ListSelectedDatabasesAsync(server, cancellationToken).ConfigureAwait(false)).Where(d => d.Unit == BackupUnit.Database)];
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            run.Add(PreflightCheckKinds.Scope, CheckStatus.Error, PreflightFindings.DatabaseListFailed, detail: ex.Message);
            return run.Build(environment);
        }

        CheckScope(run, scope);
        var online = scope.Where(d => d.IsOnline).ToList();
        await CheckAccessAsync(run, server, info, online, cancellationToken).ConfigureAwait(false);

        var staging = options.StagingMapFor(server, _paths, sharedStaging: false).AgentDirectory;
        if (await CheckStagingAsync(run, staging, cancellationToken).ConfigureAwait(false))
        {
            CheckDiskSpace(run, options, settings, online, staging, StagingSpace.ConcurrentBackups(server));
        }

        return run.Build(environment);
    }

    internal static (CheckStatus Status, string Finding, long Required) EstimateDiskSpace(
        long freeBytes,
        IReadOnlyCollection<long> onlineSizes,
        bool dumpCompression,
        bool laganorCompression,
        int concurrentBackups)
    {
        var required = StagingSpace.Required(onlineSizes.Select(size => StagedBytes(size, dumpCompression, laganorCompression)), concurrentBackups);
        var (status, finding) = StagingSpace.Verdict(freeBytes, required);
        return (status, finding, required);
    }

    internal static long StagedBytes(long databaseBytes, bool dumpCompression, bool laganorCompression)
    {
        if (dumpCompression)
        {
            return (long)(databaseBytes * CompressedSizeRatio);
        }

        var dump = (long)(databaseBytes * UncompressedSizeRatio);
        return laganorCompression ? dump + (long)(databaseBytes * CompressedSizeRatio) : dump;
    }

    public static bool HasClusterJobs(ServerProfile server)
    {
        ArgumentNullException.ThrowIfNull(server);
        return server.Jobs.Any(j => j.Enabled && j.Unit == BackupUnit.Instance);
    }

    public static (CheckStatus Status, string Finding) SlotFinding(PhysicalSettings settings, ReplicationSlotState? slot)
    {
        ArgumentNullException.ThrowIfNull(settings);
        if (slot is null)
        {
            return (CheckStatus.Warning, PostgreSqlPreflightFindings.SlotNotYetCreated);
        }

        if (string.Equals(slot.WalStatus, "lost", StringComparison.Ordinal))
        {
            return (CheckStatus.Error, PostgreSqlErrorCodes.WalLost);
        }

        return settings.MaxSlotWalKeepSize is null or "-1"
            ? (CheckStatus.Warning, PostgreSqlPreflightFindings.SlotUnbounded)
            : (CheckStatus.Ok, PostgreSqlPreflightFindings.PhysicalReady);
    }

    private async Task CheckPhysicalAsync(PreflightReportBuilder run, ServerProfile server, PostgreSqlSettings settings, PostgreSqlServerInfo info, CancellationToken cancellationToken)
    {
        if (!HasClusterJobs(server) || _backup is null)
        {
            return;
        }

        var check = PostgreSqlPreflightChecks.PhysicalBackup;
        PhysicalSettings physical;
        try
        {
            physical = await _backup.ReadPhysicalSettingsAsync(server, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested && ex is NpgsqlException or EngineOperationException)
        {
            run.Add(check, CheckStatus.Error, PostgreSqlErrorCodes.ConnectionFailed, detail: ex.Message);
            return;
        }

        if (string.Equals(physical.WalLevel, "minimal", StringComparison.OrdinalIgnoreCase))
        {
            run.Add(check, CheckStatus.Error, PostgreSqlErrorCodes.WalLevelTooLow, detail: "wal_level = " + physical.WalLevel);
            return;
        }

        if (!info.IsSuperuser && !info.CanReplicate)
        {
            run.Add(check, CheckStatus.Error, PostgreSqlErrorCodes.ReplicationPrivilegeMissing, new Dictionary<string, string> { [PostgreSqlPreflightArguments.RoleName] = info.CurrentUser });
            return;
        }

        if (physical.MaxWalSenders < 2)
        {
            run.Add(check, CheckStatus.Error, PostgreSqlErrorCodes.WalSendersExhausted, detail: "max_wal_senders = " + physical.MaxWalSenders.ToString(CultureInfo.InvariantCulture));
            return;
        }

        var installed = await _tools.DiscoverAsync(settings.ClientToolsPaths, cancellationToken).ConfigureAwait(false);
        if (!installed.Any(t => t.IsCompatibleWith(info.Major) && t.HasAll(ClientToolSet.PhysicalBackupTools)))
        {
            run.Add(check, CheckStatus.Error, PostgreSqlErrorCodes.PhysicalToolsNotFound, new Dictionary<string, string> { [PostgreSqlPreflightArguments.RequiredMajor] = info.Major.ToString(CultureInfo.InvariantCulture) });
            return;
        }

        try
        {
            await _backup.IdentifyAsync(server, cancellationToken).ConfigureAwait(false);
        }
        catch (EngineOperationException ex)
        {
            run.Add(check, CheckStatus.Error, ex.Code, detail: ex.Message);
            return;
        }

        if (server.Jobs.Any(j => j.Enabled && j.Unit == BackupUnit.Instance && j.Kind == BackupKind.Log))
        {
            var name = Physical.PhysicalNames.SlotFor(server.Id);
            var slot = await _backup.ReadSlotAsync(server, name, cancellationToken).ConfigureAwait(false);
            var (status, finding) = SlotFinding(physical, slot);
            var arguments = new Dictionary<string, string> { [PostgreSqlPreflightArguments.SlotName] = name };
            string? detail = null;
            if (slot?.RetainedBytes is { } retained)
            {
                arguments[PostgreSqlPreflightArguments.RetainedBytes] = retained.ToString(CultureInfo.InvariantCulture);
                detail = string.Create(CultureInfo.InvariantCulture, $"Slot {name} holds {retained / (1024.0 * 1024.0):0.#} MiB of WAL on the server; max_slot_wal_keep_size = {physical.MaxSlotWalKeepSize ?? "-1"}.");
            }

            run.Add(check, status, finding, arguments, detail);
        }
        else
        {
            run.Add(check, CheckStatus.Ok, PostgreSqlPreflightFindings.PhysicalReady);
        }

        await CheckRecoveryRuntimeAsync(run, settings, info.Major, cancellationToken).ConfigureAwait(false);
    }

    private async Task CheckRecoveryRuntimeAsync(PreflightReportBuilder run, PostgreSqlSettings settings, int major, CancellationToken cancellationToken)
    {
        var check = PostgreSqlPreflightChecks.RecoveryRuntime;
        if (settings.RecoveryRuntime == RecoveryRuntime.Local)
        {
            var installed = await _tools.DiscoverAsync(settings.ClientToolsPaths, cancellationToken).ConfigureAwait(false);
            var ready = installed.Any(t => t.Version.Major == major && t.HasAll(ClientToolSet.ServerTools));
            run.Add(
                check,
                ready ? CheckStatus.Ok : CheckStatus.Warning,
                ready ? PostgreSqlPreflightFindings.RecoveryLocalReady : PostgreSqlErrorCodes.RecoveryProgramsNotFound,
                new Dictionary<string, string> { [PostgreSqlPreflightArguments.RequiredMajor] = major.ToString(CultureInfo.InvariantCulture) });
            return;
        }

        var image = settings.ContainerImageFor(major);
        var arguments = new Dictionary<string, string> { [PostgreSqlPreflightArguments.ContainerImage] = image };
        if (_runner is null)
        {
            return;
        }

        ToolResult result;
        try
        {
            result = await _runner.RunAsync(new ToolInvocation(settings.RecoveryContainerCommand, ["version"]) { Timeout = TimeSpan.FromSeconds(30) }, cancellationToken).ConfigureAwait(false);
        }
        catch (EngineOperationException ex)
        {
            run.Add(check, CheckStatus.Warning, PostgreSqlErrorCodes.RecoveryContainerUnavailable, arguments, ex.Message);
            return;
        }

        run.Add(
            check,
            result.Succeeded ? CheckStatus.Ok : CheckStatus.Warning,
            result.Succeeded ? PostgreSqlPreflightFindings.RecoveryContainerReady : PostgreSqlErrorCodes.RecoveryContainerUnavailable,
            arguments,
            result.Succeeded ? null : string.Join(" | ", result.ErrorLines.TakeLast(3)));
    }

    internal static void CheckTls(PreflightReportBuilder run, PostgreSqlSettings settings, PostgreSqlServerInfo info)
    {
        var arguments = new Dictionary<string, string> { [PostgreSqlPreflightArguments.SslMode] = PostgreSqlSettings.FormatSslMode(settings.SslMode) };
        if (!info.Ssl)
        {
            run.Add(PostgreSqlPreflightChecks.Tls, CheckStatus.Warning, PostgreSqlPreflightFindings.TlsNotUsed, arguments);
        }
        else if (settings.VerifiesServerCertificate)
        {
            run.Add(PostgreSqlPreflightChecks.Tls, CheckStatus.Ok, PostgreSqlPreflightFindings.TlsVerified, arguments);
        }
        else
        {
            run.Add(PostgreSqlPreflightChecks.Tls, CheckStatus.Warning, PostgreSqlPreflightFindings.TlsUnverified, arguments);
        }
    }

    internal static void CheckVersion(PreflightReportBuilder run, PostgreSqlServerInfo info)
    {
        var arguments = new Dictionary<string, string>
        {
            [PostgreSqlPreflightArguments.ServerVersion] = info.Version,
            [PostgreSqlPreflightArguments.SupportedRange] = PostgreSqlServerInfo.SupportedRange,
        };
        if (!info.IsSupportedVersion)
        {
            run.Add(PostgreSqlPreflightChecks.ServerVersion, CheckStatus.Error, PostgreSqlPreflightFindings.ServerVersionUnsupported, arguments);
        }
        else if (info.IsNewerThanTested)
        {
            run.Add(PostgreSqlPreflightChecks.ServerVersion, CheckStatus.Warning, PostgreSqlPreflightFindings.ServerVersionUntested, arguments);
        }
        else
        {
            run.Add(PostgreSqlPreflightChecks.ServerVersion, CheckStatus.Ok, PostgreSqlPreflightFindings.ServerVersionSupported, arguments);
        }
    }

    internal static void CheckManagedService(PreflightReportBuilder run, PostgreSqlServerInfo info)
    {
        if (info.ManagedService == ManagedService.None)
        {
            run.Add(PostgreSqlPreflightChecks.ManagedService, CheckStatus.Ok, PostgreSqlPreflightFindings.SelfManaged);
            return;
        }

        run.Add(PostgreSqlPreflightChecks.ManagedService, CheckStatus.Warning, PostgreSqlPreflightFindings.ManagedServiceDetected,
            new Dictionary<string, string>
            {
                [PostgreSqlPreflightArguments.ManagedService] = PostgreSqlServerInfo.ManagedServiceId(info.ManagedService),
                [PostgreSqlPreflightArguments.Limits] = string.Join(PreflightArguments.Separator, info.ManagedServiceLimits),
            });
    }

    internal static void CheckStandby(PreflightReportBuilder run, PostgreSqlServerInfo info)
    {
        if (!info.IsStandby)
        {
            run.Add(PostgreSqlPreflightChecks.Standby, CheckStatus.Ok, PostgreSqlPreflightFindings.Primary);
            return;
        }

        var arguments = new Dictionary<string, string>
        {
            [PostgreSqlPreflightArguments.HotStandbyFeedback] = info.HotStandbyFeedback,
            [PostgreSqlPreflightArguments.MaxStandbyStreamingDelay] = info.MaxStandbyStreamingDelay,
        };
        run.Add(
            PostgreSqlPreflightChecks.Standby,
            info.StandbyConflictsPossible ? CheckStatus.Warning : CheckStatus.Ok,
            info.StandbyConflictsPossible ? PostgreSqlPreflightFindings.StandbyConflictsPossible : PostgreSqlPreflightFindings.StandbyProtected,
            arguments);
    }

    internal static void CheckGlobals(PreflightReportBuilder run, PostgreSqlSettings settings, PostgreSqlServerInfo info, ServerProfile server)
    {
        if (!settings.BackupGlobals || server.Databases.Exclude.Contains(ArtifactNames.GlobalsUnitName, StringComparer.OrdinalIgnoreCase))
        {
            return;
        }

        var omitted = settings.RolePasswords == RolePasswordMode.Omit
                      || (settings.RolePasswords == RolePasswordMode.Auto && !info.CanReadPasswordHashes);
        var arguments = new Dictionary<string, string> { [PostgreSqlPreflightArguments.RoleName] = info.CurrentUser };
        if (settings.RolePasswords == RolePasswordMode.Include && !info.CanReadPasswordHashes)
        {
            run.Add(PostgreSqlPreflightChecks.Globals, CheckStatus.Error, PostgreSqlPreflightFindings.GlobalsWithoutRolePasswords, arguments);
        }
        else if (omitted)
        {
            run.Add(PostgreSqlPreflightChecks.Globals, CheckStatus.Warning, PostgreSqlPreflightFindings.GlobalsWithoutRolePasswords, arguments);
        }
        else
        {
            run.Add(PostgreSqlPreflightChecks.Globals, CheckStatus.Ok, PostgreSqlPreflightFindings.GlobalsWithRolePasswords, arguments);
        }
    }

    internal static void CheckScope(PreflightReportBuilder run, IReadOnlyList<DatabaseInfo> scope)
    {
        if (scope.Count == 0)
        {
            run.Add(PreflightCheckKinds.Scope, CheckStatus.Error, PreflightFindings.ScopeEmpty);
            return;
        }

        var total = scope.Sum(d => d.SizeBytes);
        var arguments = new Dictionary<string, string>
        {
            [PreflightArguments.DatabaseCount] = Format(scope.Count),
            [PreflightArguments.TotalBytes] = Format(total),
        };
        var offline = scope.Where(d => !d.IsOnline).Select(d => d.Name).ToList();
        if (offline.Count > 0)
        {
            arguments[PreflightArguments.Databases] = string.Join(PreflightArguments.Separator, offline);
            run.Add(PreflightCheckKinds.Scope, CheckStatus.Warning, PreflightFindings.ScopeHasOfflineDatabases, arguments);
        }
        else
        {
            run.Add(PreflightCheckKinds.Scope, CheckStatus.Ok, total > 0 ? PreflightFindings.ScopeOk : PreflightFindings.ScopeOkSizeUnknown, arguments);
        }
    }

    internal static void ReportAccess(PreflightReportBuilder run, PostgreSqlServerInfo info, IReadOnlyList<DatabaseAccess> access)
    {
        var arguments = new Dictionary<string, string> { [PreflightArguments.LoginName] = info.CurrentUser };
        var denied = access.Where(a => !a.CanConnect).ToList();
        var unreadable = access.Where(a => a.CanConnect && a.UnreadableTables > 0).ToList();
        if (denied.Count > 0)
        {
            run.Add(PreflightCheckKinds.BackupPermission, CheckStatus.Error, PostgreSqlPreflightFindings.DatabaseConnectDenied,
                new Dictionary<string, string>(arguments) { [PreflightArguments.Databases] = string.Join(PreflightArguments.Separator, denied.Select(d => d.Database)) },
                denied[0].ConnectError);
        }

        if (unreadable.Count > 0)
        {
            run.Add(PreflightCheckKinds.BackupPermission, CheckStatus.Error, PostgreSqlPreflightFindings.TablesNotReadable,
                new Dictionary<string, string>(arguments)
                {
                    [PreflightArguments.Databases] = string.Join(PreflightArguments.Separator, unreadable.Select(d => d.Database)),
                    [PostgreSqlPreflightArguments.Tables] = string.Join("; ", unreadable.Select(d => $"{d.Database}: {d.UnreadableSample}")),
                });
        }

        if (denied.Count == 0 && unreadable.Count == 0)
        {
            var finding = info.IsSuperuser
                ? PostgreSqlPreflightFindings.BackupPermissionSuperuser
                : info.ReadsAllData ? PostgreSqlPreflightFindings.BackupPermissionReadAllData : PreflightFindings.BackupPermissionGranted;
            run.Add(PreflightCheckKinds.BackupPermission, CheckStatus.Ok, finding,
                new Dictionary<string, string>(arguments) { [PreflightArguments.DatabaseCount] = Format(access.Count) });
        }

        var reachable = access.Where(a => a.CanConnect).ToList();
        var blocking = reachable.Where(a => a.RowLevelSecurityBlocking > 0).ToList();
        if (blocking.Count > 0)
        {
            run.Add(PostgreSqlPreflightChecks.RowLevelSecurity, CheckStatus.Error, PostgreSqlPreflightFindings.RowLevelSecurityBlocksDump,
                new Dictionary<string, string>(arguments)
                {
                    [PreflightArguments.Databases] = string.Join(PreflightArguments.Separator, blocking.Select(d => d.Database)),
                    [PostgreSqlPreflightArguments.Tables] = string.Join("; ", blocking.Select(d => $"{d.Database}: {d.RowLevelSecuritySample}")),
                });
        }
        else if (reachable.Any(a => a.RowLevelSecurityTables > 0))
        {
            run.Add(PostgreSqlPreflightChecks.RowLevelSecurity, CheckStatus.Ok, PostgreSqlPreflightFindings.RowLevelSecurityBypassed, arguments);
        }
        else
        {
            run.Add(PostgreSqlPreflightChecks.RowLevelSecurity, CheckStatus.Ok, PostgreSqlPreflightFindings.RowLevelSecurityNone, arguments);
        }

        var objects = reachable.Sum(a => a.LargeObjects);
        var hidden = reachable.Where(a => a.UnreadableLargeObjects > 0).ToList();
        var largeObjectArguments = new Dictionary<string, string>(arguments) { [PostgreSqlPreflightArguments.LargeObjectCount] = Format(objects) };
        if (hidden.Count > 0)
        {
            largeObjectArguments[PreflightArguments.Databases] = string.Join(PreflightArguments.Separator, hidden.Select(d => d.Database));
            run.Add(PostgreSqlPreflightChecks.LargeObjects, CheckStatus.Error, PostgreSqlPreflightFindings.LargeObjectsNotReadable, largeObjectArguments);
        }
        else
        {
            run.Add(PostgreSqlPreflightChecks.LargeObjects, CheckStatus.Ok,
                objects > 0 ? PostgreSqlPreflightFindings.LargeObjectsReadable : PostgreSqlPreflightFindings.LargeObjectsNone,
                largeObjectArguments);
        }
    }

    private async Task CheckToolsAsync(PreflightReportBuilder run, PostgreSqlSettings settings, PostgreSqlServerInfo info, CancellationToken cancellationToken)
    {
        var selection = await _tools.SelectAsync(settings.ClientToolsPaths, info.Major, cancellationToken).ConfigureAwait(false);
        var arguments = new Dictionary<string, string> { [PostgreSqlPreflightArguments.RequiredMajor] = Format(info.Major) };
        if (selection.Selected is { } selected)
        {
            arguments[PostgreSqlPreflightArguments.ToolDirectory] = selected.Directory;
            arguments[PostgreSqlPreflightArguments.ToolVersion] = selected.Version.Text;
            run.Add(PostgreSqlPreflightChecks.ClientTools, CheckStatus.Ok, PostgreSqlPreflightFindings.ClientToolsOk, arguments);
        }
        else if (selection.NewestInstalled is { } newest)
        {
            arguments[PostgreSqlPreflightArguments.ToolDirectory] = newest.Directory;
            arguments[PostgreSqlPreflightArguments.ToolVersion] = newest.Version.Text;
            run.Add(PostgreSqlPreflightChecks.ClientTools, CheckStatus.Error, PostgreSqlPreflightFindings.ClientToolsTooOld, arguments);
        }
        else
        {
            run.Add(PostgreSqlPreflightChecks.ClientTools, CheckStatus.Error, PostgreSqlPreflightFindings.ClientToolsNotFound, arguments);
        }
    }

    private async Task CheckAccessAsync(
        PreflightReportBuilder run,
        ServerProfile server,
        PostgreSqlServerInfo info,
        List<DatabaseInfo> online,
        CancellationToken cancellationToken)
    {
        if (online.Count == 0)
        {
            run.Add(PreflightCheckKinds.BackupPermission, CheckStatus.Skipped, PreflightFindings.BackupPermissionSkippedNoOnlineDatabases);
            return;
        }

        var access = new List<DatabaseAccess>();
        try
        {
            foreach (var database in online)
            {
                access.Add(await _catalog.GetDatabaseAccessAsync(server, database.Name, cancellationToken).ConfigureAwait(false));
            }
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            run.Add(PreflightCheckKinds.BackupPermission, CheckStatus.Warning, PreflightFindings.BackupPermissionQueryFailed,
                new Dictionary<string, string> { [PreflightArguments.LoginName] = info.CurrentUser }, ex.Message);
            return;
        }

        ReportAccess(run, info, access);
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

    private static void CheckDiskSpace(
        PreflightReportBuilder run,
        LaganorOptions options,
        PostgreSqlSettings settings,
        List<DatabaseInfo> online,
        string directory,
        int concurrentBackups)
    {
        var sizes = online.Select(d => d.SizeBytes).ToList();
        if (sizes.Count == 0 || sizes.Sum() <= 0)
        {
            run.Add(PreflightCheckKinds.DiskSpace, CheckStatus.Skipped, PreflightFindings.DiskSpaceSkippedSizesUnknown);
            return;
        }

        long free;
        try
        {
            free = new DriveInfo(Path.GetFullPath(directory)).AvailableFreeSpace;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            run.Add(PreflightCheckKinds.DiskSpace, CheckStatus.Skipped, PreflightFindings.DiskSpaceSkippedFreeSpaceUnknown,
                new Dictionary<string, string> { [PreflightArguments.AgentPath] = directory });
            return;
        }

        var dumpCompression = options.Backup.Compression && settings.DumpCompression != DumpCompressionMethod.None;
        var (status, finding, required) = EstimateDiskSpace(free, sizes, dumpCompression, options.Backup.Compression && !dumpCompression, concurrentBackups);
        run.Add(PreflightCheckKinds.DiskSpace, status, finding, new Dictionary<string, string>
        {
            [PreflightArguments.AgentPath] = directory,
            [PreflightArguments.FreeBytes] = Format(free),
            [PreflightArguments.RequiredBytes] = Format(required),
            [PreflightArguments.ConcurrentBackups] = Format(Math.Max(1, concurrentBackups)),
        });
    }

    private static string Describe(Exception exception)
        => exception is EngineOperationException engine ? $"{engine.Code}: {engine.Message}" : exception.Message;

    private static string Format(long value) => value.ToString(CultureInfo.InvariantCulture);
}
