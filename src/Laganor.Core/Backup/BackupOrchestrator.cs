using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Laganor.Core.Auditing;
using Laganor.Core.Catalog;
using Laganor.Core.Chains;
using Laganor.Core.Configuration;
using Laganor.Core.Crypto;
using Laganor.Core.Engines;
using Laganor.Core.History;
using Laganor.Core.Internal;
using Laganor.Core.Jobs;
using Laganor.Core.Notifications;
using Laganor.Core.Retention;
using Laganor.Core.Scheduling;
using Laganor.Core.Secrets;
using Laganor.Core.Staging;
using Laganor.Core.Storage;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Laganor.Core.Backup;

public sealed partial class BackupOrchestrator : IBackupOrchestrator
{
    private const string HeldDetail = "; the log backup stays in the staging folder and the next run uploads it";
    private const string PendingDetail = "; the log backup is kept and the next run finishes it";

    private readonly IOptionsMonitor<LaganorOptions> _options;
    private readonly IDatabaseEngineRegistry _engines;
    private readonly IBackupEncryptor _encryptor;
    private readonly IStorageTargetStore _targets;
    private readonly IStorageProviderRegistry _storageProviders;
    private readonly IBackupCatalog _catalog;
    private readonly IRetentionService _retention;
    private readonly IBackupNotifier _notifier;
    private readonly IRunHistory _history;
    private readonly IRunLock _runLock;
    private readonly IAuditRecorder _audit;
    private readonly AppPaths _paths;
    private readonly TimeProvider _time;
    private readonly ILogger<BackupOrchestrator> _logger;
    private readonly UploadThrottles _throttles;

    public BackupOrchestrator(
        IOptionsMonitor<LaganorOptions> options,
        IDatabaseEngineRegistry engines,
        IBackupEncryptor encryptor,
        IStorageTargetStore targets,
        IStorageProviderRegistry storageProviders,
        IBackupCatalog catalog,
        IRetentionService retention,
        IBackupNotifier notifier,
        IRunHistory history,
        IRunLock runLock,
        IAuditRecorder audit,
        UploadThrottles throttles,
        AppPaths paths,
        TimeProvider time,
        ILogger<BackupOrchestrator> logger)
    {
        _options = options;
        _engines = engines;
        _encryptor = encryptor;
        _targets = targets;
        _storageProviders = storageProviders;
        _catalog = catalog;
        _retention = retention;
        _notifier = notifier;
        _history = history;
        _runLock = runLock;
        _audit = audit;
        _throttles = throttles;
        _paths = paths;
        _time = time;
        _logger = logger;
    }

    internal Func<double> Jitter { get; set; } = Random.Shared.NextDouble;

    public Task<BackupRunReport> RunAsync(
        ServerProfile server,
        IReadOnlyCollection<string>? onlyDatabases = null,
        IProgress<BackupProgress>? progress = null,
        RunTrigger trigger = RunTrigger.Manual,
        string? startedBy = null,
        CancellationToken cancellationToken = default)
        => RunAsync(
            new BackupRunRequest { Server = server, OnlyDatabases = onlyDatabases, Trigger = trigger, StartedBy = startedBy },
            progress,
            cancellationToken);

    public async Task<BackupRunReport> RunAsync(
        BackupRunRequest request,
        IProgress<BackupProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var server = request.Server;
        ArgumentNullException.ThrowIfNull(server);
        if (!ServerProfile.IsValidId(server.Id))
        {
            throw new ArgumentException($"Server profile has an invalid id '{server.Id}'.", nameof(request));
        }

        var job = request.Job;
        var run = new RunContext(server, job, request.Trigger, request.StartedBy, _time.GetUtcNow(), progress);

        using var lockHandle = _runLock.TryAcquire(server.Id, job?.Id);
        if (lockHandle is null)
        {
            LogRunAlreadyInProgress(server.DisplayName);
            run.Report(new BackupProgress(BackupPhase.Finished) { Code = BackupProgressCode.RunAlreadyInProgress });
            return run.Finish(_time.GetUtcNow(), [], cancelled: false, BackupRunFailure.RunAlreadyInProgress);
        }

        using var stopAfter = job?.StopAfter is { } limit && limit > TimeSpan.Zero ? new CancellationTokenSource(limit, _time) : null;
        using var linked = stopAfter is null
            ? CancellationTokenSource.CreateLinkedTokenSource(cancellationToken)
            : CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, stopAfter.Token);
        run.StopReason = () => stopAfter is { IsCancellationRequested: true } && !cancellationToken.IsCancellationRequested
            ? BackupErrorCodes.StopAfterReached
            : null;
        var report = await ExecuteAsync(run, request, job?.Kind ?? BackupKind.Full, linked.Token).ConfigureAwait(false);
        if (report.StopReason is not null)
        {
            LogStopAfterReached(server.DisplayName, job?.DisplayName ?? "");
        }

        return report;
    }

    private async Task<BackupRunReport> ExecuteAsync(RunContext run, BackupRunRequest request, BackupKind kind, CancellationToken cancellationToken)
    {
        var server = run.Server;
        var job = request.Job;
        LogRunStarted(server.DisplayName, request.Trigger);

        IDatabaseEngine engine;
        try
        {
            engine = _engines.Resolve(server);
        }
        catch (UnknownEngineException ex)
        {
            LogUnknownEngine(ex, server.DisplayName);
            return await CompleteAsync(run, [], cancelled: false, BackupRunFailure.UnknownEngine, ex.Message).ConfigureAwait(false);
        }

        var jobUnit = job?.Unit ?? BackupUnit.Database;
        var method = engine.Capabilities.FindMethod(kind, jobUnit);
        var fullMethod = engine.Capabilities.FindMethod(BackupKind.Full, jobUnit);
        if (method is null || fullMethod is null || (kind != BackupKind.Full && engine.Chain is null))
        {
            var reason = engine.Capabilities.UnsupportedReason(kind) ?? EngineErrorCodes.CapabilityNotSupported;
            return await CompleteAsync(
                run,
                [],
                cancelled: false,
                BackupRunFailure.BackupMethodUnsupported,
                $"{reason}: database engine '{engine.Id}' has no {ArtifactNames.KindName(kind)} backup method for the {ArtifactNames.UnitKindOf(jobUnit)} unit.").ConfigureAwait(false);
        }

        TargetSelection selection;
        try
        {
            selection = await StorageTargetSelector.SelectAsync(SourceForTargets(server, job), _targets, _storageProviders, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return await CompleteAsync(run, [], cancelled: true).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            LogTargetsUnavailable(ex, server.DisplayName);
            selection = new TargetSelection([], []);
        }

        if (selection.Usable.Count == 0)
        {
            return await RefuseWithoutTargetAsync(run, selection).ConfigureAwait(false);
        }

        DirectWritePlan? direct = null;
        if (server.DirectWrite is { } directWrite)
        {
            var directTarget = selection.Usable.FirstOrDefault(t => string.Equals(t.Id, directWrite.TargetId, StringComparison.Ordinal));
            var location = !engine.Capabilities.SupportsDirectWrite || directTarget is null ? null : _storageProviders.DescribeForServerWrite(directTarget);
            if (location is null)
            {
                return await CompleteAsync(
                        run,
                        [],
                        cancelled: false,
                        BackupRunFailure.DirectWriteUnavailable,
                        $"{BackupErrorCodes.DirectWriteUnavailable}: the source writes directly to storage target '{directWrite.TargetId}', which is not usable for that.")
                    .ConfigureAwait(false);
            }

            selection = new TargetSelection([directTarget!], selection.Skipped);
            direct = new DirectWritePlan(location, directWrite.NativeEncryptionCertificate);
        }

        run.Report(new BackupProgress(BackupPhase.Discovering));

        List<PlannedUnit> units;
        try
        {
            if (jobUnit == BackupUnit.Instance)
            {
                units = [new PlannedUnit(ArtifactNames.InstanceUnitName, method, null)];
            }
            else
            {
                var candidates = job?.Scope.Mode == JobScopeMode.Chosen
                    ? await engine.Catalog.ListDatabasesAsync(server, credential: null, cancellationToken).ConfigureAwait(false)
                    : await engine.Catalog.ListSelectedDatabasesAsync(server, cancellationToken).ConfigureAwait(false);
                units = [.. PlanUnits(engine, method, candidates, request.OnlyDatabases, job?.Scope, kind)];
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return await CompleteAsync(run, [], cancelled: true).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            LogConnectionFailed(ex, server.DisplayName);
            var failure = ex is SecretVaultException ? BackupRunFailure.SecretUnavailable : BackupRunFailure.ConnectionFailed;
            return await CompleteAsync(run, [], cancelled: false, failure, ex.Message)
                .ConfigureAwait(false);
        }

        var total = units.Count;
        if (total == 0)
        {
            LogNothingSelected(server.DisplayName);
            return await CompleteAsync(
                    run,
                    [],
                    cancelled: false,
                    BackupRunFailure.NothingSelected,
                    $"{BackupErrorCodes.NothingSelected}: the selection of this source contains no database to back up.")
                .ConfigureAwait(false);
        }

        for (var i = 0; i < total; i++)
        {
            run.Report(new BackupProgress(BackupPhase.Queued, units[i].Name, i + 1, total) { Kind = ArtifactNames.KindName(units[i].Method.Kind) });
        }

        var options = _options.CurrentValue;
        var settings = new RunSettings(
            engine,
            fullMethod,
            options.StagingMapFor(server, _paths, engine.Capabilities.RequiresSharedStaging),
            job?.Rules.VerifyAfterBackup ?? options.Backup.VerifyAfterBackup,
            engine.Capabilities.SupportsCopyOnly && kind == BackupKind.Full ? job?.Rules.CopyOnly : null,
            job?.Rules.FullWhenChainBroken ?? true,
            job?.Retry ?? JobRetry.None,
            options)
        {
            Direct = direct,
        };
        var results = new BackupResult?[total];
        var storages = new RunStorages(_storageProviders, selection.Usable);
        await using (storages.ConfigureAwait(false))
        {
            await UploadHeldLogsAsync(run, settings, storages, cancellationToken).ConfigureAwait(false);
            var parallelism = Math.Clamp(job?.Parallelism ?? 1, 1, BackupJob.MaxParallelism);
            using var gate = new SemaphoreSlim(parallelism, parallelism);
            var tasks = new List<Task>(total);
            for (var i = 0; i < total; i++)
            {
                var task = RunUnitAsync(i);
                tasks.Add(task);
                if (parallelism == 1 || (i == 0 && units[0].Method.Unit != BackupUnit.Database))
                {
                    await task.ConfigureAwait(false);
                }
            }

            await Task.WhenAll(tasks).ConfigureAwait(false);

            async Task RunUnitAsync(int position)
            {
                try
                {
                    await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return;
                }

                try
                {
                    if (!cancellationToken.IsCancellationRequested)
                    {
                        await Task.Yield();
                        results[position] = await BackupUnitWithRetryAsync(run, settings, storages, units[position], position + 1, total, cancellationToken)
                            .ConfigureAwait(false);
                    }
                }
                finally
                {
                    gate.Release();
                }
            }
        }

        var cancelled = cancellationToken.IsCancellationRequested || results.Any(r => r is null);
        var completed = results.OfType<BackupResult>().ToList();
        string? retentionError = null;
        if (!cancelled)
        {
            (cancelled, retentionError) = await ApplyRetentionAsync(run, cancellationToken).ConfigureAwait(false);
        }

        return await CompleteAsync(run, completed, cancelled, retentionErrorCode: retentionError).ConfigureAwait(false);
    }

    private static ServerProfile SourceForTargets(ServerProfile server, BackupJob? job)
    {
        if (job is null || job.Targets.Count == 0)
        {
            return server;
        }

        var copy = server.Clone();
        var enabled = job.Targets.Where(t => t.Enabled).Select(t => t.TargetId).Distinct(StringComparer.Ordinal).ToList();
        copy.StorageTargets = enabled.Count > 0 ? enabled : [.. job.Targets.Select(t => t.TargetId).Distinct(StringComparer.Ordinal)];
        return copy;
    }

    private async Task<BackupResult?> BackupUnitWithRetryAsync(
        RunContext run,
        RunSettings settings,
        RunStorages storages,
        PlannedUnit unit,
        int index,
        int total,
        CancellationToken cancellationToken)
    {
        var kindName = ArtifactNames.KindName(unit.Method.Kind);
        if (unit.SkipCode is { } skip)
        {
            run.Report(new BackupProgress(BackupPhase.Done, unit.Name, index, total)
            {
                Code = BackupProgressCode.DatabaseSkipped,
                Detail = skip,
                Kind = kindName,
            });
            return new BackupResult
            {
                Database = unit.Name,
                Status = BackupStatus.Skipped,
                ErrorCode = skip,
                ErrorDetail = $"{skip}: {unit.Name} is not backed up here.",
                BackupKind = kindName,
            };
        }

        if (unit.IneligibleCode is { } ineligible)
        {
            run.Report(new BackupProgress(BackupPhase.Failed, unit.Name, index, total)
            {
                Code = BackupProgressCode.DatabaseFailed,
                Detail = ineligible,
                Kind = kindName,
            });
            return new BackupResult
            {
                Database = unit.Name,
                Status = BackupStatus.Failed,
                FailedPhase = BackupPhase.Discovering,
                ErrorCode = BackupErrorCodes.KindNotEligible,
                ErrorDetail = $"{ineligible}: {unit.Name} cannot be backed up with a {kindName} backup.",
                ChainCode = ineligible,
                BackupKind = kindName,
            };
        }

        var attempts = 1 + Math.Clamp(settings.Retry.Attempts, 0, JobRetry.MaxAttempts);
        BackupResult? result = null;
        for (var attempt = 1; attempt <= attempts; attempt++)
        {
            if (attempt > 1)
            {
                run.Report(new BackupProgress(BackupPhase.Queued, unit.Name, index, total)
                {
                    Code = BackupProgressCode.Retrying,
                    Attempt = attempt,
                    Kind = kindName,
                    Detail = result?.ErrorCode,
                });
                try
                {
                    await Task.Delay(settings.Retry.Delay, _time, cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return null;
                }
            }

            if (run.Unstored.TryGetValue(unit.Name, out var unstored))
            {
                try
                {
                    result = await UploadAsync(run, storages, unstored, _time.GetTimestamp(), index, total, attempt, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception) when (cancellationToken.IsCancellationRequested)
                {
                    return null;
                }
                catch (Exception ex)
                {
                    LogDatabaseFailed(ex, run.Server.DisplayName, unit.Name, BackupPhase.Uploading);
                    result = result! with { ErrorCode = ErrorCodeOf(ex), ErrorDetail = ex.Message };
                }
            }
            else if (run.Unfinished.TryRemove(unit.Name, out var unfinished))
            {
                result = await ResumeUnitAsync(run, settings, storages, unit, unfinished, index, total, attempt, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                result = await BackupUnitAsync(run, settings, storages, unit, index, total, attempt, cancellationToken).ConfigureAwait(false);
            }

            if (result is null)
            {
                return null;
            }

            result = result with { Attempts = attempt };
            if (result.Status != BackupStatus.Failed || result.ErrorCode == ChainCodes.Broken)
            {
                return result;
            }
        }

        return result;
    }

    private async Task<BackupResult?> BackupUnitAsync(
        RunContext run,
        RunSettings settings,
        RunStorages storages,
        PlannedUnit unit,
        int index,
        int total,
        int attempt,
        CancellationToken cancellationToken)
    {
        var method = unit.Method;
        var copyOnly = settings.CopyOnly;
        string? parent = null;
        ChainArtifact? parentArtifact = null;
        string? chainCode = null;
        if (method.Kind != BackupKind.Full)
        {
            var kindName = ArtifactNames.KindName(method.Kind);
            ChainCheckResult check;
            IReadOnlyList<ChainCandidate> candidates;
            try
            {
                (check, candidates) = await CheckChainAsync(run, settings.Engine, settings.Staging, unit.Name, method, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception) when (cancellationToken.IsCancellationRequested)
            {
                return null;
            }
            catch (Exception ex)
            {
                LogDatabaseFailed(ex, run.Server.DisplayName, unit.Name, BackupPhase.Discovering);
                run.Report(new BackupProgress(BackupPhase.Failed, unit.Name, index, total)
                {
                    Code = BackupProgressCode.DatabaseFailed,
                    Detail = ex.Message,
                    Kind = kindName,
                    Attempt = attempt,
                });
                return new BackupResult
                {
                    Database = unit.Name,
                    Status = BackupStatus.Failed,
                    FailedPhase = BackupPhase.Discovering,
                    ErrorCode = ErrorCodeOf(ex),
                    ErrorDetail = ex.Message,
                    BackupKind = kindName,
                };
            }

            if (check.Intact)
            {
                parent = check.ParentArtifactId;
                parentArtifact = candidates.FirstOrDefault(c => string.Equals(c.Artifact.ArtifactId, parent, StringComparison.Ordinal))?.Artifact;
            }
            else
            {
                chainCode = check.BreakCode ?? ChainCodes.Broken;
                run.Report(new BackupProgress(BackupPhase.BackingUp, unit.Name, index, total)
                {
                    Code = BackupProgressCode.ChainBroken,
                    Detail = chainCode,
                    Kind = kindName,
                    Attempt = attempt,
                });
                if (!settings.FullWhenChainBroken)
                {
                    LogChainBroken(run.Server.DisplayName, unit.Name, chainCode);
                    return new BackupResult
                    {
                        Database = unit.Name,
                        Status = BackupStatus.Failed,
                        FailedPhase = BackupPhase.Discovering,
                        ErrorCode = ChainCodes.Broken,
                        ErrorDetail = $"{chainCode}: the backup chain of {unit.Name} is broken and the job does not take a full backup first.",
                        ChainCode = chainCode,
                        BackupKind = kindName,
                    };
                }

                LogChainRepairedWithFull(run.Server.DisplayName, unit.Name, chainCode);
                method = settings.FullMethod;
                copyOnly = settings.Engine.Capabilities.SupportsCopyOnly ? false : null;
            }
        }

        var target = new EngineTarget(settings.Engine, method, settings.Staging);
        var result = await BackupDatabaseAsync(run, settings, copyOnly, parent, parentArtifact, target, storages, unit.Name, index, total, attempt, cancellationToken)
            .ConfigureAwait(false);
        return result is null || chainCode is null ? result : result with { ChainCode = chainCode };
    }

    private async Task<(ChainCheckResult Result, IReadOnlyList<ChainCandidate> Candidates)> CheckChainAsync(RunContext run, IDatabaseEngine engine, StagingPathMap staging, string database, BackupMethod method, CancellationToken cancellationToken)
    {
        var kind = method.Kind;
        var unitKind = ArtifactNames.UnitKindOf(method.Unit);
        var chain = engine.Chain ?? throw new EngineOperationException(
            EngineErrorCodes.CapabilityNotSupported,
            $"Database engine '{engine.Id}' has no chain rules.");
        var entries = await _catalog.ListAsync(
                new CatalogQuery { SourceId = run.Server.Id, Unit = database, UnitKind = unitKind },
                cancellationToken)
            .ConfigureAwait(false);
        var ofUnit = entries.Where(e => string.Equals(e.Artifact.Unit, database, StringComparison.Ordinal)).ToList();
        var candidates = ChainCandidates(ofUnit, run.Held.ContainsKey);
        var result = await chain.CheckAsync(
                new ChainCheckRequest { Server = run.Server, Database = database, Kind = kind, Staging = staging, Candidates = candidates },
                cancellationToken)
            .ConfigureAwait(false);
        if (kind == BackupKind.Log && !result.Intact && run.Waiting.ContainsKey(database))
        {
            result = ChainCheckResult.Broken(ChainCodes.BaseFailed);
        }

        if (kind == BackupKind.Log && result.ParentArtifactId is { } parent)
        {
            var needed = BackupChains.Of(ofUnit, _ => chain).NeedsOf(parent);
            var lost = ofUnit
                .Where(e => needed.Contains(e.Artifact.ArtifactId) && !run.Held.ContainsKey(e.Artifact.ArtifactId))
                .GroupBy(e => e.Artifact.ArtifactId, StringComparer.Ordinal)
                .Any(copies => copies.All(e => HeldLogs.IsUnstored(e.Copy)));
            if (lost)
            {
                result = ChainCheckResult.Broken(ChainCodes.BaseFailed);
            }
        }

        return (result, candidates);
    }

    public static IReadOnlyList<ChainCandidate> ChainCandidates(IEnumerable<CatalogEntry> entriesOfUnit, Func<string, bool>? held = null)
    {
        ArgumentNullException.ThrowIfNull(entriesOfUnit);
        return
        [
            .. entriesOfUnit
                .GroupBy(e => e.Artifact.ArtifactId, StringComparer.Ordinal)
                .Select(g => new ChainCandidate(ChainArtifact.From(g.First().Artifact), g.Any(e => e.Copy.State == CopyState.Committed) || held?.Invoke(g.Key) == true))
                .OrderByDescending(c => c.Artifact.StartedUtc)
                .ThenByDescending(c => c.Artifact.ArtifactId, StringComparer.Ordinal),
        ];
    }

    private async Task<BackupResult?> BackupDatabaseAsync(
        RunContext run,
        RunSettings settings,
        bool? copyOnly,
        string? parentArtifactId,
        ChainArtifact? parentArtifact,
        EngineTarget target,
        RunStorages storages,
        string database,
        int index,
        int total,
        int attempt,
        CancellationToken cancellationToken)
    {
        var started = _time.GetTimestamp();
        var artifactStarted = _time.GetUtcNow();
        var phase = BackupPhase.BackingUp;
        var kindName = ArtifactNames.KindName(target.Method.Kind);
        var artifactId = ArtifactKeys.NewArtifactId(artifactStarted);
        var fileName = BackupFileName.Create(database, artifactStarted, target.Method.ArtifactExtension, artifactId);
        var draft = new PendingLog
        {
            ArtifactId = artifactId,
            SourceId = run.Server.Id,
            EngineId = target.Engine.Id,
            Unit = database,
            UnitKind = target.Method.Unit,
            FileName = fileName,
            JobId = run.Job?.Id,
            ParentArtifactId = target.Method.Kind == BackupKind.Full ? null : parentArtifactId,
            StartedUtc = artifactStarted,
            Compression = settings.Options.Backup.Compression,
            TargetId = settings.Direct is null ? null : storages.Targets[0].Id,
            StoredKey = settings.Direct is null
                ? null
                : ArtifactKeys.DataKey(ArtifactKeys.Folder(run.Server.EffectiveStoragePrefix, database, artifactId), fileName, encrypted: false),
        };
        var keeper = target.Method.Kind == BackupKind.Log ? new LogKeeper(target.Staging.AgentDirectory, draft, _time) : null;
        string? backupPath = null;

        void Enter(BackupPhase next, long size = 0)
        {
            phase = next;
            run.Report(new BackupProgress(next, database, index, total, size) { Kind = kindName, Attempt = attempt });
        }

        try
        {
            phase = BackupPhase.Encrypting;
            var keyId = settings.Direct is null ? KeyFor(settings) : null;
            Enter(BackupPhase.BackingUp);
            if (keeper is not null)
            {
                await keeper.BeginAsync().ConfigureAwait(false);
            }

            var request = new BackupRequest
            {
                Server = run.Server,
                Database = database,
                Method = target.Method,
                Staging = target.Staging,
                FileName = fileName,
                Compression = draft.Compression,
                CopyOnly = copyOnly,
                Parent = parentArtifact,
                Taken = keeper is null ? null : keeper.TakenAsync,
                BytesWritten = new InlineProgress<long>(bytes =>
                    run.Report(new BackupProgress(BackupPhase.BackingUp, database, index, total) { TransferredBytes = bytes, Kind = kindName, Attempt = attempt })),
            };
            var local = keeper is null ? cancellationToken : CancellationToken.None;
            BackupArtifact engineArtifact;
            if (settings.Direct is { } plan)
            {
                request = request with
                {
                    Direct = new DirectWriteTarget(plan.Location, draft.StoredKey!) { NativeEncryptionCertificate = plan.Certificate, Verify = settings.Verify },
                };
                engineArtifact = await target.Engine.Backup.BackupAsync(request, null, cancellationToken).ConfigureAwait(false);
                await RecordTakenAsync(run, keeper, engineArtifact).ConfigureAwait(false);
                return await FinishDirectAsync(run, storages.Targets[0], storages, draft, target.Method.Kind, engineArtifact, copyOnly, null, keeper, started, index, total, attempt, Enter, local)
                    .ConfigureAwait(false);
            }

            Directory.CreateDirectory(target.Staging.AgentDirectory);
            backupPath = request.AgentPath;
            var backupPercent = new InlineProgress<int>(p =>
                run.Report(new BackupProgress(BackupPhase.BackingUp, database, index, total) { Percent = p, Kind = kindName, Attempt = attempt }));
            engineArtifact = await target.Engine.Backup.BackupAsync(request, backupPercent, cancellationToken).ConfigureAwait(false);
            backupPath = engineArtifact.Path;
            await RecordTakenAsync(run, keeper, engineArtifact).ConfigureAwait(false);
            var upload = await FinishAsync(run, settings, draft, target.Method.Kind, engineArtifact, copyOnly, null, keyId, keeper, phase => Enter(phase), local).ConfigureAwait(false);
            phase = BackupPhase.Uploading;
            (backupPath, keeper) = (null, null);
            return await UploadAsync(run, storages, upload, started, index, total, attempt, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception) when (cancellationToken.IsCancellationRequested)
        {
            Discard();
            return null;
        }
        catch (Exception ex)
        {
            return FailedUnit(run, ex, database, phase, kindName, started, index, total, attempt, Discard());
        }

        bool Discard()
        {
            if (keeper is { Reported: true })
            {
                run.Unfinished[database] = keeper.Log;
                run.Waiting.TryAdd(database, 0);
                LogLogUnfinished(run.Server.DisplayName, database, fileName);
                return true;
            }

            keeper?.Drop();
            FileCleanup.TryDelete(backupPath);
            if (backupPath is not null)
            {
                FileCleanup.TryDelete(backupPath + ContentCompression.ZstdSuffix);
            }

            return false;
        }
    }

    private BackupResult FailedUnit(RunContext run, Exception exception, string database, BackupPhase phase, string kindName, long started, int index, int total, int attempt, bool kept)
    {
        LogDatabaseFailed(exception, run.Server.DisplayName, database, phase);
        run.Report(new BackupProgress(BackupPhase.Failed, database, index, total)
        {
            Code = BackupProgressCode.DatabaseFailed,
            Detail = exception.Message,
            Kind = kindName,
            Attempt = attempt,
        });
        return new BackupResult
        {
            Database = database,
            Status = BackupStatus.Failed,
            FailedPhase = phase,
            ErrorCode = ErrorCodeOf(exception),
            ErrorDetail = kept ? exception.Message + PendingDetail : exception.Message,
            Duration = _time.GetElapsedTime(started),
            BackupKind = kindName,
        };
    }

    private KeyId? KeyFor(RunSettings settings)
        => !settings.Options.Encryption.Enabled
            ? null
            : _encryptor.ActiveKeyId
              ?? throw new BackupEncryptionException(BackupEncryptionErrors.NoActiveKey, "The keyring has no active key to encrypt with.");

    private async Task RecordTakenAsync(RunContext run, LogKeeper? keeper, BackupArtifact artifact)
    {
        if (keeper is not { Reported: true })
        {
            return;
        }

        try
        {
            await keeper.TakenAsync(artifact with { OnServer = false, Unconfirmed = false }).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            LogPendingLogFailed(ex, run.Server.DisplayName, keeper.Log.Unit, keeper.Log.FileName);
        }
    }

    private async Task<ArtifactUpload> FinishAsync(
        RunContext run,
        RunSettings settings,
        PendingLog draft,
        BackupKind kind,
        BackupArtifact engineArtifact,
        bool? copyOnly,
        DateTimeOffset? finishedUtc,
        KeyId? keyId,
        LogKeeper? keeper,
        Action<BackupPhase> enter,
        CancellationToken cancellationToken)
    {
        var options = settings.Options;
        var path = engineArtifact.Path;
        long? decodedSize = null;
        if (keeper is not null && !File.Exists(path) && File.Exists(path + ContentCompression.ZstdSuffix))
        {
            path += ContentCompression.ZstdSuffix;
            decodedSize = keeper.Log.DecodedSize;
        }
        else
        {
            var staged = new StagedArtifact(run.Server, settings.Staging, path)
            {
                Metadata = engineArtifact.Metadata,
                UnitKind = ArtifactNames.UnitKindOf(draft.UnitKind),
            };
            try
            {
                if (settings.Verify && settings.Engine.Capabilities.SupportsNativeVerify)
                {
                    enter(BackupPhase.Verifying);
                    await settings.Engine.Backup.VerifyAsync(staged, cancellationToken).ConfigureAwait(false);
                }
            }
            finally
            {
                await settings.Engine.Backup.ReleaseAsync(staged, CancellationToken.None).ConfigureAwait(false);
            }

            if (draft.Compression && !engineArtifact.Compressed)
            {
                enter(BackupPhase.Compressing);
                try
                {
                    var size = new FileInfo(path).Length;
                    if (keeper is not null)
                    {
                        await keeper.CompressingAsync(size).ConfigureAwait(false);
                    }

                    path = await ContentCompression.CompressAsync(path, cancellationToken).ConfigureAwait(false);
                    decodedSize = size;
                }
                catch (IOException ex) when (keeper is not null && File.Exists(path))
                {
                    LogStoredUncompressed(ex, run.Server.DisplayName, draft.Unit);
                }
            }
        }

        enter(BackupPhase.Hashing);
        var (sha256, size256) = await ComputeSha256Async(path, cancellationToken).ConfigureAwait(false);
        enter(BackupPhase.Encrypting);
        var metadata = MetadataOf(engineArtifact);
        var partName = Path.GetFileName(path);
        var artifact = ArtifactOf(run, draft, kind, engineArtifact, copyOnly, finishedUtc, metadata) with
        {
            PlaintextSize = size256,
            PlaintextSha256 = sha256,
            Encrypted = keyId is not null,
            KeyId = keyId?.ToString(),
            ChunkSize = keyId is null ? null : options.Encryption.ChunkSize,
            Parts = [new ArtifactPart(partName, size256, sha256) { DecodedSize = decodedSize }],
        };
        await _catalog.UpsertArtifactAsync(artifact, cancellationToken).ConfigureAwait(false);
        return new ArtifactUpload
        {
            Artifact = artifact,
            StagingPath = path,
            PartName = partName,
            Folder = ArtifactKeys.Folder(run.Server.EffectiveStoragePrefix, draft.Unit, artifact.ArtifactId),
            Encryptor = keyId is null ? null : _encryptor,
            KeyId = keyId,
            ChunkSize = options.Encryption.ChunkSize,
            EngineMetadata = metadata,
            PendingFile = keeper?.File,
        };
    }

    private CatalogArtifact ArtifactOf(RunContext run, PendingLog draft, BackupKind kind, BackupArtifact engineArtifact, bool? copyOnly, DateTimeOffset? finishedUtc, JsonObject metadata)
        => new()
        {
            ArtifactId = draft.ArtifactId,
            SourceId = run.Server.Id,
            EngineId = draft.EngineId,
            Unit = draft.Unit,
            UnitKind = ArtifactNames.UnitKindOf(draft.UnitKind),
            BackupKind = ArtifactNames.KindName(kind),
            StartedUtc = draft.StartedUtc,
            FinishedUtc = finishedUtc ?? _time.GetUtcNow(),
            ProductVersion = ProductInfo.Version,
            ParentArtifactId = draft.ParentArtifactId,
            CopyOnly = engineArtifact.CopyOnly ?? copyOnly ?? false,
            JobId = draft.JobId,
            EngineMetadata = metadata.ToJsonString(),
        };

    private async Task<BackupResult?> ResumeUnitAsync(
        RunContext run,
        RunSettings settings,
        RunStorages storages,
        PlannedUnit unit,
        PendingLog log,
        int index,
        int total,
        int attempt,
        CancellationToken cancellationToken)
    {
        var started = _time.GetTimestamp();
        var phase = BackupPhase.BackingUp;
        var kindName = ArtifactNames.LogBackup;

        void Enter(BackupPhase next, long size = 0)
        {
            phase = next;
            run.Report(new BackupProgress(next, unit.Name, index, total, size) { Kind = kindName, Attempt = attempt });
        }

        try
        {
            Enter(BackupPhase.BackingUp);
            var resumed = await ResumeAsync(run, settings, storages, log, cancellationToken).ConfigureAwait(false);
            if (resumed is var (keeper, artifact))
            {
                if (log.StoredKey is not null)
                {
                    return await FinishDirectAsync(run, TargetOf(storages, log), storages, keeper.Log, BackupKind.Log, artifact, null, keeper.Log.TakenUtc, keeper, started, index, total, attempt, Enter, CancellationToken.None)
                        .ConfigureAwait(false);
                }

                var upload = await FinishAsync(run, settings, keeper.Log, BackupKind.Log, artifact, null, keeper.Log.TakenUtc, KeyFor(settings), keeper, next => Enter(next), CancellationToken.None).ConfigureAwait(false);
                phase = BackupPhase.Uploading;
                return await UploadAsync(run, storages, upload, started, index, total, attempt, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (Exception) when (cancellationToken.IsCancellationRequested)
        {
            return null;
        }
        catch (Exception ex)
        {
            run.Unfinished[unit.Name] = PendingLogs.Read(settings.Staging.AgentDirectory).FirstOrDefault(l => string.Equals(l.ArtifactId, log.ArtifactId, StringComparison.Ordinal)) ?? log;
            return FailedUnit(run, ex, unit.Name, phase, kindName, started, index, total, attempt, kept: true);
        }

        run.Waiting.TryRemove(unit.Name, out _);
        return await BackupUnitAsync(run, settings, storages, unit, index, total, attempt, cancellationToken).ConfigureAwait(false);
    }

    private static StorageTarget TargetOf(RunStorages storages, PendingLog log)
        => storages.Targets.FirstOrDefault(t => string.Equals(t.Id, log.TargetId, StringComparison.Ordinal))
           ?? throw new StorageException(StorageErrorKind.Permanent, StorageErrorCodes.TargetNotFound, $"Storage target '{log.TargetId}', which holds the log backup, is not a target of this run.");

    private async Task<(LogKeeper Keeper, BackupArtifact Artifact)?> ResumeAsync(RunContext run, RunSettings settings, RunStorages storages, PendingLog log, CancellationToken cancellationToken)
    {
        var keeper = new LogKeeper(settings.Staging.AgentDirectory, log, _time) { Reported = true };
        var engine = settings.Engine;
        var path = settings.Staging.AgentPath(log.FileName);
        var direct = log.StoredKey is { } key
            ? new DirectWriteTarget(
                _storageProviders.DescribeForServerWrite(TargetOf(storages, log))
                    ?? throw new EngineOperationException(BackupErrorCodes.DirectWriteUnavailable, $"Storage target '{log.TargetId}' does not take direct writes any more."),
                key)
            {
                Verify = settings.Verify,
            }
            : null;
        var artifact = log.Artifact is { OnServer: false, Unconfirmed: false } known
            ? known with { Path = direct is null ? path : "" }
            : await engine.Backup.CollectAsync(
                    new BackupRequest
                    {
                        Server = run.Server,
                        Database = log.Unit,
                        Method = engine.Capabilities.FindMethod(BackupKind.Log, log.UnitKind)
                            ?? throw new EngineOperationException(EngineErrorCodes.CapabilityNotSupported, $"Database engine '{engine.Id}' takes no log backups of {log.UnitKind}."),
                        Staging = settings.Staging,
                        FileName = log.FileName,
                        Compression = log.Compression,
                        Direct = direct,
                        Taken = keeper.TakenAsync,
                    },
                    log.Artifact,
                    cancellationToken)
                .ConfigureAwait(false);
        if (artifact is not null && (direct is not null || File.Exists(path) || File.Exists(path + ContentCompression.ZstdSuffix)))
        {
            await RecordTakenAsync(run, keeper, artifact).ConfigureAwait(false);
            return (keeper, artifact);
        }

        if (artifact is not null)
        {
            LogPendingLogGone(run.Server.DisplayName, log.Unit, path);
        }

        if (direct is null)
        {
            FileCleanup.TryDelete(path);
        }

        keeper.Drop();
        return null;
    }

    private async Task FinishPendingLogsAsync(RunContext run, RunSettings settings, RunStorages storages, CancellationToken cancellationToken)
    {
        var pending = PendingLogs.Read(settings.Staging.AgentDirectory)
            .Where(l => string.Equals(l.SourceId, run.Server.Id, StringComparison.Ordinal) && string.Equals(l.EngineId, settings.Engine.Id, StringComparison.Ordinal));
        foreach (var ofJob in pending.GroupBy(l => l.JobId, StringComparer.Ordinal))
        {
            var allowed = MayFinish(run, ofJob.Key, out var takenOver);
            using (takenOver)
            {
                foreach (var log in ofJob)
                {
                    try
                    {
                        if (allowed && await FinishPendingLogAsync(run, settings, storages, log, cancellationToken).ConfigureAwait(false))
                        {
                            continue;
                        }
                    }
                    catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
                    {
                        LogPendingLogFailed(ex, run.Server.DisplayName, log.Unit, log.FileName);
                    }

                    if (!allowed || !await GiveUpAsync(run, settings, log, cancellationToken).ConfigureAwait(false))
                    {
                        run.Waiting.TryAdd(log.Unit, 0);
                    }
                }
            }
        }
    }

    private async Task<bool> GiveUpAsync(RunContext run, RunSettings settings, PendingLog log, CancellationToken cancellationToken)
    {
        if (!RetentionPlanner.IsLocalFileExpired(log.StartedUtc, settings.Options.Retention, _time.GetUtcNow()))
        {
            return false;
        }

        var entries = await _catalog.ListAsync(
                new CatalogQuery { SourceId = log.SourceId, Unit = log.Unit, UnitKind = ArtifactNames.UnitKindOf(log.UnitKind), States = [CopyState.Committed] },
                cancellationToken)
            .ConfigureAwait(false);
        if (!entries.Any(e => string.Equals(e.Artifact.Unit, log.Unit, StringComparison.Ordinal)
                              && ArtifactNames.KindOf(e.Artifact.BackupKind) == BackupKind.Full
                              && e.Artifact.StartedUtc > log.StartedUtc))
        {
            return false;
        }

        var path = settings.Staging.AgentPath(log.FileName);
        LogPendingLogGivenUp(run.Server.DisplayName, log.Unit, log.FileName);
        if (log.StoredKey is null)
        {
            await settings.Engine.Backup.ReleaseAsync(new StagedArtifact(run.Server, settings.Staging, path), CancellationToken.None).ConfigureAwait(false);
            FileCleanup.TryDelete(path);
            FileCleanup.TryDelete(path + ContentCompression.ZstdSuffix);
        }

        PendingLogs.Delete(settings.Staging.AgentDirectory, log.FileName);
        return true;
    }

    private async Task<bool> FinishPendingLogAsync(RunContext run, RunSettings settings, RunStorages storages, PendingLog log, CancellationToken cancellationToken)
    {
        var directory = settings.Staging.AgentDirectory;
        var copies = await _catalog.GetCopiesAsync(log.ArtifactId, cancellationToken).ConfigureAwait(false);
        if (copies.Any(c => c.State == CopyState.Committed) || (copies.Count > 0 && log.StoredKey is null))
        {
            PendingLogs.Delete(directory, log.FileName);
            return true;
        }

        if (await ResumeAsync(run, settings, storages, log, cancellationToken).ConfigureAwait(false) is not var (keeper, artifact))
        {
            return true;
        }

        var finished = keeper.Log.TakenUtc ?? log.StartedUtc;
        if (log.StoredKey is not null)
        {
            var result = await FinishDirectAsync(run, TargetOf(storages, log), storages, keeper.Log, BackupKind.Log, artifact, null, finished, keeper, _time.GetTimestamp(), 0, 0, 1, null, cancellationToken).ConfigureAwait(false);
            if (result.Status == BackupStatus.Success)
            {
                LogHeldLogStored(run.Server.DisplayName, log.Unit, log.ArtifactId);
            }
            else
            {
                run.Held.TryAdd(log.ArtifactId, 0);
            }

            return true;
        }

        var upload = await FinishAsync(run, settings, keeper.Log, BackupKind.Log, artifact, null, finished, KeyFor(settings), keeper, _ => { }, cancellationToken).ConfigureAwait(false);
        await RecordUnstoredAsync(storages, upload, []).ConfigureAwait(false);
        keeper.Drop();
        return true;
    }

    private bool MayFinish(RunContext run, string? jobId, out IDisposable? takenOver)
    {
        takenOver = null;
        if (string.Equals(jobId, run.Job?.Id, StringComparison.Ordinal))
        {
            return true;
        }

        if (run.Server.Jobs.Any(j => j.Enabled && string.Equals(j.Id, jobId, StringComparison.Ordinal)))
        {
            return false;
        }

        takenOver = _runLock.TryAcquire(run.Server.Id, jobId);
        return takenOver is not null;
    }

    private async Task<BackupResult> UploadAsync(
        RunContext run,
        RunStorages storages,
        ArtifactUpload upload,
        long started,
        int index,
        int total,
        int attempt,
        CancellationToken cancellationToken)
    {
        var artifact = upload.Artifact;
        var database = artifact.Unit;
        var kindName = artifact.BackupKind;
        var expected = upload.ExpectedCiphertextSize;
        run.Report(new BackupProgress(BackupPhase.Uploading, database, index, total, expected) { Kind = kindName, Attempt = attempt });
        var publisher = new CopyPublisher(_catalog, _time, Jitter, _logger);
        BackupCopyResult[] copies = [];
        var kept = false;
        try
        {
            copies = await Task.WhenAll(storages.Targets.Select(storageTarget => PublishCopyAsync(
                    publisher, upload, storageTarget, storages, _throttles.For(storageTarget), ProgressOn(storageTarget), cancellationToken)))
                .ConfigureAwait(false);
        }
        finally
        {
            kept = await KeepUnstoredLogAsync(run, storages, upload, copies).ConfigureAwait(false);
            if (!kept)
            {
                FileCleanup.TryDelete(upload.StagingPath);
                FileCleanup.TryDelete(upload.PendingFile);
            }
        }

        IProgress<long> ProgressOn(StorageTarget storageTarget) => new InlineProgress<long>(bytes =>
            run.Report(new BackupProgress(BackupPhase.Uploading, database, index, total, expected)
            {
                TargetId = storageTarget.Id,
                TransferredBytes = bytes,
                Percent = expected > 0 ? (int)Math.Clamp(bytes * 100 / expected, 0, 100) : 100,
                Kind = kindName,
            }));

        var first = copies.FirstOrDefault(c => c.Status == BackupCopyStatus.Committed);
        var stored = copies.Any(c => c.Status == BackupCopyStatus.Committed);
        var failed = copies.Where(c => c.Status == BackupCopyStatus.Failed).ToList();
        var result = new BackupResult
        {
            Database = database,
            Status = BackupStatus.Success,
            BackupPath = upload.StagingPath,
            PlainSha256 = artifact.PlaintextSha256,
            ArtifactId = artifact.ArtifactId,
            StorageObjectId = first is null ? null : $"{first.TargetId}:{first.DataObjectKey}",
            StorageObjectName = first?.DataObjectKey is { } key ? StorageKey.NameOf(key) : null,
            SizeBytes = artifact.PlaintextSize,
            Duration = _time.GetElapsedTime(started),
            Copies = copies,
            BackupKind = kindName,
        };

        if (failed.Count > 0)
        {
            var detail = string.Join("; ", failed.Select(c => $"{c.TargetId}: {c.ErrorCode}"));
            LogCopiesFailed(run.Server.DisplayName, database, detail);
            run.Report(new BackupProgress(BackupPhase.Failed, database, index, total)
            {
                Code = BackupProgressCode.CopyFailed,
                Detail = detail,
                Kind = kindName,
                Attempt = attempt,
            });
            return result with
            {
                Status = stored ? BackupStatus.Partial : BackupStatus.Failed,
                FailedPhase = BackupPhase.Uploading,
                ErrorCode = BackupErrorCodes.CopyFailed,
                ErrorDetail = kept ? detail + HeldDetail : detail,
            };
        }

        run.Report(new BackupProgress(BackupPhase.Done, database, index, total, artifact.PlaintextSize) { Kind = kindName, Attempt = attempt });
        return result;
    }

    private async Task<bool> KeepUnstoredLogAsync(RunContext run, RunStorages storages, ArtifactUpload upload, IReadOnlyCollection<BackupCopyResult> copies)
    {
        var artifact = upload.Artifact;
        run.Unstored.TryRemove(artifact.Unit, out _);
        if (artifact.BackupKind != ArtifactNames.LogBackup || copies.Any(c => c.Status == BackupCopyStatus.Committed))
        {
            return false;
        }

        try
        {
            if (await RecordUnstoredAsync(storages, upload, copies).ConfigureAwait(false))
            {
                return false;
            }

            FileCleanup.TryDelete(upload.PendingFile);
        }
        catch (Exception ex)
        {
            LogHeldLogsFailed(ex, run.Server.DisplayName);
        }

        if (!OnlyThisFileFailed(copies))
        {
            run.Held.TryAdd(artifact.ArtifactId, 0);
        }

        run.Unstored[artifact.Unit] = upload;
        LogLogHeld(run.Server.DisplayName, artifact.Unit, artifact.ArtifactId);
        return true;
    }

    private async Task<bool> RecordUnstoredAsync(RunStorages storages, ArtifactUpload upload, IReadOnlyCollection<BackupCopyResult> copies)
    {
        var recorded = await _catalog.GetCopiesAsync(upload.Artifact.ArtifactId, CancellationToken.None).ConfigureAwait(false);
        if (recorded.Any(c => c.State == CopyState.Committed))
        {
            return true;
        }

        var now = _time.GetUtcNow();
        foreach (var target in storages.Targets.Where(t => recorded.All(c => !string.Equals(c.TargetId, t.Id, StringComparison.Ordinal))))
        {
            await _catalog.UpsertCopyAsync(
                    new CatalogCopy
                    {
                        ArtifactId = upload.Artifact.ArtifactId,
                        TargetId = target.Id,
                        State = CopyState.Failed,
                        ManifestKey = ArtifactKeys.ManifestKey(upload.Folder, upload.Encrypted),
                        DataObjectKey = ArtifactKeys.DataKey(upload.Folder, upload.PartName, upload.Encrypted),
                        ErrorCode = copies.FirstOrDefault(c => c.TargetId == target.Id)?.ErrorCode ?? BackupErrorCodes.Cancelled,
                        CreatedUtc = now,
                        StateChangedUtc = now,
                    },
                    CancellationToken.None)
                .ConfigureAwait(false);
        }

        return false;
    }

    private static bool OnlyThisFileFailed(IReadOnlyCollection<BackupCopyResult> copies)
        => copies.Count > 0 && copies.All(c => c.ErrorCode is StorageErrorCodes.ObjectTooLarge or StorageErrorCodes.IntegrityMismatch);

    private async Task UploadHeldLogsAsync(RunContext run, RunSettings settings, RunStorages storages, CancellationToken cancellationToken)
    {
        try
        {
            await FinishPendingLogsAsync(run, settings, storages, cancellationToken).ConfigureAwait(false);
            var found = await HeldLogs.FindAsync(_catalog, run.Server.Id, settings.Staging.AgentDirectory, _engines.ArtifactExtensions, cancellationToken).ConfigureAwait(false);
            var unreachable = new HashSet<string>(StringComparer.Ordinal);
            foreach (var ofJob in found.GroupBy(h => h.Artifact.JobId, StringComparer.Ordinal))
            {
                var allowed = MayFinish(run, ofJob.Key, out var takenOver);
                using var release = takenOver;
                foreach (var held in ofJob)
                {
                    if (!allowed || !await UploadHeldLogAsync(run, settings, storages, held, unreachable, cancellationToken).ConfigureAwait(false))
                    {
                        run.Held.TryAdd(held.Artifact.ArtifactId, 0);
                    }
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            LogHeldLogsFailed(ex, run.Server.DisplayName);
        }
        catch (OperationCanceledException)
        {
            LogHeldLogsInterrupted(run.Server.DisplayName);
        }
    }

    private async Task<bool> UploadHeldLogAsync(
        RunContext run,
        RunSettings settings,
        RunStorages storages,
        HeldLog held,
        HashSet<string> unreachable,
        CancellationToken cancellationToken)
    {
        var artifact = held.Artifact;
        var recorded = storages.Targets.Where(t => held.Copies.Any(c => string.Equals(c.TargetId, t.Id, StringComparison.Ordinal))).ToList();
        var targets = (recorded.Count > 0 ? recorded : storages.Targets).Where(t => !unreachable.Contains(t.Id)).ToList();
        if (targets.Count == 0)
        {
            return false;
        }

        var (sha256, _) = await ComputeSha256Async(held.Path, cancellationToken).ConfigureAwait(false);
        if (!string.Equals(sha256, artifact.PlaintextSha256, StringComparison.OrdinalIgnoreCase))
        {
            LogHeldLogChanged(run.Server.DisplayName, artifact.Unit, held.Path);
            return true;
        }

        KeyId? keyId = null;
        if (artifact.Encrypted || settings.Options.Encryption.Enabled)
        {
            keyId = _encryptor.ActiveKeyId;
            if (keyId is null)
            {
                return false;
            }

            artifact = artifact with { Encrypted = true, KeyId = keyId.ToString(), ChunkSize = settings.Options.Encryption.ChunkSize };
            await _catalog.UpsertArtifactAsync(artifact, cancellationToken).ConfigureAwait(false);
        }

        var upload = new ArtifactUpload
        {
            Artifact = artifact,
            StagingPath = held.Path,
            PartName = artifact.Parts[0].Name,
            Folder = ArtifactKeys.Folder(run.Server.EffectiveStoragePrefix, artifact.Unit, artifact.ArtifactId),
            Encryptor = keyId is null ? null : _encryptor,
            KeyId = keyId,
            ChunkSize = settings.Options.Encryption.ChunkSize,
            EngineMetadata = JsonNode.Parse(artifact.EngineMetadata) as JsonObject ?? [],
        };
        var publisher = new CopyPublisher(_catalog, _time, Jitter, _logger);
        var copies = await Task.WhenAll(targets.Select(t => PublishCopyAsync(publisher, upload, t, storages, _throttles.For(t), null, cancellationToken))).ConfigureAwait(false);
        if (copies.Any(c => c.Status == BackupCopyStatus.Committed))
        {
            FileCleanup.TryDelete(held.Path);
            LogHeldLogStored(run.Server.DisplayName, artifact.Unit, artifact.ArtifactId);
            return true;
        }

        if (OnlyThisFileFailed(copies))
        {
            return true;
        }

        unreachable.UnionWith(copies.Select(c => c.TargetId));
        return false;
    }

    private async Task<BackupResult> FinishDirectAsync(
        RunContext run,
        StorageTarget storageTarget,
        RunStorages storages,
        PendingLog draft,
        BackupKind kind,
        BackupArtifact engineArtifact,
        bool? copyOnly,
        DateTimeOffset? finishedUtc,
        LogKeeper? keeper,
        long started,
        int index,
        int total,
        int attempt,
        Action<BackupPhase, long>? enter,
        CancellationToken cancellationToken)
    {
        var database = draft.Unit;
        var kindName = ArtifactNames.KindName(kind);
        var key = draft.StoredKey!;
        var storage = storages.Get(storageTarget);
        enter?.Invoke(BackupPhase.Hashing, 0);
        var (sha256, size) = await HashStoredAsync(storage, key, cancellationToken).ConfigureAwait(false);
        var metadata = MetadataOf(engineArtifact);
        var artifact = ArtifactOf(run, draft, kind, engineArtifact, copyOnly, finishedUtc, metadata) with
        {
            PlaintextSize = size,
            PlaintextSha256 = sha256,
            Parts = [new ArtifactPart(draft.FileName, size, sha256)],
        };
        await _catalog.UpsertArtifactAsync(artifact, cancellationToken).ConfigureAwait(false);
        enter?.Invoke(BackupPhase.Uploading, size);
        var upload = new ArtifactUpload
        {
            Artifact = artifact,
            StagingPath = "",
            PartName = draft.FileName,
            Folder = StorageKey.ParentOf(key),
            EngineMetadata = metadata,
        };
        var copy = await new CopyPublisher(_catalog, _time, Jitter, _logger)
            .PublishAsync(upload, storageTarget, storage, null, null, cancellationToken, new CopyPublisher.StoredData(size, sha256))
            .ConfigureAwait(false);
        var result = new BackupResult
        {
            Database = database,
            Status = copy.Status == BackupCopyStatus.Committed ? BackupStatus.Success : BackupStatus.Failed,
            PlainSha256 = sha256,
            ArtifactId = draft.ArtifactId,
            StorageObjectId = $"{storageTarget.Id}:{key}",
            StorageObjectName = StorageKey.NameOf(key),
            SizeBytes = size,
            Duration = _time.GetElapsedTime(started),
            Copies = [copy],
            BackupKind = kindName,
        };
        if (copy.Status != BackupCopyStatus.Committed)
        {
            if (enter is not null)
            {
                if (keeper is { Reported: true })
                {
                    run.Unfinished[database] = keeper.Log;
                    run.Held.TryAdd(draft.ArtifactId, 0);
                }
                else
                {
                    keeper?.Drop();
                }

                run.Report(new BackupProgress(BackupPhase.Failed, database, index, total) { Code = BackupProgressCode.CopyFailed, Detail = copy.ErrorCode, Kind = kindName, Attempt = attempt });
            }

            var detail = $"{storageTarget.Id}: {copy.ErrorCode}";
            return result with { FailedPhase = BackupPhase.Uploading, ErrorCode = BackupErrorCodes.CopyFailed, ErrorDetail = keeper is { Reported: true } ? detail + PendingDetail : detail };
        }

        keeper?.Drop();
        if (enter is not null)
        {
            run.Report(new BackupProgress(BackupPhase.Done, database, index, total, size) { Kind = kindName, Attempt = attempt });
        }

        return result;
    }

    private static async Task<(string Sha256, long Size)> HashStoredAsync(IBackupStorage storage, string key, CancellationToken cancellationToken)
    {
        var source = await storage.OpenReadAsync(key, 0, cancellationToken).ConfigureAwait(false);
        var stream = new TransferReadStream(source, computeSha256: true);
        await using (stream.ConfigureAwait(false))
        {
            await stream.CopyToAsync(Stream.Null, cancellationToken).ConfigureAwait(false);
            return (stream.Sha256Hex(), stream.BytesRead);
        }
    }

    private static async Task<BackupCopyResult> PublishCopyAsync(
        CopyPublisher publisher,
        ArtifactUpload upload,
        StorageTarget storageTarget,
        RunStorages storages,
        IUploadThrottle? throttle,
        IProgress<long>? progress,
        CancellationToken cancellationToken)
    {
        await Task.Yield();
        IBackupStorage storage;
        try
        {
            storage = storages.Get(storageTarget);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new BackupCopyResult(storageTarget.Id, BackupCopyStatus.Failed)
            {
                ErrorCode = StorageException.Classify(ex).Code,
                ErrorDetail = ex.Message,
            };
        }

        return await publisher.PublishAsync(upload, storageTarget, storage, throttle, progress, cancellationToken).ConfigureAwait(false);
    }

    private static JsonObject MetadataOf(BackupArtifact artifact)
    {
        var metadata = new JsonObject();
        foreach (var (name, value) in artifact.Metadata.OrderBy(p => p.Key, StringComparer.Ordinal))
        {
            metadata[name] = value;
        }

        return metadata;
    }

    internal static IEnumerable<(string Name, BackupMethod Method)> PlanUnits(
        IDatabaseEngine engine,
        BackupMethod databaseMethod,
        IEnumerable<DatabaseInfo> selected,
        IReadOnlyCollection<string>? onlyUnits)
        => PlanUnits(engine, databaseMethod, selected, onlyUnits, null, BackupKind.Full).Select(u => (u.Name, u.Method));

    internal static IEnumerable<PlannedUnit> PlanUnits(
        IDatabaseEngine engine,
        BackupMethod databaseMethod,
        IEnumerable<DatabaseInfo> candidates,
        IReadOnlyCollection<string>? onlyUnits,
        JobScope? scope,
        BackupKind kind)
    {
        var listed = candidates.ToList();
        var only = onlyUnits is { Count: > 0 } ? DatabaseNames.Resolve(onlyUnits, listed.Select(unit => unit.Name)) : null;
        var chosen = scope is { Mode: JobScopeMode.Chosen } ? DatabaseNames.Resolve(scope.Databases, listed.Select(unit => unit.Name)) : null;
        var seen = new HashSet<(BackupUnit, string)>();
        return listed
            .Where(unit => only is null || only.Contains(unit.Name))
            .Where(unit => chosen is null || (unit.Unit == BackupUnit.Database && chosen.Contains(unit.Name)))
            .Where(unit => kind == BackupKind.Full || unit.Unit == BackupUnit.Database)
            .Where(unit => scope is not { Mode: JobScopeMode.Eligible } || unit.IneligibleReason(kind) is null)
            .Where(unit => seen.Add((unit.Unit, unit.Name)))
            .Select(unit => (unit, method: unit.Unit == BackupUnit.Database ? databaseMethod : engine.Capabilities.FindMethod(BackupKind.Full, unit.Unit)))
            .Where(pair => pair.method is not null)
            .OrderBy(pair => pair.unit.Unit == BackupUnit.Globals ? 0 : 1)
            .Select(pair => new PlannedUnit(pair.unit.Name, pair.method!, pair.unit.Unit == BackupUnit.Database ? pair.unit.IneligibleReason(kind) : null) { SkipCode = pair.unit.SkipCode });
    }

    private static string? ErrorCodeOf(Exception exception) => exception switch
    {
        EngineOperationException engine => engine.Code,
        BackupEncryptionException encryption => encryption.Code,
        KeyringException keyring => keyring.Code,
        StorageException storage => storage.Code,
        SecretVaultException vault => vault.Code,
        _ => null,
    };

    private async Task<BackupRunReport> RefuseWithoutTargetAsync(RunContext run, TargetSelection selection)
    {
        var skipped = selection.Describe();
        LogNoStorageTarget(run.Server.DisplayName, skipped);
        try
        {
            await _audit.RecordAsync(
                    new AuditEvent(AuditActions.BackupRefused)
                    {
                        TargetType = AuditTargetTypes.ServerProfile,
                        TargetId = run.Server.Id,
                        Succeeded = false,
                        Detail = new Dictionary<string, string?>(StringComparer.Ordinal)
                        {
                            ["code"] = BackupErrorCodes.NoStorageTarget,
                            ["skipped"] = skipped,
                            ["jobId"] = run.Job?.Id,
                        },
                    },
                    CancellationToken.None)
                .ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            LogAuditFailed(ex, run.Server.DisplayName);
        }

        return await CompleteAsync(
                run,
                [],
                cancelled: false,
                BackupRunFailure.NoStorageTarget,
                $"{BackupErrorCodes.NoStorageTarget}: no enabled, valid storage target for this source; {skipped}.")
            .ConfigureAwait(false);
    }

    private async Task<(bool Cancelled, string? ErrorCode)> ApplyRetentionAsync(RunContext run, CancellationToken cancellationToken)
    {
        run.Report(new BackupProgress(BackupPhase.Retention));
        try
        {
            var report = await _retention.ApplyAsync(run.Server, cancellationToken).ConfigureAwait(false);
            if (report.Failed > 0)
            {
                LogRetentionIncomplete(run.Server.DisplayName, report.Failed);
                return (false, BackupErrorCodes.RetentionFailed);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return (true, null);
        }
        catch (Exception ex)
        {
            LogRetentionFailed(ex, run.Server.DisplayName);
            return (false, ErrorCodeOf(ex) ?? BackupErrorCodes.RetentionFailed);
        }

        return (false, null);
    }

    private async Task<BackupRunReport> CompleteAsync(
        RunContext run,
        List<BackupResult> results,
        bool cancelled,
        BackupRunFailure? failure = null,
        string? failureDetail = null,
        string? retentionErrorCode = null)
    {
        var report = run.Finish(_time.GetUtcNow(), results, cancelled, failure, failureDetail) with { RetentionErrorCode = retentionErrorCode };

        if (BackupRunEvents.From(report) is not null)
        {
            try
            {
                await _notifier.NotifyAsync(report, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                LogNotificationFailed(ex, run.Server.DisplayName);
            }
        }

        try
        {
            await _history.AppendAsync(report, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            LogHistoryFailed(ex, run.Server.DisplayName);
        }

        LogRunFinished(run.Server.DisplayName, report.SuccessCount, report.Results.Count, cancelled);
        run.Report(new BackupProgress(BackupPhase.Finished)
        {
            Code = FinishedCode(report),
            Detail = failureDetail ?? report.StopReason,
        });
        return report;
    }

    private static BackupProgressCode FinishedCode(BackupRunReport report) => report switch
    {
        { Cancelled: true, StopReason: not null } => BackupProgressCode.StopAfterReached,
        { Cancelled: true } => BackupProgressCode.Cancelled,
        { Failure: BackupRunFailure.ConnectionFailed } => BackupProgressCode.ConnectionFailed,
        { Failure: BackupRunFailure.SecretUnavailable } => BackupProgressCode.SecretUnavailable,
        { Failure: BackupRunFailure.RunAlreadyInProgress } => BackupProgressCode.RunAlreadyInProgress,
        { Failure: BackupRunFailure.UnknownEngine } => BackupProgressCode.UnknownEngine,
        { Failure: BackupRunFailure.BackupMethodUnsupported } => BackupProgressCode.BackupMethodUnsupported,
        { Failure: BackupRunFailure.NoStorageTarget } => BackupProgressCode.NoStorageTarget,
        { Failure: BackupRunFailure.NothingSelected } => BackupProgressCode.NothingSelected,
        { AnyFailed: true } => BackupProgressCode.CompletedWithErrors,
        _ => BackupProgressCode.Completed,
    };

    private static async Task<(string Sha256, long Size)> ComputeSha256Async(string path, CancellationToken cancellationToken)
    {
        var stream = File.OpenRead(path);
        await using (stream.ConfigureAwait(false))
        {
            var hash = await SHA256.HashDataAsync(stream, cancellationToken).ConfigureAwait(false);
            return (Convert.ToHexString(hash), stream.Length);
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Backup run for {Server} started ({Trigger}).")]
    private partial void LogRunStarted(string server, RunTrigger trigger);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Backup run of {Job} for {Server} was stopped: it ran longer than its stop-after limit.")]
    private partial void LogStopAfterReached(string server, string job);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The backup chain of {Database} on {Server} is broken ({Code}); the job does not take a full backup first.")]
    private partial void LogChainBroken(string server, string database, string code);

    [LoggerMessage(Level = LogLevel.Information, Message = "The backup chain of {Database} on {Server} is broken ({Code}); taking a full backup first.")]
    private partial void LogChainRepairedWithFull(string server, string database, string code);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Backup run for {Server} rejected: another run is in progress.")]
    private partial void LogRunAlreadyInProgress(string server);

    [LoggerMessage(Level = LogLevel.Error, Message = "Backup run for {Server} cannot start: its database engine is not registered.")]
    private partial void LogUnknownEngine(Exception exception, string server);

    [LoggerMessage(Level = LogLevel.Error, Message = "Backup run for {Server} refused before backing anything up: no usable storage target ({Skipped}).")]
    private partial void LogNoStorageTarget(string server, string skipped);

    [LoggerMessage(Level = LogLevel.Error, Message = "The storage targets of {Server} could not be read.")]
    private partial void LogTargetsUnavailable(Exception exception, string server);

    [LoggerMessage(Level = LogLevel.Error, Message = "Could not list databases on {Server}.")]
    private partial void LogConnectionFailed(Exception exception, string server);

    [LoggerMessage(Level = LogLevel.Error, Message = "Backup of {Database} on {Server} failed during {Phase}.")]
    private partial void LogDatabaseFailed(Exception exception, string server, string database, BackupPhase phase);

    [LoggerMessage(Level = LogLevel.Error, Message = "Backup of {Database} on {Server} was not stored on every target: {Detail}.")]
    private partial void LogCopiesFailed(string server, string database, string detail);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Log backup {Artifact} of {Database} on {Server} is not stored on any target; it stays in the staging folder and the next run uploads it.")]
    private partial void LogLogHeld(string server, string database, string artifact);

    [LoggerMessage(Level = LogLevel.Information, Message = "Log backup {Artifact} of {Database} on {Server} was waiting in the staging folder and is now stored.")]
    private partial void LogHeldLogStored(string server, string database, string artifact);

    [LoggerMessage(Level = LogLevel.Error, Message = "The log backup of {Database} on {Server} that waits in {File} is not the file that was written; it is not uploaded.")]
    private partial void LogHeldLogChanged(string server, string database, string file);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The log backup {File} of {Database} on {Server} was taken but could not be finished; it is kept and the next run finishes it.")]
    private partial void LogLogUnfinished(string server, string database, string file);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The unfinished log backup {File} of {Database} on {Server} could not be processed; it is kept.")]
    private partial void LogPendingLogFailed(Exception exception, string server, string database, string file);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The log backup {File} of {Database} on {Server} could never be finished and a newer full backup is stored; it is removed.")]
    private partial void LogPendingLogGivenUp(string server, string database, string file);

    [LoggerMessage(Level = LogLevel.Error, Message = "The unfinished log backup of {Database} on {Server} is gone; {File} does not exist any more.")]
    private partial void LogPendingLogGone(string server, string database, string file);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The log backup of {Database} on {Server} could not be compressed; it is stored uncompressed.")]
    private partial void LogStoredUncompressed(Exception exception, string server, string database);

    [LoggerMessage(Level = LogLevel.Error, Message = "The log backups of {Server} that wait in the staging folder could not be processed.")]
    private partial void LogHeldLogsFailed(Exception exception, string server);

    [LoggerMessage(Level = LogLevel.Information, Message = "The run of {Server} was stopped while it uploaded the log backups that wait in the staging folder.")]
    private partial void LogHeldLogsInterrupted(string server);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Backup run for {Server} found nothing to back up in its selection.")]
    private partial void LogNothingSelected(string server);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Retention for {Server} could not delete {Count} expired copies.")]
    private partial void LogRetentionIncomplete(string server, int count);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Retention for {Server} failed.")]
    private partial void LogRetentionFailed(Exception exception, string server);

    [LoggerMessage(Level = LogLevel.Error, Message = "Sending the run report for {Server} failed.")]
    private partial void LogNotificationFailed(Exception exception, string server);

    [LoggerMessage(Level = LogLevel.Error, Message = "Recording the run for {Server} in history failed.")]
    private partial void LogHistoryFailed(Exception exception, string server);

    [LoggerMessage(Level = LogLevel.Error, Message = "Recording the audit entry for {Server} failed.")]
    private partial void LogAuditFailed(Exception exception, string server);

    [LoggerMessage(Level = LogLevel.Information,
        Message = "Backup run for {Server} finished: {Succeeded}/{Total} succeeded, cancelled: {Cancelled}.")]
    private partial void LogRunFinished(string server, int succeeded, int total, bool cancelled);

    internal sealed record PlannedUnit(string Name, BackupMethod Method, string? IneligibleCode)
    {
        public string? SkipCode { get; init; }
    }

    private sealed record EngineTarget(IDatabaseEngine Engine, BackupMethod Method, StagingPathMap Staging);

    private sealed record RunSettings(
        IDatabaseEngine Engine,
        BackupMethod FullMethod,
        StagingPathMap Staging,
        bool Verify,
        bool? CopyOnly,
        bool FullWhenChainBroken,
        JobRetry Retry,
        LaganorOptions Options)
    {
        public DirectWritePlan? Direct { get; init; }
    }

    private sealed record DirectWritePlan(ObjectStoreLocation Location, string? Certificate);

    private sealed class LogKeeper(string directory, PendingLog log, TimeProvider time)
    {
        public PendingLog Log { get; private set; } = log;

        public string File { get; } = PendingLogs.PathOf(directory, log.FileName);

        public bool Reported { get; set; }

        public Task BeginAsync() => PendingLogs.SaveAsync(directory, Log);

        public Task TakenAsync(BackupArtifact artifact)
        {
            Reported = true;
            return SaveAsync(Log with { Artifact = artifact, TakenUtc = Log.TakenUtc ?? time.GetUtcNow() });
        }

        public Task CompressingAsync(long size) => SaveAsync(Log with { DecodedSize = size });

        public void Drop() => PendingLogs.Delete(directory, Log.FileName);

        private async Task SaveAsync(PendingLog next)
        {
            await PendingLogs.SaveAsync(directory, next).ConfigureAwait(false);
            Log = next;
        }
    }

    private sealed class RunStorages(IStorageProviderRegistry registry, IReadOnlyList<StorageTarget> targets) : IAsyncDisposable
    {
        private readonly Dictionary<string, IBackupStorage> _created = new(StringComparer.Ordinal);
        private readonly Lock _gate = new();

        public IReadOnlyList<StorageTarget> Targets { get; } = targets;

        public IBackupStorage Get(StorageTarget target)
        {
            lock (_gate)
            {
                if (!_created.TryGetValue(target.Id, out var storage))
                {
                    storage = registry.Create(target);
                    _created[target.Id] = storage;
                }

                return storage;
            }
        }

        public async ValueTask DisposeAsync()
        {
            List<IBackupStorage> created;
            lock (_gate)
            {
                created = [.. _created.Values];
                _created.Clear();
            }

            foreach (var storage in created)
            {
                try
                {
                    await storage.DisposeAsync().ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
                {
                    _ = ex;
                }
            }
        }
    }

    private sealed class RunContext(
        ServerProfile server,
        BackupJob? job,
        RunTrigger trigger,
        string? startedBy,
        DateTimeOffset startedUtc,
        IProgress<BackupProgress>? progress)
    {
        private readonly Lock _gate = new();

        public ConcurrentDictionary<string, byte> Held { get; } = new(StringComparer.Ordinal);

        public ConcurrentDictionary<string, ArtifactUpload> Unstored { get; } = new(StringComparer.Ordinal);

        public ConcurrentDictionary<string, PendingLog> Unfinished { get; } = new(StringComparer.Ordinal);

        public ConcurrentDictionary<string, byte> Waiting { get; } = new(StringComparer.Ordinal);

        public ServerProfile Server { get; } = server;

        public BackupJob? Job { get; } = job;

        public Func<string?> StopReason { get; set; } = () => null;

        public void Report(BackupProgress value)
        {
            if (progress is null)
            {
                return;
            }

            lock (_gate)
            {
                progress.Report(value with
                {
                    ServerId = Server.Id,
                    ServerName = Server.DisplayName,
                    JobId = Job?.Id,
                    JobName = Job?.DisplayName,
                });
            }
        }

        public BackupRunReport Finish(
            DateTimeOffset finishedUtc,
            List<BackupResult> results,
            bool cancelled,
            BackupRunFailure? failure = null,
            string? failureDetail = null) => new(startedUtc, results)
            {
                ServerId = Server.Id,
                ServerName = Server.DisplayName,
                EngineId = Server.Engine,
                FinishedUtc = finishedUtc,
                Cancelled = cancelled,
                Trigger = trigger,
                StartedBy = startedBy,
                Failure = failure,
                FailureDetail = failureDetail,
                JobId = Job?.Id,
                JobName = Job?.DisplayName,
                JobKind = Job is null ? ArtifactNames.FullBackup : ArtifactNames.KindName(Job.Kind),
                StopReason = cancelled ? StopReason() : null,
            };
    }
}
