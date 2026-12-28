using System.Globalization;
using Laganor.Core.Chains;
using Laganor.Core.Configuration;
using Laganor.Core.Engines;
using Laganor.Core.Internal;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Laganor.Core.Restore;

public enum RestoreRunPhase
{
    Downloading,
    Decrypting,
    Verifying,
    Restoring,
    Checking,
    CleaningUp,
}

public sealed record RestoreRunProgress(RestoreRunPhase Phase, int Step, int Steps, long Completed, long Total, int Percent)
{
    public string? TargetId { get; init; }
}

public sealed record RestoreRunRequest
{
    public required ServerProfile Target { get; init; }

    public required RestorePlan Plan { get; init; }

    public required string Database { get; init; }

    public string? SourceDatabase { get; init; }

    public RestoreMode Mode { get; init; }

    public bool LeaveRestoring { get; init; }

    public bool Check { get; init; }

    public bool Drill { get; init; }

    public RestoreFilePlacement Placement { get; init; }

    public string? DataFolder { get; init; }

    public string? LogFolder { get; init; }

    public required string WorkFolder { get; init; }
}

public sealed record RestoreRunTimings(TimeSpan Download, TimeSpan Restore, TimeSpan Check);

public sealed record RestoreRunResult(RestoreTargetCondition Condition, RestoreRunTimings Timings)
{
    public ConsistencyCheckResult? CheckResult { get; init; }

    public long DownloadBytes { get; init; }

    public IReadOnlyList<RestoreCopyAttempt> Attempts { get; init; } = [];

    public bool StagingRemoved { get; init; }
}

public sealed class RestoreRunException : Exception
{
    public RestoreRunException()
    {
    }

    public RestoreRunException(string message)
        : base(message)
    {
    }

    public RestoreRunException(string message, Exception innerException)
        : base(message, innerException)
    {
    }

    public RestoreRunException(string failure, RestoreRunPhase phase, int step, RestoreTargetCondition condition, Exception innerException)
        : base($"The restore failed while {phase} (step {step}) with {failure}.", innerException)
    {
        Failure = failure;
        Phase = phase;
        Step = step;
        Condition = condition;
    }

    public string Failure { get; } = RestoreFailures.RestoreFailed;

    public RestoreRunPhase Phase { get; }

    public int Step { get; }

    public RestoreTargetCondition Condition { get; } = RestoreTargetCondition.ExistingUnknown;

    public bool Cancelled { get; init; }

    public RestoreRunTimings Timings { get; init; } = new(TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero);

    public IReadOnlyList<RestoreCopyAttempt> Attempts { get; init; } = [];

    public bool StagingRemoved { get; init; }
}

public interface IChainRestoreRunner
{
    Task<RestoreRunResult> RunAsync(RestoreRunRequest request, IProgress<RestoreRunProgress>? progress = null, CancellationToken cancellationToken = default);
}

public sealed partial class ChainRestoreRunner : IChainRestoreRunner
{
    public const string RunFolderPrefix = "run-";
    private const int DownloadShare = 45;
    private const int RestoreShare = 45;
    private const int AllDone = 99;

    private readonly IArtifactFetcher _fetcher;
    private readonly IDatabaseEngineRegistry _engines;
    private readonly IOptionsMonitor<LaganorOptions> _options;
    private readonly AppPaths _paths;
    private readonly TimeProvider _time;
    private readonly ILogger<ChainRestoreRunner> _logger;

    public ChainRestoreRunner(
        IArtifactFetcher fetcher,
        IDatabaseEngineRegistry engines,
        IOptionsMonitor<LaganorOptions> options,
        AppPaths paths,
        TimeProvider time,
        ILogger<ChainRestoreRunner> logger)
    {
        _fetcher = fetcher;
        _engines = engines;
        _options = options;
        _paths = paths;
        _time = time;
        _logger = logger;
    }

    public string WorkDirectoryFor(ServerProfile target, string workFolder)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentException.ThrowIfNullOrWhiteSpace(workFolder);
        return Path.Combine(_options.CurrentValue.StagingFor(target, _paths), RestoreService.RestoreSubdirectory, workFolder);
    }

    public async Task<RestoreRunResult> RunAsync(RestoreRunRequest request, IProgress<RestoreRunProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var engine = _engines.Resolve(request.Target);
        var restore = engine.Restore ?? throw new RestoreException(RestoreCodes.EngineCannotRestore, $"Database engine '{engine.Id}' cannot restore from the console.");
        var steps = request.Plan.Steps;
        var stepCount = steps.Count;
        var total = steps.Sum(s => s.Artifact.PlaintextSize);
        var options = _options.CurrentValue;
        var staging = options.StagingMapFor(request.Target, _paths, engine.Capabilities.RequiresSharedStaging);
        var workDirectory = WorkDirectoryFor(request.Target, request.WorkFolder);
        var phase = RestoreRunPhase.Downloading;
        var step = 0;
        var touched = false;
        var attempts = new List<RestoreCopyAttempt>();
        var downloadTime = TimeSpan.Zero;
        var restoreTime = TimeSpan.Zero;
        var checkTime = TimeSpan.Zero;
        long downloaded = 0;
        var removed = false;
        try
        {
            Directory.CreateDirectory(workDirectory);
            var started = _time.GetTimestamp();
            var files = new List<ChainRestoreStep>();
            long before = 0;
            var serverReadTarget = engine.Capabilities.SupportsDirectWrite ? request.Target.DirectWrite?.TargetId : null;
            for (var i = 0; i < stepCount; i++)
            {
                step = i + 1;
                var current = steps[i];
                if (serverReadTarget is not null
                    && await _fetcher.ResolveServerReadAsync(current.Artifact, serverReadTarget, cancellationToken).ConfigureAwait(false) is { } remote)
                {
                    attempts.Add(new RestoreCopyAttempt(remote.TargetId, Succeeded: true));
                    before += current.Artifact.PlaintextSize;
                    progress?.Report(new RestoreRunProgress(RestoreRunPhase.Verifying, step, stepCount, before, total, Share(before, total, 0, DownloadShare)) { TargetId = remote.TargetId });
                    files.Add(new ChainRestoreStep("", ChainArtifact.From(current.Artifact)) { Remote = remote });
                    continue;
                }

                var path = Path.Combine(workDirectory, string.Create(CultureInfo.InvariantCulture, $"{step:D4}") + Extension(current.Artifact));
                var size = current.Artifact.PlaintextSize;
                var offset = before;
                var stepNumber = step;
                var encrypted = current.Artifact.Encrypted;
                phase = encrypted ? RestoreRunPhase.Decrypting : RestoreRunPhase.Downloading;
                var reporter = new InlineProgress<RestoreProgress>(p =>
                {
                    if (p.Phase is RestorePhase.Downloading or RestorePhase.Decrypting && p.Total > 0)
                    {
                        var done = offset + (long)(size * Math.Clamp((double)p.Completed / p.Total, 0, 1));
                        progress?.Report(new RestoreRunProgress(encrypted ? RestoreRunPhase.Decrypting : RestoreRunPhase.Downloading, stepNumber, stepCount, done, total, Share(done, total, 0, DownloadShare))
                        {
                            TargetId = p.TargetId,
                        });
                    }
                });
                var fetched = await _fetcher.FetchArtifactAsync(current.Artifact, current.TargetId, path, reporter, cancellationToken).ConfigureAwait(false);
                await Backup.ContentCompression.DecodeInPlaceAsync(path, current.Artifact.Parts[0].Name, cancellationToken).ConfigureAwait(false);
                attempts.AddRange(fetched.Attempts);
                phase = RestoreRunPhase.Verifying;
                before += size;
                downloaded += new FileInfo(path).Length;
                progress?.Report(new RestoreRunProgress(RestoreRunPhase.Verifying, step, stepCount, before, total, Share(before, total, 0, DownloadShare)) { TargetId = fetched.TargetId });
                files.Add(new ChainRestoreStep(path, ChainArtifact.From(current.Artifact)));
            }

            downloadTime = _time.GetElapsedTime(started);
            phase = RestoreRunPhase.Restoring;
            step = 1;
            started = _time.GetTimestamp();
            progress?.Report(new RestoreRunProgress(RestoreRunPhase.Restoring, 1, stepCount, 0, 100, DownloadShare));
            var restoring = new InlineProgress<EngineRestoreProgress>(p =>
            {
                step = Math.Clamp(p.Step, 1, stepCount);
                var share = DownloadShare + (int)(RestoreShare * ((step - 1) + Math.Clamp(p.Percent, 0, 100) / 100.0) / stepCount);
                progress?.Report(new RestoreRunProgress(RestoreRunPhase.Restoring, step, stepCount, p.Percent, 100, Math.Min(share, AllDone)));
            });
            touched = true;
            await restore.RestoreAsync(
                    new EngineRestoreRequest
                    {
                        Server = request.Target,
                        Staging = staging,
                        Steps = files,
                        Database = request.Database,
                        SourceDatabase = request.SourceDatabase,
                        Mode = request.Mode,
                        StopAtUtc = request.Plan.StopsAtPoint ? request.Plan.PointUtc : null,
                        LeaveRestoring = request.LeaveRestoring,
                        Placement = request.Placement,
                        DataFolder = request.DataFolder,
                        LogFolder = request.LogFolder,
                    },
                    restoring,
                    cancellationToken)
                .ConfigureAwait(false);
            restoreTime = _time.GetElapsedTime(started);
            LogRestored(request.Database, request.Target.Id, stepCount);

            ConsistencyCheckResult? check = null;
            if (request.Check && !request.LeaveRestoring)
            {
                phase = RestoreRunPhase.Checking;
                step = stepCount;
                progress?.Report(new RestoreRunProgress(RestoreRunPhase.Checking, stepCount, stepCount, 0, 0, DownloadShare + RestoreShare));
                started = _time.GetTimestamp();
                check = await CheckAsync(restore, request, cancellationToken).ConfigureAwait(false);
                checkTime = _time.GetElapsedTime(started);
            }

            var condition = request.Mode == RestoreMode.Replace
                ? request.LeaveRestoring ? RestoreTargetCondition.ReplacedRestoring : RestoreTargetCondition.Replaced
                : request.LeaveRestoring ? RestoreTargetCondition.CreatedRestoring : RestoreTargetCondition.Created;
            if (request.Drill && request.Mode == RestoreMode.NewDatabase)
            {
                phase = RestoreRunPhase.CleaningUp;
                progress?.Report(new RestoreRunProgress(RestoreRunPhase.CleaningUp, stepCount, stepCount, 0, 0, AllDone));
                condition = await TryDropAsync(restore, request.Target, request.Database).ConfigureAwait(false)
                    ? RestoreTargetCondition.DrillRemoved
                    : RestoreTargetCondition.DrillLeft;
            }

            progress?.Report(new RestoreRunProgress(RestoreRunPhase.CleaningUp, stepCount, stepCount, 0, 0, AllDone));
            removed = RemoveDirectory(workDirectory);
            return new RestoreRunResult(condition, new RestoreRunTimings(downloadTime, restoreTime, checkTime))
            {
                CheckResult = check,
                DownloadBytes = downloaded,
                Attempts = attempts,
                StagingRemoved = removed,
            };
        }
        catch (Exception ex)
        {
            var cancelled = ex is OperationCanceledException && cancellationToken.IsCancellationRequested;
            var condition = await ConditionAfterFailureAsync(restore, request, touched, ex).ConfigureAwait(false);
            removed = RemoveDirectory(workDirectory);
            var failure = cancelled ? RestoreFailures.Cancelled : FailureOf(ex, phase);
            LogRunFailed(ex, request.Database, request.Target.Id, phase, step, failure, condition);
            throw new RestoreRunException(failure, phase, step, condition, ex)
            {
                Cancelled = cancelled,
                Timings = new RestoreRunTimings(downloadTime, restoreTime, checkTime),
                Attempts = ex is RestoreException restoreFailure && restoreFailure.Attempts.Count > 0 ? [.. attempts, .. restoreFailure.Attempts] : attempts,
                StagingRemoved = removed,
            };
        }
        finally
        {
            if (!removed && Directory.Exists(workDirectory))
            {
                RemoveDirectory(workDirectory);
            }
        }
    }

    private async Task<ConsistencyCheckResult> CheckAsync(IEngineRestore restore, RestoreRunRequest request, CancellationToken cancellationToken)
    {
        try
        {
            var result = await restore.CheckAsync(request.Target, request.Database, cancellationToken).ConfigureAwait(false);
            if (result.NotRunCode is { } code)
            {
                LogCheckNotRun(null, request.Database, request.Target.Id, code);
            }

            return result;
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested && ex is not OutOfMemoryException)
        {
            LogCheckNotRun(ex, request.Database, request.Target.Id, RestoreCodes.CheckNotRun);
            return ConsistencyCheckResult.NotRun(RestoreCodes.CheckNotRun, ex.Message);
        }
    }

    private async Task<RestoreTargetCondition> ConditionAfterFailureAsync(IEngineRestore restore, RestoreRunRequest request, bool touched, Exception exception)
    {
        if (!touched)
        {
            return request.Mode == RestoreMode.Replace ? RestoreTargetCondition.ExistingUnchanged : RestoreTargetCondition.Unchanged;
        }

        if (request.Mode == RestoreMode.Replace)
        {
            var reported = exception as RestoreException ?? exception.InnerException as RestoreException;
            return reported?.Condition ?? RestoreTargetCondition.ExistingUnknown;
        }

        try
        {
            if (!await restore.ExistsAsync(request.Target, request.Database, CancellationToken.None).ConfigureAwait(false))
            {
                return RestoreTargetCondition.NewDatabaseRemoved;
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            LogExistsUnknown(ex, request.Database);
        }

        return await TryDropAsync(restore, request.Target, request.Database).ConfigureAwait(false)
            ? RestoreTargetCondition.NewDatabaseRemoved
            : RestoreTargetCondition.NewDatabaseLeft;
    }

    private async Task<bool> TryDropAsync(IEngineRestore restore, ServerProfile server, string database)
    {
        try
        {
            await restore.DropAsync(server, database, CancellationToken.None).ConfigureAwait(false);
            return true;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            LogDropFailed(ex, database, server.Id);
            return false;
        }
    }

    private static string FailureOf(Exception exception, RestoreRunPhase phase) => exception switch
    {
        RestoreException restore => restore.Failure,
        EngineOperationException engine => engine.Code,
        Storage.StorageException storage => storage.Code,
        _ => phase is RestoreRunPhase.Downloading or RestoreRunPhase.Decrypting or RestoreRunPhase.Verifying
            ? RestoreFailures.DownloadFailed
            : RestoreFailures.RestoreFailed,
    };

    private static int Share(long done, long total, int from, int width)
        => total <= 0 ? from : from + (int)(width * Math.Clamp((double)done / total, 0, 1));

    private static string Extension(Catalog.CatalogArtifact artifact)
    {
        var name = artifact.Parts.Count > 0 ? Backup.ContentCompression.DecodedName(artifact.Parts[0].Name) : "";
        var file = Path.GetFileName(name.Replace('\\', '/'));
        var dot = file.IndexOf('.', StringComparison.Ordinal);
        var extension = dot > 0 ? file[dot..] : "";
        return extension.All(c => char.IsAsciiLetterOrDigit(c) || c == '.') ? extension : "";
    }

    private bool RemoveDirectory(string directory)
    {
        try
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }

            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            LogStagingNotRemoved(ex, directory);
            return false;
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Restored {Steps} backup(s) into database {Database} on source {Target}.")]
    private partial void LogRestored(string database, string target, int steps);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The restore into {Database} on {Target} failed while {Phase} at step {Step} with {Failure}; the target is now {Condition}.")]
    private partial void LogRunFailed(Exception exception, string database, string target, RestoreRunPhase phase, int step, string failure, RestoreTargetCondition condition);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The consistency check of the restored database {Database} on {Target} did not run ({Code}).")]
    private partial void LogCheckNotRun(Exception? exception, string database, string target, string code);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Whether database {Database} exists after the failed restore could not be read.")]
    private partial void LogExistsUnknown(Exception exception, string database);

    [LoggerMessage(Level = LogLevel.Error, Message = "Database {Database} on {Target} could not be removed.")]
    private partial void LogDropFailed(Exception exception, string database, string target);

    [LoggerMessage(Level = LogLevel.Error, Message = "The restore staging folder {Directory} could not be removed.")]
    private partial void LogStagingNotRemoved(Exception exception, string directory);
}
