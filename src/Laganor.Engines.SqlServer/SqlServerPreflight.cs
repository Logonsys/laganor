using System.Globalization;
using Laganor.Core;
using Laganor.Core.Configuration;
using Laganor.Core.Engines;
using Laganor.Core.Platform;
using Laganor.Core.Preflight;
using Laganor.Core.Staging;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Options;

namespace Laganor.Engines.SqlServer;

public sealed class SqlServerPreflight : IEnginePreflight
{
    public const long MaxProbeDatabaseBytes = 1024L * 1024 * 1024;
    public const string ProbeDatabase = "model";
    public const string ProbeFilePrefix = "laganor-preflight-";
    public const string WriteTestFilePrefix = "laganor-write-test-";
    public const double CompressedSizeRatio = 0.3;
    public const double UncompressedSizeRatio = 0.75;

    private readonly IOptionsMonitor<LaganorOptions> _options;
    private readonly ISqlServerCatalog _catalog;
    private readonly ISqlServerBackup _backup;
    private readonly AppPaths _paths;
    private readonly IHostIdentity? _hostIdentity;

    public SqlServerPreflight(
        IOptionsMonitor<LaganorOptions> options,
        ISqlServerCatalog catalog,
        ISqlServerBackup backup,
        AppPaths paths,
        IHostIdentity? hostIdentity = null,
        StagingShares? shares = null)
    {
        _options = options;
        _catalog = catalog;
        _backup = backup;
        _paths = paths;
        _hostIdentity = hostIdentity;
        _shares = shares;
    }

    private readonly StagingShares? _shares;

    public async Task<PreflightReport> RunAsync(
        ServerProfile server,
        IProgress<PreflightCheck>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(server);

        var options = _options.CurrentValue;
        var run = new PreflightReportBuilder(progress);

        var test = await _catalog.TestConnectionAsync(server, cancellationToken: cancellationToken).ConfigureAwait(false);
        if (!test.Success)
        {
            run.Add(PreflightCheckKinds.Connection, CheckStatus.Error, PreflightFindings.ConnectionFailed, detail: test.ErrorDetail);
            return run.Build(null);
        }

        SqlServerEnvironment environment;
        try
        {
            environment = await _catalog.GetSqlServerEnvironmentAsync(server, cancellationToken: cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            run.Add(PreflightCheckKinds.Connection, CheckStatus.Error, PreflightFindings.EnvironmentUnreadable, detail: ex.Message);
            return run.Build(null);
        }

        var engineEnvironment = environment.ToEngineEnvironment();
        run.Add(PreflightCheckKinds.Connection, CheckStatus.Ok, PreflightFindings.Connected, new Dictionary<string, string>
        {
            [PreflightArguments.MachineName] = environment.MachineName,
            [PreflightArguments.Edition] = environment.Edition,
            [PreflightArguments.ProductVersion] = environment.ProductVersion,
            [PreflightArguments.LoginName] = environment.LoginName,
        });
        run.Add(
            PreflightCheckKinds.Version,
            CheckStatus.Ok,
            environment.SupportsBackupCompression ? SqlServerPreflightFindings.VersionCompressionAvailable : SqlServerPreflightFindings.VersionCompressionUnavailable,
            new Dictionary<string, string>
            {
                [PreflightArguments.ProductName] = SqlServerProduct.Name(environment.ProductVersion, environment.Edition) ?? environment.Edition,
                [PreflightArguments.Edition] = environment.Edition,
                [PreflightArguments.ProductVersion] = environment.ProductVersion,
            });

        var sqlServerIsRemote = CheckLocation(run, environment);

        IReadOnlyList<DatabaseInfo> scope;
        try
        {
            scope = await _catalog.ListSelectedDatabasesAsync(server, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            run.Add(PreflightCheckKinds.Scope, CheckStatus.Error, PreflightFindings.DatabaseListFailed, detail: ex.Message);
            return run.Build(engineEnvironment);
        }

        var online = scope.Where(d => d.IsOnline).ToList();
        CheckScope(run, scope);
        await CheckBackupPermissionAsync(run, server, environment, online, cancellationToken).ConfigureAwait(false);

        if (options.Backup.Compression && !environment.SupportsBackupCompression)
        {
            run.Add(SqlServerPreflightChecks.Compression, CheckStatus.Ok, SqlServerPreflightFindings.CompressionUnsupported,
                new Dictionary<string, string> { [PreflightArguments.Edition] = environment.Edition });
        }

        await CheckAvailabilityAsync(run, server, scope, cancellationToken).ConfigureAwait(false);
        if (server.DirectWrite is { } direct)
        {
            var certificateExists = direct.NativeEncryptionCertificate is { } certificate
                && await _backup.CertificateExistsAsync(server, certificate, cancellationToken).ConfigureAwait(false);
            var finding = DirectWriteFinding(environment, direct.NativeEncryptionCertificate, certificateExists, online, options.Backup.Compression);
            run.Add(SqlServerPreflightChecks.DirectWrite, finding.Status, finding.Finding, new Dictionary<string, string>
            {
                [PreflightArguments.Edition] = environment.Edition,
                [SqlServerPreflightArguments.Databases] = finding.Detail ?? "",
            }, finding.Detail, permanent: true);
            if (finding.Status == CheckStatus.Error)
            {
                return run.Build(engineEnvironment);
            }
        }

        var map = options.StagingMapFor(server, _paths);
        var stagingWritable = await CheckStagingAsync(run, map, cancellationToken).ConfigureAwait(false);
        if (stagingWritable && map.Share is not null)
        {
            var compressedSizes = options.Backup.Compression && environment.SupportsBackupCompression;
            stagingWritable = await CheckShareAsync(run, map, online.Select(d => d.SizeBytes).ToList(), compressedSizes, cancellationToken).ConfigureAwait(false);
        }

        if (stagingWritable)
        {
            var localPathOnRemoteServer = sqlServerIsRemote == true && !map.IsMapped && !IsUncPath(map.AgentDirectory);
            await CheckServerWriteAsync(run, server, environment, online, map, options.Backup.Compression, localPathOnRemoteServer, cancellationToken)
                .ConfigureAwait(false);
            CheckDiskSpace(run, options, environment, online, map.AgentDirectory, StagingSpace.ConcurrentBackups(server));
        }
        else
        {
            run.Add(PreflightCheckKinds.ServerWriteAccess, CheckStatus.Skipped, PreflightFindings.ServerWriteSkippedStagingNotWritable);
            run.Add(PreflightCheckKinds.ServerFileReadable, CheckStatus.Skipped, PreflightFindings.ServerFileReadSkipped);
        }

        return run.Build(engineEnvironment);
    }

    public static bool IsUncPath(string path)
        => path.TrimStart().StartsWith(@"\\", StringComparison.Ordinal);

    internal static string ClassifyProbeFailure(IReadOnlyList<SqlErrorInfo> errors, out int operatingSystemError)
    {
        var primary = SqlErrors.PrimaryDeviceError(errors);
        operatingSystemError = SqlErrors.OperatingSystemError(primary.Message);
        return operatingSystemError switch
        {
            5 => PreflightFindings.ServerWriteAccessDenied,
            2 or 3 => PreflightFindings.ServerWritePathNotFound,
            51 or 53 or 64 or 67 => PreflightFindings.ServerWriteNetworkPathUnreachable,
            1265 or 1311 or 1326 or 1385 => PreflightFindings.ServerWriteShareAuthenticationFailed,
            112 => PreflightFindings.ServerWriteDiskFull,
            _ => PreflightFindings.ServerWriteFailed,
        };
    }

    internal static (CheckStatus Status, string Finding, long Required) EstimateDiskSpace(
        long freeBytes,
        IReadOnlyCollection<long> onlineSizes,
        bool nativeCompression,
        bool laganorCompression,
        int concurrentBackups)
    {
        var required = StagingSpace.Required(onlineSizes.Select(size => StagedBytes(size, nativeCompression, laganorCompression)), concurrentBackups);
        var (status, finding) = StagingSpace.Verdict(freeBytes, required);
        return (status, finding, required);
    }

    internal static long StagedBytes(long databaseBytes, bool nativeCompression, bool laganorCompression)
    {
        if (nativeCompression)
        {
            return (long)(databaseBytes * CompressedSizeRatio);
        }

        var backup = (long)(databaseBytes * UncompressedSizeRatio);
        return laganorCompression ? backup + (long)(databaseBytes * CompressedSizeRatio) : backup;
    }

    private bool? CheckLocation(PreflightReportBuilder run, SqlServerEnvironment environment)
    {
        if (_hostIdentity is null || string.IsNullOrWhiteSpace(environment.MachineName))
        {
            run.Add(PreflightCheckKinds.ServerLocation, CheckStatus.Skipped, PreflightFindings.ServerLocationUnknown);
            return null;
        }

        var arguments = new Dictionary<string, string> { [PreflightArguments.MachineName] = environment.MachineName };
        if (_hostIdentity.IsThisMachine(environment.MachineName))
        {
            run.Add(PreflightCheckKinds.ServerLocation, CheckStatus.Ok, PreflightFindings.ServerIsLocal, arguments);
            return false;
        }

        run.Add(PreflightCheckKinds.ServerLocation, CheckStatus.Ok, PreflightFindings.ServerIsRemote, arguments);
        return true;
    }

    public static (CheckStatus Status, string Finding, string? Detail) DirectWriteFinding(
        SqlServerEnvironment environment,
        string? certificate,
        bool certificateExists,
        IReadOnlyList<DatabaseInfo> databases,
        bool compression)
    {
        ArgumentNullException.ThrowIfNull(environment);
        ArgumentNullException.ThrowIfNull(databases);
        if (environment.IsExpress)
        {
            return (CheckStatus.Error, SqlServerDirectWriteCodes.ExpressUnsupported, null);
        }

        if (!environment.SupportsBackupToS3)
        {
            return (CheckStatus.Error, SqlServerDirectWriteCodes.NeedsSqlServer2022, null);
        }

        if (certificate is not null && !environment.SupportsBackupEncryption)
        {
            return (CheckStatus.Error, SqlServerDirectWriteCodes.EncryptionUnavailable, null);
        }

        if (certificate is not null && !certificateExists)
        {
            return (CheckStatus.Error, SqlServerDirectWriteCodes.CertificateMissing, certificate);
        }

        var limit = SqlServerBackupService.MaxUrlBackupBytes(compression && environment.SupportsBackupCompression);
        var tooLarge = databases.Where(d => d.SizeBytes > limit).Select(d => d.Name).Order(StringComparer.OrdinalIgnoreCase).ToList();
        if (tooLarge.Count > 0)
        {
            return (CheckStatus.Warning, SqlServerDirectWriteCodes.TooLarge, string.Join(", ", tooLarge));
        }

        return certificate is null
            ? (CheckStatus.Warning, SqlServerPreflightFindings.DirectWriteUnencrypted, null)
            : (CheckStatus.Warning, SqlServerPreflightFindings.DirectWriteNativeEncryption, certificate);
    }

    public static (CheckStatus Status, string Finding, IReadOnlyList<string> Elsewhere)? AvailabilityFinding(
        IReadOnlyDictionary<string, AvailabilityReplica> inScope,
        bool followPreference)
    {
        ArgumentNullException.ThrowIfNull(inScope);
        if (inScope.Count == 0)
        {
            return null;
        }

        var elsewhere = inScope.Where(p => !p.Value.IsPreferred).Select(p => p.Key).Order(StringComparer.OrdinalIgnoreCase).ToList();
        if (elsewhere.Count == 0)
        {
            return (CheckStatus.Ok, SqlServerPreflightFindings.AvailabilityBackedUpHere, elsewhere);
        }

        return followPreference
            ? (CheckStatus.Ok, SqlServerPreflightFindings.AvailabilitySomeElsewhere, elsewhere)
            : (CheckStatus.Warning, SqlServerPreflightFindings.AvailabilityPreferenceIgnored, elsewhere);
    }

    private async Task CheckAvailabilityAsync(PreflightReportBuilder run, ServerProfile server, IReadOnlyList<DatabaseInfo> scope, CancellationToken cancellationToken)
    {
        IReadOnlyDictionary<string, AvailabilityReplica> replicas;
        try
        {
            replicas = await _catalog.GetAvailabilityAsync(server, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested && ex is SqlException or InvalidOperationException)
        {
            return;
        }

        var inScope = scope
            .Where(d => replicas.ContainsKey(d.Name))
            .ToDictionary(d => d.Name, d => replicas[d.Name], StringComparer.OrdinalIgnoreCase);
        if (AvailabilityFinding(inScope, SqlServerSettings.From(server).FollowBackupPreference) is not { } finding)
        {
            return;
        }

        var secondary = inScope.Values.Any(r => !r.IsPrimary);
        run.Add(
            SqlServerPreflightChecks.AvailabilityGroup,
            finding.Status,
            finding.Finding,
            new Dictionary<string, string>
            {
                [SqlServerPreflightArguments.Databases] = inScope.Count.ToString(CultureInfo.InvariantCulture),
                [SqlServerPreflightArguments.Role] = secondary ? "secondary" : "primary",
            },
            finding.Elsewhere.Count == 0 ? null : string.Join(", ", finding.Elsewhere));
    }

    private static void CheckScope(PreflightReportBuilder run, IReadOnlyList<DatabaseInfo> scope)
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

    private async Task CheckBackupPermissionAsync(
        PreflightReportBuilder run,
        ServerProfile server,
        SqlServerEnvironment environment,
        List<DatabaseInfo> online,
        CancellationToken cancellationToken)
    {
        if (online.Count == 0)
        {
            run.Add(PreflightCheckKinds.BackupPermission, CheckStatus.Skipped, PreflightFindings.BackupPermissionSkippedNoOnlineDatabases);
            return;
        }

        var arguments = new Dictionary<string, string> { [PreflightArguments.LoginName] = environment.LoginName };
        try
        {
            var access = await _catalog.GetBackupAccessAsync(server, [.. online.Select(d => d.Name)], cancellationToken)
                .ConfigureAwait(false);
            var denied = access.Where(a => !a.CanBackup).Select(a => a.Database).ToList();
            if (denied.Count > 0)
            {
                arguments[PreflightArguments.Databases] = string.Join(PreflightArguments.Separator, denied);
                run.Add(PreflightCheckKinds.BackupPermission, CheckStatus.Error, SqlServerPreflightFindings.BackupPermissionDenied, arguments);
            }
            else if (environment.IsSysAdmin)
            {
                run.Add(PreflightCheckKinds.BackupPermission, CheckStatus.Ok, SqlServerPreflightFindings.BackupPermissionGrantedSysAdmin, arguments);
            }
            else
            {
                arguments[PreflightArguments.DatabaseCount] = Format(online.Count);
                run.Add(PreflightCheckKinds.BackupPermission, CheckStatus.Ok, PreflightFindings.BackupPermissionGranted, arguments);
            }
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            run.Add(PreflightCheckKinds.BackupPermission, CheckStatus.Warning, PreflightFindings.BackupPermissionQueryFailed, arguments, ex.Message);
        }

        run.Add(
            SqlServerPreflightChecks.VerifyPermission,
            environment.MayVerifyBackups ? CheckStatus.Ok : CheckStatus.Warning,
            environment.MayVerifyBackups ? SqlServerPreflightFindings.VerifyPermissionGranted : SqlServerPreflightFindings.VerifyPermissionMissing,
            new Dictionary<string, string> { [PreflightArguments.LoginName] = environment.LoginName });
    }

    private static async Task<bool> CheckStagingAsync(PreflightReportBuilder run, StagingPathMap map, CancellationToken cancellationToken)
    {
        var arguments = new Dictionary<string, string> { [PreflightArguments.AgentPath] = map.AgentDirectory };
        try
        {
            Directory.CreateDirectory(map.AgentDirectory);
            var probe = map.AgentPath($"{WriteTestFilePrefix}{Guid.NewGuid():N}.tmp");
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

    private async Task<bool> CheckShareAsync(PreflightReportBuilder run, StagingPathMap map, List<long> sizes, bool compressed, CancellationToken cancellationToken)
    {
        var share = map.Share!;
        var arguments = new Dictionary<string, string>
        {
            [PreflightArguments.Share] = share.Address,
            [PreflightArguments.ShareAccount] = ShareAccount(share),
            [PreflightArguments.ServerPath] = map.ServerDirectory,
            [PreflightArguments.ShareRoot] = share.ServerRoot,
        };
        try
        {
            var folder = map.ShareFolder;
            var session = await ShareStaging.Required(_shares).OpenAsync(share, cancellationToken).ConfigureAwait(false);
            await using (session.ConfigureAwait(false))
            {
                arguments[PreflightArguments.ShareDialect] = session.Connection.Dialect;
                if (folder.Length > 0)
                {
                    await session.CreateFolderAsync(folder, cancellationToken).ConfigureAwait(false);
                }

                var probe = map.SharePath($"{WriteTestFilePrefix}{Guid.NewGuid():N}.tmp");
                var stream = await session.OpenWriteAsync(probe, 0, cancellationToken).ConfigureAwait(false);
                await using (stream.ConfigureAwait(false))
                {
                    await stream.WriteAsync(System.Text.Encoding.ASCII.GetBytes(WriteTestFilePrefix), cancellationToken).ConfigureAwait(false);
                }

                await session.DeleteAsync(probe, cancellationToken).ConfigureAwait(false);
                var space = await session.SpaceAsync(folder, cancellationToken).ConfigureAwait(false);
                arguments[PreflightArguments.FreeBytes] = Format(space.FreeBytes);
                var required = sizes.Count == 0 ? 0 : (long)(sizes.Max() * (compressed ? CompressedSizeRatio : UncompressedSizeRatio));
                arguments[PreflightArguments.RequiredBytes] = Format(required);
                if (required > 0 && space.FreeBytes < required)
                {
                    run.Add(PreflightCheckKinds.StagingShare, CheckStatus.Warning, StagingShareCodes.DiskLow, arguments);
                }
                else if (!session.Connection.IsEncrypted)
                {
                    run.Add(PreflightCheckKinds.StagingShare, CheckStatus.Warning, StagingShareCodes.NotEncrypted, arguments);
                }
                else
                {
                    run.Add(PreflightCheckKinds.StagingShare, CheckStatus.Ok, PreflightFindings.ShareReady, arguments);
                }

                return true;
            }
        }
        catch (InvalidOperationException ex)
        {
            run.Add(PreflightCheckKinds.StagingShare, CheckStatus.Error, StagingShareCodes.FolderOutside, arguments, ex.Message);
        }
        catch (EngineOperationException ex)
        {
            run.Add(PreflightCheckKinds.StagingShare, CheckStatus.Error, ex.Code, arguments, ex.Message);
        }
        catch (StagingShareException ex)
        {
            run.Add(PreflightCheckKinds.StagingShare, CheckStatus.Error, ex.Code, arguments, ex.Message);
        }

        run.Add(PreflightCheckKinds.ServerWriteAccess, CheckStatus.Skipped, PreflightFindings.ServerWriteSkippedStagingNotWritable);
        run.Add(PreflightCheckKinds.ServerFileReadable, CheckStatus.Skipped, PreflightFindings.ServerFileReadSkipped);
        return false;
    }

    internal static string ShareAccount(StagingShareSettings share)
        => string.IsNullOrWhiteSpace(share.Domain) ? share.UserName : share.Domain + @"\" + share.UserName;

    private async Task ReportShareProbeResultAsync(PreflightReportBuilder run, StagingPathMap map, string fileName, Dictionary<string, string> arguments, CancellationToken cancellationToken)
    {
        try
        {
            var session = await ShareStaging.Required(_shares).OpenAsync(map.Share!, cancellationToken).ConfigureAwait(false);
            await using (session.ConfigureAwait(false))
            {
                var remote = map.SharePath(fileName);
                if (await session.GetAsync(remote, cancellationToken).ConfigureAwait(false) is null)
                {
                    run.Add(PreflightCheckKinds.ServerWriteAccess, CheckStatus.Ok, PreflightFindings.ServerWriteOk, arguments);
                    run.Add(PreflightCheckKinds.ServerFileReadable, CheckStatus.Error, PreflightFindings.ServerWriteFileNotVisible, arguments);
                    return;
                }

                run.Add(PreflightCheckKinds.ServerWriteAccess, CheckStatus.Ok, PreflightFindings.ServerWriteOk, arguments);
                var stream = await session.OpenReadAsync(remote, 0, cancellationToken).ConfigureAwait(false);
                await using (stream.ConfigureAwait(false))
                {
                    _ = await stream.ReadAsync(new byte[1], cancellationToken).ConfigureAwait(false);
                }

                run.Add(PreflightCheckKinds.ServerFileReadable, CheckStatus.Ok, PreflightFindings.ServerFileReadableOk, arguments);
            }
        }
        catch (Exception ex) when (ex is StagingShareException or EngineOperationException)
        {
            run.Add(PreflightCheckKinds.ServerFileReadable, CheckStatus.Error, PreflightFindings.ServerWriteFileNotReadable, arguments, ex.Message);
        }
    }

    private async Task CheckServerWriteAsync(
        PreflightReportBuilder run,
        ServerProfile server,
        SqlServerEnvironment environment,
        List<DatabaseInfo> online,
        StagingPathMap map,
        bool compression,
        bool localPathOnRemoteServer,
        CancellationToken cancellationToken)
    {
        var candidates = new List<string> { ProbeDatabase };
        var smallest = online.Where(d => d.SizeBytes <= MaxProbeDatabaseBytes).OrderBy(d => d.SizeBytes).FirstOrDefault();
        if (smallest is not null && !candidates.Contains(smallest.Name, StringComparer.OrdinalIgnoreCase))
        {
            candidates.Add(smallest.Name);
        }

        var fileName = $"{ProbeFilePrefix}{Guid.NewGuid():N}{SqlServerEngine.BackupExtension}";
        var agentPath = map.AgentPath(fileName);
        var arguments = new Dictionary<string, string>
        {
            [PreflightArguments.AgentPath] = agentPath,
            [PreflightArguments.ServerPath] = map.ServerPath(fileName),
        };
        if (environment.ServiceAccount is { } serviceAccount)
        {
            arguments[PreflightArguments.ServiceAccount] = serviceAccount;
        }

        try
        {
            foreach (var database in candidates)
            {
                arguments[PreflightArguments.Database] = database;
                try
                {
                    await _backup.ProbeBackupAsync(server, map, database, agentPath, compression, cancellationToken).ConfigureAwait(false);
                }
                catch (SqlException ex) when (SqlErrors.IsPermissionError(SqlErrors.Describe(ex)))
                {
                    continue;
                }
                catch (SqlException ex) when (!cancellationToken.IsCancellationRequested)
                {
                    var errors = SqlErrors.Describe(ex);
                    var finding = ClassifyProbeFailure(errors, out var osError);
                    arguments[SqlServerPreflightArguments.ErrorNumber] = Format(SqlErrors.PrimaryDeviceError(errors).Number);
                    if (osError != 0)
                    {
                        arguments[PreflightArguments.OperatingSystemError] = Format(osError);
                    }

                    run.Add(
                        PreflightCheckKinds.ServerWriteAccess,
                        CheckStatus.Error,
                        localPathOnRemoteServer ? PreflightFindings.ServerWriteLocalPathOnRemoteServer : finding,
                        arguments,
                        ex.Message);
                    SkipRead(run);
                    return;
                }
                catch (Exception ex) when (!cancellationToken.IsCancellationRequested && ex is not OperationCanceledException)
                {
                    run.Add(PreflightCheckKinds.ServerWriteAccess, CheckStatus.Error, PreflightFindings.ServerWriteFailed, arguments, ex.Message);
                    SkipRead(run);
                    return;
                }

                if (map.Share is not null)
                {
                    await ReportShareProbeResultAsync(run, map, fileName, arguments, cancellationToken).ConfigureAwait(false);
                }
                else
                {
                    ReportProbeResult(run, agentPath, localPathOnRemoteServer, arguments);
                }

                return;
            }

            arguments.Remove(PreflightArguments.Database);
            run.Add(PreflightCheckKinds.ServerWriteAccess, CheckStatus.Skipped, PreflightFindings.ServerWriteSkippedNoProbeDatabase, arguments);
            SkipRead(run);
        }
        finally
        {
            SqlServerBackupService.TryDeleteFile(agentPath);
            await ShareStaging.RemoveAsync(_shares, map, agentPath).ConfigureAwait(false);
        }
    }

    private static void ReportProbeResult(
        PreflightReportBuilder run,
        string agentPath,
        bool localPathOnRemoteServer,
        Dictionary<string, string> arguments)
    {
        if (!File.Exists(agentPath))
        {
            if (localPathOnRemoteServer)
            {
                run.Add(PreflightCheckKinds.ServerWriteAccess, CheckStatus.Error, PreflightFindings.ServerWriteLocalPathOnRemoteServer, arguments);
                SkipRead(run);
                return;
            }

            run.Add(PreflightCheckKinds.ServerWriteAccess, CheckStatus.Ok, PreflightFindings.ServerWriteOk, arguments);
            run.Add(PreflightCheckKinds.ServerFileReadable, CheckStatus.Error, PreflightFindings.ServerWriteFileNotVisible, arguments);
            return;
        }

        run.Add(PreflightCheckKinds.ServerWriteAccess, CheckStatus.Ok, PreflightFindings.ServerWriteOk, arguments);
        try
        {
            using var stream = new FileStream(agentPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            _ = stream.ReadByte();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            run.Add(PreflightCheckKinds.ServerFileReadable, CheckStatus.Error, PreflightFindings.ServerWriteFileNotReadable, arguments, ex.Message);
            return;
        }

        run.Add(PreflightCheckKinds.ServerFileReadable, CheckStatus.Ok, PreflightFindings.ServerFileReadableOk, arguments);
    }

    private static void SkipRead(PreflightReportBuilder run)
        => run.Add(PreflightCheckKinds.ServerFileReadable, CheckStatus.Skipped, PreflightFindings.ServerFileReadSkipped);

    private static void CheckDiskSpace(
        PreflightReportBuilder run,
        LaganorOptions options,
        SqlServerEnvironment environment,
        List<DatabaseInfo> online,
        string agentDirectory,
        int concurrentBackups)
    {
        var sizes = online.Select(d => d.SizeBytes).ToList();
        if (sizes.Count == 0 || sizes.Sum() <= 0)
        {
            run.Add(PreflightCheckKinds.DiskSpace, CheckStatus.Skipped, PreflightFindings.DiskSpaceSkippedSizesUnknown);
            return;
        }

        if (!TryGetFreeBytes(agentDirectory, out var free))
        {
            run.Add(PreflightCheckKinds.DiskSpace, CheckStatus.Skipped, PreflightFindings.DiskSpaceSkippedFreeSpaceUnknown,
                new Dictionary<string, string> { [PreflightArguments.AgentPath] = agentDirectory });
            return;
        }

        var native = options.Backup.Compression && environment.SupportsBackupCompression;
        var (status, finding, required) = EstimateDiskSpace(free, sizes, native, options.Backup.Compression && !native, concurrentBackups);
        run.Add(PreflightCheckKinds.DiskSpace, status, finding, new Dictionary<string, string>
        {
            [PreflightArguments.AgentPath] = agentDirectory,
            [PreflightArguments.FreeBytes] = Format(free),
            [PreflightArguments.RequiredBytes] = Format(required),
            [PreflightArguments.ConcurrentBackups] = Format(Math.Max(1, concurrentBackups)),
        });
    }

    private static bool TryGetFreeBytes(string directory, out long freeBytes)
    {
        freeBytes = 0;
        try
        {
            var full = Path.GetFullPath(directory);
            if (IsUncPath(full))
            {
                return false;
            }

            freeBytes = new DriveInfo(full).AvailableFreeSpace;
            return freeBytes >= 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return false;
        }
    }

    private static string Format(long value) => value.ToString(CultureInfo.InvariantCulture);
}
