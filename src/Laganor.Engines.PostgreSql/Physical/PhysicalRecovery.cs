using System.Globalization;
using Laganor.Core.Chains;
using Laganor.Core.Configuration;
using Laganor.Core.Platform;
using Laganor.Core.Restore;
using Laganor.Engines.PostgreSql.Tools;
using Microsoft.Extensions.Logging;

namespace Laganor.Engines.PostgreSql.Physical;

public sealed record PhysicalRecoveryRequest
{
    public required ServerProfile Server { get; init; }

    public required string WorkDirectory { get; init; }

    public required ChainRestoreStep Full { get; init; }

    public IReadOnlyList<ChainRestoreStep> Logs { get; init; } = [];

    public required string Database { get; init; }

    public DateTimeOffset? StopAtUtc { get; init; }
}

public sealed partial class PhysicalRecovery
{
    public const string ContainerRoot = "/var/lib/postgresql/laganor";
    public const string DumpFileName = "recovered.dump";
    public const string LogFileName = "recovery.log";
    public const int Port = 5432;
    public const int MaxSocketPathLength = 107;
    public const string TargetNotReachedText = "recovery ended before configured recovery target was reached";
    public static readonly TimeSpan StartDrain = TimeSpan.FromSeconds(2);
    public static readonly TimeSpan CommandTimeout = TimeSpan.FromMinutes(30);
    public static readonly TimeSpan DefaultRecoveryTimeout = TimeSpan.FromHours(24);

    public const string DefaultSignInRole = "postgres";

    private const string SuperuserSql = "SELECT rolname FROM pg_authid WHERE oid = 10";

    public static readonly TimeSpan SignInRetryInterval = TimeSpan.FromSeconds(1);

    private static readonly string[] StillStartingMessages = ["the database system is starting up", "the database system is not yet accepting connections", "the database system is not accepting connections"];

    private readonly IClientToolLocator _tools;
    private readonly IToolProcessRunner _runner;
    private readonly IDataDirectoryHardening _hardening;
    private readonly TimeProvider _time;
    private readonly ILogger<PhysicalRecovery> _logger;

    public PhysicalRecovery(IClientToolLocator tools, IToolProcessRunner runner, IDataDirectoryHardening hardening, TimeProvider time, ILogger<PhysicalRecovery> logger)
    {
        _tools = tools;
        _runner = runner;
        _hardening = hardening;
        _time = time;
        _logger = logger;
    }

    public static bool IsStillStarting(IEnumerable<string> errorLines)
        => errorLines.Any(line => StillStartingMessages.Any(message => line.Contains(message, StringComparison.Ordinal)));

    public static RecoveryTargetKind TargetFor(DateTimeOffset? stopAtUtc, int logCount)
        => stopAtUtc is not null ? RecoveryTargetKind.Time : logCount == 0 ? RecoveryTargetKind.Immediate : RecoveryTargetKind.Latest;

    public static int MajorOf(ChainArtifact full)
    {
        ArgumentNullException.ThrowIfNull(full);
        return full.Metadata.TryGetValue(PhysicalNames.ServerMajor, out var text) && int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var major)
            ? major
            : throw new RestoreException(PostgreSqlErrorCodes.PhysicalBackupDamaged, "The cluster backup does not record the major version of its server.");
    }

    public async Task<string> RecoverDatabaseAsync(PhysicalRecoveryRequest request, IProgress<int>? percent = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var settings = PostgreSqlSettings.From(request.Server);
        var major = MajorOf(request.Full.Artifact);
        var work = Path.GetFullPath(request.WorkDirectory);
        Directory.CreateDirectory(work);
        _hardening.Apply(work);
        var runtime = settings.RecoveryRuntime == RecoveryRuntime.Container ? "container" : "local";
        LogRecoveryStarting(request.Database, runtime, major);
        var data = Path.Combine(work, "data");
        var oids = await PrepareAsync(request, work, data, cancellationToken).ConfigureAwait(false);
        percent?.Report(30);
        var target = TargetFor(request.StopAtUtc, request.Logs.Count);
        var dump = Path.Combine(work, DumpFileName);
        if (settings.RecoveryRuntime == RecoveryRuntime.Container)
        {
            await RecoverInContainerAsync(request, settings, major, work, data, oids, target, dump, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            _hardening.Apply(data);
            await RecoverLocallyAsync(request, settings, major, work, data, oids, target, dump, cancellationToken).ConfigureAwait(false);
        }

        percent?.Report(100);
        return dump;
    }

    private static async Task<IReadOnlyList<string>> PrepareAsync(PhysicalRecoveryRequest request, string work, string data, CancellationToken cancellationToken)
    {
        var parts = Path.Combine(work, "parts");
        try
        {
            var files = await PhysicalArchive.ExtractFlatAsync(request.Full.Path, parts, PostgreSqlBackupService.IsInstanceEntry, cancellationToken).ConfigureAwait(false);
            var baseTar = files.Single(f => Path.GetFileName(f).StartsWith(PhysicalNames.BaseEntry, StringComparison.Ordinal));
            await PhysicalArchive.ExtractTreeAsync(baseTar, data, cancellationToken).ConfigureAwait(false);
            File.Delete(baseTar);
            var walDirectory = Path.Combine(data, "pg_wal");
            Directory.CreateDirectory(walDirectory);
            if (files.FirstOrDefault(f => Path.GetFileName(f).StartsWith(PhysicalNames.WalEntry, StringComparison.Ordinal)) is { } walTar)
            {
                await PhysicalArchive.ExtractTreeAsync(walTar, walDirectory, cancellationToken).ConfigureAwait(false);
                File.Delete(walTar);
            }

            var oids = new List<string>();
            foreach (var tablespace in files.Where(f => char.IsAsciiDigit(Path.GetFileName(f)[0])))
            {
                var oid = Path.GetFileName(tablespace).Split('.')[0];
                await PhysicalArchive.ExtractTreeAsync(tablespace, Path.Combine(work, "ts", oid), cancellationToken).ConfigureAwait(false);
                File.Delete(tablespace);
                oids.Add(oid);
            }

            var segments = new List<WalSegmentFile>();
            foreach (var (log, index) in request.Logs.Select((l, i) => (l, i)))
            {
                var folder = Path.Combine(work, "wal", index.ToString(CultureInfo.InvariantCulture));
                var extracted = await PhysicalArchive.ExtractFlatAsync(log.Path, folder, WalSegmentFile.IsSegmentName, cancellationToken).ConfigureAwait(false);
                segments.AddRange(extracted.Select(f => WalSegmentFile.From(f, index)!));
            }

            var segmentSize = request.Full.Artifact.Metadata.TryGetValue(PhysicalNames.WalSegmentSize, out var sizeText)
                              && long.TryParse(sizeText, NumberStyles.None, CultureInfo.InvariantCulture, out var parsedSize) ? parsedSize : 0;
            foreach (var segment in WalSelection.Choose(segments))
            {
                var target = Path.Combine(walDirectory, segment.Segment);
                var length = await PhysicalArchive.CopyDecompressedAsync(segment.Path, target, cancellationToken).ConfigureAwait(false);
                if (segmentSize > 0 && length < segmentSize)
                {
                    var stream = new FileStream(target, FileMode.Open, FileAccess.Write, FileShare.None);
                    await using (stream.ConfigureAwait(false))
                    {
                        stream.SetLength(segmentSize);
                    }
                }
            }

            PostgreSqlBackupService.TryDeleteDirectory(Path.Combine(work, "wal"));
            PostgreSqlBackupService.TryDeleteDirectory(parts);
            return oids;
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or InvalidOperationException)
        {
            throw new RestoreException(PostgreSqlErrorCodes.PhysicalBackupDamaged, "The cluster backup could not be unpacked: " + ex.Message, ex);
        }
    }

    public static void WriteConfiguration(string data, RecoverySettings settings, IReadOnlyList<(string Oid, string Path)> tablespaces)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(tablespaces);
        var auto = Path.Combine(data, RecoveryConfiguration.AutoConfFileName);
        if (File.Exists(auto))
        {
            File.Move(auto, auto + ".source", overwrite: true);
        }

        var conf = Path.Combine(data, RecoveryConfiguration.ConfFileName);
        if (File.Exists(conf))
        {
            File.Move(conf, conf + ".source", overwrite: true);
        }

        File.WriteAllText(conf, RecoveryConfiguration.Render(settings));
        File.WriteAllText(auto, "");
        File.WriteAllText(Path.Combine(data, RecoveryConfiguration.HbaFileName), RecoveryConfiguration.HbaContent);
        File.WriteAllText(Path.Combine(data, RecoveryConfiguration.IdentFileName), "");
        File.WriteAllText(Path.Combine(data, RecoveryConfiguration.SignalFileName), "");
        foreach (var leftover in new[] { "standby.signal", "postmaster.pid", "postmaster.opts" })
        {
            File.Delete(Path.Combine(data, leftover));
        }

        var map = Path.Combine(data, "tablespace_map");
        if (tablespaces.Count > 0)
        {
            File.WriteAllText(map, RecoveryConfiguration.TablespaceMap(tablespaces));
        }
    }

    private async Task RecoverLocallyAsync(
        PhysicalRecoveryRequest request,
        PostgreSqlSettings settings,
        int major,
        string work,
        string data,
        IReadOnlyList<string> oids,
        RecoveryTargetKind target,
        string dump,
        CancellationToken cancellationToken)
    {
        var installed = await _tools.DiscoverAsync(settings.ClientToolsPaths, cancellationToken).ConfigureAwait(false);
        var tools = installed.FirstOrDefault(t => t.Version.Major == major && t.HasAll(ClientToolSet.ServerTools))
            ?? throw new RestoreException(
                PostgreSqlErrorCodes.RecoveryProgramsNotFound,
                string.Create(CultureInfo.InvariantCulture, $"The PostgreSQL {major} server programs (pg_ctl and postgres) were not found on this computer; install them, or set '{PostgreSqlSettings.RecoveryRuntimeKey}' to container."));
        var socket = Path.Combine(work, "s");
        Directory.CreateDirectory(socket);
        if (Path.Combine(socket, ".s.PGSQL." + Port.ToString(CultureInfo.InvariantCulture)).Length > MaxSocketPathLength)
        {
            throw new RestoreException(PostgreSqlErrorCodes.RecoveryFailed, $"The staging folder path '{work}' is too long for the socket of the temporary PostgreSQL instance; use a shorter staging folder.");
        }

        WriteConfiguration(
            data,
            new RecoverySettings
            {
                SocketDirectory = socket,
                HbaFile = Path.Combine(data, RecoveryConfiguration.HbaFileName),
                IdentFile = Path.Combine(data, RecoveryConfiguration.IdentFileName),
                Port = Port,
                Target = target,
                TargetTimeUtc = request.StopAtUtc,
            },
            [.. oids.Select(o => (o, Path.Combine(work, "ts", o)))]);
        var log = Path.Combine(work, LogFileName);
        var timeout = RecoveryTimeout(settings);
        var started = false;
        try
        {
            var start = await _runner.RunAsync(
                new ToolInvocation(tools.PathOf(ClientTool.PgCtl), ["start", "--pgdata=" + data, "--log=" + log, "--wait", "--timeout=" + Seconds(timeout)])
                {
                    WorkingDirectory = work,
                    Environment = ToolEnvironment(),
                    Timeout = timeout + TimeSpan.FromMinutes(1),
                    OutputDrain = StartDrain,
                },
                cancellationToken).ConfigureAwait(false);
            started = true;
            if (!start.Succeeded)
            {
                throw StartFailure(await TailAsync(log).ConfigureAwait(false), start.ErrorText);
            }

            var connect = ConnectionEnvironment(socket, request.Server.Connection.UserName ?? DefaultSignInRole, "template1");
            var superuser = await QuerySuperuserAsync(tools.PathOf(ClientTool.Psql), [], connect, timeout, cancellationToken).ConfigureAwait(false);
            var dumpEnvironment = ConnectionEnvironment(socket, superuser, request.Database);
            var result = await _runner.RunAsync(
                new ToolInvocation(tools.PathOf(ClientTool.PgDump), ["--format=custom", "--file=" + dump, "--no-password"])
                {
                    WorkingDirectory = work,
                    Environment = dumpEnvironment,
                    Timeout = timeout,
                },
                cancellationToken).ConfigureAwait(false);
            if (!result.Succeeded)
            {
                throw DumpFailure(request.Database, result.ErrorText);
            }
        }
        finally
        {
            if (started)
            {
                await _runner.RunAsync(
                    new ToolInvocation(tools.PathOf(ClientTool.PgCtl), ["stop", "--pgdata=" + data, "--mode=immediate", "--wait"])
                    {
                        WorkingDirectory = work,
                        Environment = ToolEnvironment(),
                        Timeout = CommandTimeout,
                        OutputDrain = StartDrain,
                    },
                    CancellationToken.None).ConfigureAwait(false);
            }
        }
    }

    private async Task RecoverInContainerAsync(
        PhysicalRecoveryRequest request,
        PostgreSqlSettings settings,
        int major,
        string work,
        string data,
        IReadOnlyList<string> oids,
        RecoveryTargetKind target,
        string dump,
        CancellationToken cancellationToken)
    {
        var command = settings.RecoveryContainerCommand;
        var image = settings.ContainerImageFor(major);
        var name = "laganor-recovery-" + Guid.NewGuid().ToString("N")[..12];
        var containerData = ContainerRoot + "/data";
        var socket = ContainerRoot + "/s";
        WriteConfiguration(
            data,
            new RecoverySettings
            {
                SocketDirectory = socket,
                HbaFile = containerData + "/" + RecoveryConfiguration.HbaFileName,
                IdentFile = containerData + "/" + RecoveryConfiguration.IdentFileName,
                Port = Port,
                Target = target,
                TargetTimeUtc = request.StopAtUtc,
            },
            [.. oids.Select(o => (o, ContainerRoot + "/ts/" + o))]);
        var timeout = RecoveryTimeout(settings);
        var created = false;
        try
        {
            var run = await ContainerAsync(command, ["run", "--detach", "--name", name, "--label", "laganor.recovery=true", image, "tail", "-f", "/dev/null"], CommandTimeout, cancellationToken).ConfigureAwait(false);
            if (!run.Succeeded)
            {
                throw new RestoreException(
                    PostgreSqlErrorCodes.RecoveryContainerUnavailable,
                    $"The container for the temporary PostgreSQL instance could not be started with '{command}' and image '{image}': {string.Join(" | ", run.ErrorLines.TakeLast(5))}");
            }

            created = true;
            await RequireAsync(command, ["exec", name, "mkdir", "-p", ContainerRoot + "/s"], cancellationToken).ConfigureAwait(false);
            await RequireAsync(command, ["cp", data, name + ":" + ContainerRoot + "/"], cancellationToken).ConfigureAwait(false);
            PostgreSqlBackupService.TryDeleteDirectory(data);
            if (oids.Count > 0)
            {
                await RequireAsync(command, ["cp", Path.Combine(work, "ts"), name + ":" + ContainerRoot + "/"], cancellationToken).ConfigureAwait(false);
                PostgreSqlBackupService.TryDeleteDirectory(Path.Combine(work, "ts"));
            }

            await RequireAsync(command, ["exec", "--user", "0", name, "chown", "-R", "postgres:postgres", ContainerRoot], cancellationToken).ConfigureAwait(false);
            await RequireAsync(command, ["exec", "--user", "0", name, "chmod", "700", containerData], cancellationToken).ConfigureAwait(false);
            var start = await ContainerAsync(
                command,
                ["exec", "--user", "postgres", name, "pg_ctl", "start", "--pgdata=" + containerData, "--log=" + ContainerRoot + "/" + LogFileName, "--wait", "--timeout=" + Seconds(timeout)],
                timeout + TimeSpan.FromMinutes(1),
                cancellationToken).ConfigureAwait(false);
            if (!start.Succeeded)
            {
                var tail = await ContainerTailAsync(command, name).ConfigureAwait(false);
                throw StartFailure(tail, start.ErrorText);
            }

            var superuser = await QuerySuperuserAsync(
                command,
                ["exec", "--user", "postgres", .. EnvironmentArguments(ConnectionEnvironment(socket, request.Server.Connection.UserName ?? DefaultSignInRole, "template1")), name, "psql"],
                ToolEnvironment(),
                timeout,
                cancellationToken).ConfigureAwait(false);
            var result = await ContainerAsync(
                command,
                ["exec", "--user", "postgres", .. EnvironmentArguments(ConnectionEnvironment(socket, superuser, request.Database)), name, "pg_dump", "--format=custom", "--file=" + ContainerRoot + "/" + DumpFileName, "--no-password"],
                timeout,
                cancellationToken).ConfigureAwait(false);
            if (!result.Succeeded)
            {
                throw DumpFailure(request.Database, result.ErrorText);
            }

            await RequireAsync(command, ["cp", name + ":" + ContainerRoot + "/" + DumpFileName, dump], cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            if (created)
            {
                await ContainerAsync(command, ["rm", "--force", "--volumes", name], CommandTimeout, CancellationToken.None).ConfigureAwait(false);
            }
        }
    }

    private async Task<string> QuerySuperuserAsync(string file, IReadOnlyList<string> prefix, IReadOnlyDictionary<string, string> environment, TimeSpan wait, CancellationToken cancellationToken)
    {
        var deadline = _time.GetUtcNow() + wait;
        while (true)
        {
            var lines = new List<string>();
            var result = await _runner.RunAsync(
                new ToolInvocation(file, [.. prefix, "--no-psqlrc", "--tuples-only", "--no-align", "--command=" + SuperuserSql])
                {
                    Environment = environment,
                    Timeout = CommandTimeout,
                    StandardOutputLine = line =>
                    {
                        lock (lines)
                        {
                            lines.Add(line);
                        }
                    },
                },
                cancellationToken).ConfigureAwait(false);
            string? name;
            lock (lines)
            {
                name = lines.Select(l => l.Trim()).FirstOrDefault(l => l.Length > 0);
            }

            if (result.Succeeded && name is not null)
            {
                return name;
            }

            if (!IsStillStarting(result.ErrorLines) || _time.GetUtcNow() >= deadline)
            {
                throw new RestoreException(PostgreSqlErrorCodes.RecoveryFailed, "The temporary PostgreSQL instance started, but Laganor could not sign in to it: " + string.Join(" | ", result.ErrorLines.TakeLast(5)));
            }

            await Task.Delay(SignInRetryInterval, _time, cancellationToken).ConfigureAwait(false);
        }
    }

    private Task<ToolResult> ContainerAsync(string command, IReadOnlyList<string> arguments, TimeSpan timeout, CancellationToken cancellationToken)
        => RunContainerAsync(command, arguments, timeout, null, cancellationToken);

    private async Task<ToolResult> RunContainerAsync(string command, IReadOnlyList<string> arguments, TimeSpan timeout, Action<string>? output, CancellationToken cancellationToken)
    {
        try
        {
            return await _runner.RunAsync(
                new ToolInvocation(command, arguments) { Environment = ToolEnvironment(), Timeout = timeout, StandardOutputLine = output },
                cancellationToken).ConfigureAwait(false);
        }
        catch (Core.Engines.EngineOperationException ex)
        {
            throw new RestoreException(PostgreSqlErrorCodes.RecoveryContainerUnavailable, $"The container command '{command}' could not be started: {ex.Message}", ex);
        }
    }

    private async Task RequireAsync(string command, IReadOnlyList<string> arguments, CancellationToken cancellationToken)
    {
        var result = await ContainerAsync(command, arguments, CommandTimeout, cancellationToken).ConfigureAwait(false);
        if (!result.Succeeded)
        {
            throw new RestoreException(
                PostgreSqlErrorCodes.RecoveryFailed,
                $"Preparing the temporary PostgreSQL instance failed at '{arguments[0]}': {string.Join(" | ", result.ErrorLines.TakeLast(5))}");
        }
    }

    private async Task<string> ContainerTailAsync(string command, string name)
    {
        var lines = new List<string>();
        await RunContainerAsync(
            command,
            ["exec", name, "tail", "-n", "40", ContainerRoot + "/" + LogFileName],
            CommandTimeout,
            line =>
            {
                lock (lines)
                {
                    lines.Add(line);
                }
            },
            CancellationToken.None).ConfigureAwait(false);
        lock (lines)
        {
            return string.Join('\n', lines);
        }
    }

    private static async Task<string> TailAsync(string log)
    {
        try
        {
            var lines = await File.ReadAllLinesAsync(log).ConfigureAwait(false);
            return string.Join('\n', lines.TakeLast(40));
        }
        catch (IOException)
        {
            return "";
        }
    }

    public static RestoreException StartFailure(string log, string toolOutput)
    {
        ArgumentNullException.ThrowIfNull(log);
        if (log.Contains(TargetNotReachedText, StringComparison.OrdinalIgnoreCase))
        {
            return new RestoreException(PostgreSqlErrorCodes.RecoveryTargetNotReached, "The WAL in the chosen backups ends before the chosen point in time.");
        }

        var lines = log.Split('\n').Where(l => l.Contains("FATAL", StringComparison.Ordinal) || l.Contains("ERROR", StringComparison.Ordinal) || l.Contains("PANIC", StringComparison.Ordinal)).TakeLast(5).ToList();
        var detail = lines.Count > 0 ? string.Join(" | ", lines) : toolOutput;
        return new RestoreException(PostgreSqlErrorCodes.RecoveryFailed, "The temporary PostgreSQL instance did not finish recovery: " + detail);
    }

    private static RestoreException DumpFailure(string database, string output)
        => output.Contains("does not exist", StringComparison.OrdinalIgnoreCase) && output.Contains("database", StringComparison.OrdinalIgnoreCase)
            ? new RestoreException(PostgreSqlErrorCodes.RecoveryDatabaseMissing, $"Database '{database}' did not exist at the chosen point in time.")
            : new RestoreException(PostgreSqlErrorCodes.RecoveryFailed, $"pg_dump could not copy '{database}' from the temporary PostgreSQL instance: {output}");

    private static TimeSpan RecoveryTimeout(PostgreSqlSettings settings)
        => settings.BackupTimeoutSeconds > 0 ? TimeSpan.FromSeconds(settings.BackupTimeoutSeconds) : DefaultRecoveryTimeout;

    private static string Seconds(TimeSpan value) => ((long)value.TotalSeconds).ToString(CultureInfo.InvariantCulture);

    private static Dictionary<string, string> ToolEnvironment() => new(StringComparer.Ordinal)
    {
        ["LC_ALL"] = "C",
        ["LC_MESSAGES"] = "C",
        ["LANGUAGE"] = "C",
    };

    public static Dictionary<string, string> ConnectionEnvironment(string socket, string user, string database)
    {
        var environment = ToolEnvironment();
        environment["PGHOST"] = socket;
        environment["PGPORT"] = Port.ToString(CultureInfo.InvariantCulture);
        environment["PGUSER"] = user;
        environment["PGDATABASE"] = database;
        return environment;
    }

    private static IEnumerable<string> EnvironmentArguments(IReadOnlyDictionary<string, string> environment)
        => environment.Where(e => e.Key.StartsWith("PG", StringComparison.Ordinal)).SelectMany(e => new[] { "--env", e.Key + "=" + e.Value });

    [LoggerMessage(Level = LogLevel.Information, Message = "Point-in-time recovery of database {Database} starting in a temporary PostgreSQL {Major} instance ({Runtime}).")]
    private partial void LogRecoveryStarting(string database, string runtime, int major);
}
