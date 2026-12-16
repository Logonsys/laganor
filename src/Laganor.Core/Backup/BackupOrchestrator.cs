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

            result = await BackupUnitAsync(run, settings, storages, unit, index, total, attempt, cancellationToken).ConfigureAwait(false);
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
                (check, candidates) = await CheckChainAsync(run, settings.Engine, unit.Name, method, cancellationToken).ConfigureAwait(false);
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

    private async Task<(ChainCheckResult Result, IReadOnlyList<ChainCandidate> Candidates)> CheckChainAsync(RunContext run, IDatabaseEngine engine, string database, BackupMethod method, CancellationToken cancellationToken)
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
        var candidates = ChainCandidates(entries.Where(e => string.Equals(e.Artifact.Unit, database, StringComparison.Ordinal)));
        var result = await chain.CheckAsync(
                new ChainCheckRequest { Server = run.Server, Database = database, Kind = kind, Candidates = candidates },
                cancellationToken)
            .ConfigureAwait(false);
        return (result, candidates);
    }

    public static IReadOnlyList<ChainCandidate> ChainCandidates(IEnumerable<CatalogEntry> entriesOfUnit)
    {
        ArgumentNullException.ThrowIfNull(entriesOfUnit);
        return
        [
            .. entriesOfUnit
                .GroupBy(e => e.Artifact.ArtifactId, StringComparer.Ordinal)
                .Select(g => new ChainCandidate(ChainArtifact.From(g.First().Artifact), g.Any(e => e.Copy.State == CopyState.Committed)))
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
        var options = settings.Options;
        var started = _time.GetTimestamp();
        var artifactStarted = _time.GetUtcNow();
        var phase = BackupPhase.BackingUp;
        var kindName = ArtifactNames.KindName(target.Method.Kind);
        string? backupPath = null;
        string? stagingPath = null;

        void Enter(BackupPhase next, long size = 0)
        {
            phase = next;
            run.Report(new BackupProgress(next, database, index, total, size) { Kind = kindName, Attempt = attempt });
        }

        try
        {
            Enter(BackupPhase.BackingUp);
            var request = new BackupRequest
            {
                Server = run.Server,
                Database = database,
                Method = target.Method,
                Staging = target.Staging,
                FileName = UniqueFileName(target.Staging.AgentDirectory, database, artifactStarted, target.Method.ArtifactExtension),
                Compression = options.Backup.Compression,
                CopyOnly = copyOnly,
                Parent = parentArtifact,
                BytesWritten = new InlineProgress<long>(bytes =>
                    run.Report(new BackupProgress(BackupPhase.BackingUp, database, index, total) { TransferredBytes = bytes, Kind = kindName, Attempt = attempt })),
            };
            if (settings.Direct is { } plan)
            {
                return await BackupDirectAsync(run, settings, plan, request, target, storages, parentArtifactId, copyOnly, artifactStarted, started, database, index, total, attempt, kindName, Enter, cancellationToken)
                    .ConfigureAwait(false);
            }

            Directory.CreateDirectory(target.Staging.AgentDirectory);
            stagingPath = request.AgentPath;
            var backupPercent = new InlineProgress<int>(p =>
                run.Report(new BackupProgress(BackupPhase.BackingUp, database, index, total) { Percent = p, Kind = kindName, Attempt = attempt }));
            var engineArtifact = await target.Engine.Backup.BackupAsync(request, backupPercent, cancellationToken)
                .ConfigureAwait(false);
            backupPath = engineArtifact.Path;
            var staged = new StagedArtifact(run.Server, target.Staging, backupPath)
            {
                Metadata = engineArtifact.Metadata,
                UnitKind = ArtifactNames.UnitKindOf(target.Method.Unit),
            };
            try
            {
                if (settings.Verify && target.Engine.Capabilities.SupportsNativeVerify)
                {
                    Enter(BackupPhase.Verifying);
                    await target.Engine.Backup.VerifyAsync(staged, cancellationToken)
                        .ConfigureAwait(false);
                }
            }
            finally
            {
                await target.Engine.Backup.ReleaseAsync(staged, CancellationToken.None).ConfigureAwait(false);
            }

            long? decodedSize = null;
            if (options.Backup.Compression && !engineArtifact.Compressed)
            {
                Enter(BackupPhase.Compressing);
                decodedSize = new FileInfo(backupPath).Length;
                backupPath = await ContentCompression.CompressAsync(backupPath, cancellationToken).ConfigureAwait(false);
            }

            Enter(BackupPhase.Hashing);
            var (sha256, plainSize) = await ComputeSha256Async(backupPath, cancellationToken).ConfigureAwait(false);

            Enter(BackupPhase.Encrypting);
            KeyId? keyId = null;
            if (options.Encryption.Enabled)
            {
                keyId = _encryptor.ActiveKeyId
                    ?? throw new BackupEncryptionException(
                        BackupEncryptionErrors.NoActiveKey,
                        "The keyring has no active key to encrypt with.");
            }

            var metadata = MetadataOf(engineArtifact);
            var partName = Path.GetFileName(backupPath);
            var artifact = new CatalogArtifact
            {
                ArtifactId = ArtifactKeys.NewArtifactId(artifactStarted),
                SourceId = run.Server.Id,
                EngineId = target.Engine.Id,
                Unit = database,
                UnitKind = ArtifactNames.UnitKindOf(target.Method.Unit),
                BackupKind = kindName,
                StartedUtc = artifactStarted,
                FinishedUtc = _time.GetUtcNow(),
                PlaintextSize = plainSize,
                PlaintextSha256 = sha256,
                Encrypted = keyId is not null,
                KeyId = keyId?.ToString(),
                ChunkSize = keyId is null ? null : options.Encryption.ChunkSize,
                ProductVersion = ProductInfo.Version,
                ParentArtifactId = target.Method.Kind == BackupKind.Full ? null : parentArtifactId,
                CopyOnly = engineArtifact.CopyOnly ?? copyOnly ?? false,
                JobId = run.Job?.Id,
                EngineMetadata = metadata.ToJsonString(),
                Parts = [new ArtifactPart(partName, plainSize, sha256) { DecodedSize = decodedSize }],
            };
            await _catalog.UpsertArtifactAsync(artifact, cancellationToken).ConfigureAwait(false);

            var upload = new ArtifactUpload
            {
                Artifact = artifact,
                StagingPath = backupPath,
                PartName = partName,
                Folder = ArtifactKeys.Folder(run.Server.EffectiveStoragePrefix, database, artifact.ArtifactId),
                Encryptor = keyId is null ? null : _encryptor,
                KeyId = keyId,
                ChunkSize = options.Encryption.ChunkSize,
                EngineMetadata = metadata,
            };
            Enter(BackupPhase.Uploading, upload.ExpectedCiphertextSize);
            var publisher = new CopyPublisher(_catalog, _time, Jitter, _logger);
            var copies = await Task.WhenAll(storages.Targets.Select(storageTarget => PublishCopyAsync(
                    run, publisher, upload, storageTarget, storages, _throttles.For(storageTarget), database, index, total, kindName, cancellationToken)))
                .ConfigureAwait(false);
            FileCleanup.TryDelete(backupPath);

            var first = copies.FirstOrDefault(c => c.Status == BackupCopyStatus.Committed);
            var stored = copies.Any(c => c.Status == BackupCopyStatus.Committed);
            var failed = copies.Where(c => c.Status == BackupCopyStatus.Failed).ToList();
            var result = new BackupResult
            {
                Database = database,
                Status = BackupStatus.Success,
                BackupPath = backupPath,
                PlainSha256 = sha256,
                ArtifactId = artifact.ArtifactId,
                StorageObjectId = first is null ? null : $"{first.TargetId}:{first.DataObjectKey}",
                StorageObjectName = first?.DataObjectKey is { } key ? StorageKey.NameOf(key) : null,
                SizeBytes = plainSize,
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
                    ErrorDetail = detail,
                };
            }

            run.Report(new BackupProgress(BackupPhase.Done, database, index, total, plainSize) { Kind = kindName, Attempt = attempt });
            return result;
        }
        catch (Exception) when (cancellationToken.IsCancellationRequested)
        {
            FileCleanup.TryDelete(backupPath);
            FileCleanup.TryDelete(stagingPath);
            return null;
        }
        catch (Exception ex)
        {
            FileCleanup.TryDelete(backupPath);
            FileCleanup.TryDelete(stagingPath);
            LogDatabaseFailed(ex, run.Server.DisplayName, database, phase);
            run.Report(new BackupProgress(BackupPhase.Failed, database, index, total)
            {
                Code = BackupProgressCode.DatabaseFailed,
                Detail = ex.Message,
                Kind = kindName,
                Attempt = attempt,
            });
            return new BackupResult
            {
                Database = database,
                Status = BackupStatus.Failed,
                FailedPhase = phase,
                ErrorCode = ErrorCodeOf(ex),
                ErrorDetail = ex.Message,
                Duration = _time.GetElapsedTime(started),
                BackupKind = kindName,
            };
        }
    }

    private async Task<BackupResult> BackupDirectAsync(
        RunContext run,
        RunSettings settings,
        DirectWritePlan plan,
        BackupRequest request,
        EngineTarget target,
        RunStorages storages,
        string? parentArtifactId,
        bool? copyOnly,
        DateTimeOffset artifactStarted,
        long started,
        string database,
        int index,
        int total,
        int attempt,
        string kindName,
        Action<BackupPhase, long> enter,
        CancellationToken cancellationToken)
    {
        var artifactId = ArtifactKeys.NewArtifactId(artifactStarted);
        var folder = ArtifactKeys.Folder(run.Server.EffectiveStoragePrefix, database, artifactId);
        var partName = request.FileName;
        var key = ArtifactKeys.DataKey(folder, partName, encrypted: false);
        var direct = request with
        {
            Direct = new DirectWriteTarget(plan.Location, key) { NativeEncryptionCertificate = plan.Certificate, Verify = settings.Verify },
            Compression = settings.Options.Backup.Compression,
        };
        var engineArtifact = await target.Engine.Backup.BackupAsync(direct, null, cancellationToken).ConfigureAwait(false);
        var storageTarget = storages.Targets[0];
        var storage = storages.Get(storageTarget);
        enter(BackupPhase.Hashing, 0);
        var (sha256, size) = await HashStoredAsync(storage, key, cancellationToken).ConfigureAwait(false);
        var metadata = MetadataOf(engineArtifact);
        var artifact = new CatalogArtifact
        {
            ArtifactId = artifactId,
            SourceId = run.Server.Id,
            EngineId = target.Engine.Id,
            Unit = database,
            UnitKind = ArtifactNames.UnitKindOf(target.Method.Unit),
            BackupKind = kindName,
            StartedUtc = artifactStarted,
            FinishedUtc = _time.GetUtcNow(),
            PlaintextSize = size,
            PlaintextSha256 = sha256,
            Encrypted = false,
            ProductVersion = ProductInfo.Version,
            ParentArtifactId = target.Method.Kind == BackupKind.Full ? null : parentArtifactId,
            CopyOnly = engineArtifact.CopyOnly ?? copyOnly ?? false,
            JobId = run.Job?.Id,
            EngineMetadata = metadata.ToJsonString(),
            Parts = [new ArtifactPart(partName, size, sha256)],
        };
        await _catalog.UpsertArtifactAsync(artifact, cancellationToken).ConfigureAwait(false);
        enter(BackupPhase.Uploading, size);
        var upload = new ArtifactUpload
        {
            Artifact = artifact,
            StagingPath = "",
            PartName = partName,
            Folder = folder,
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
            ArtifactId = artifactId,
            StorageObjectId = $"{storageTarget.Id}:{key}",
            StorageObjectName = StorageKey.NameOf(key),
            SizeBytes = size,
            Duration = _time.GetElapsedTime(started),
            Copies = [copy],
            BackupKind = kindName,
        };
        if (copy.Status != BackupCopyStatus.Committed)
        {
            run.Report(new BackupProgress(BackupPhase.Failed, database, index, total) { Code = BackupProgressCode.CopyFailed, Detail = copy.ErrorCode, Kind = kindName, Attempt = attempt });
            return result with { FailedPhase = BackupPhase.Uploading, ErrorCode = BackupErrorCodes.CopyFailed, ErrorDetail = $"{storageTarget.Id}: {copy.ErrorCode}" };
        }

        run.Report(new BackupProgress(BackupPhase.Done, database, index, total, size) { Kind = kindName, Attempt = attempt });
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

    internal static string UniqueFileName(string directory, string database, DateTimeOffset started, string extension)
    {
        for (var offset = 0; offset < 600; offset++)
        {
            var name = BackupFileName.Create(database, started.AddSeconds(offset), extension);
            if (!File.Exists(Path.Combine(directory, name)))
            {
                return name;
            }
        }

        return BackupFileName.Create(database, started, extension);
    }

    private static async Task<BackupCopyResult> PublishCopyAsync(
        RunContext run,
        CopyPublisher publisher,
        ArtifactUpload upload,
        StorageTarget storageTarget,
        RunStorages storages,
        IUploadThrottle? throttle,
        string database,
        int index,
        int total,
        string kindName,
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

        var expected = upload.ExpectedCiphertextSize;
        var progress = new InlineProgress<long>(bytes =>
            run.Report(new BackupProgress(BackupPhase.Uploading, database, index, total, expected)
            {
                TargetId = storageTarget.Id,
                TransferredBytes = bytes,
                Percent = expected > 0 ? (int)Math.Clamp(bytes * 100 / expected, 0, 100) : 100,
                Kind = kindName,
            }));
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
        var only = onlyUnits is { Count: > 0 } ? new HashSet<string>(onlyUnits, StringComparer.OrdinalIgnoreCase) : null;
        var chosen = scope is { Mode: JobScopeMode.Chosen } ? new HashSet<string>(scope.Databases, StringComparer.OrdinalIgnoreCase) : null;
        var seen = new HashSet<(BackupUnit, string)>();
        return candidates
            .Where(unit => only is null || only.Contains(unit.Name))
            .Where(unit => chosen is null || (unit.Unit == BackupUnit.Database && chosen.Contains(unit.Name)))
            .Where(unit => kind == BackupKind.Full || unit.Unit == BackupUnit.Database)
            .Where(unit => scope is not { Mode: JobScopeMode.Eligible } || unit.IneligibleReason(kind) is null)
            .Where(unit => seen.Add((unit.Unit, unit.Name.ToUpperInvariant())))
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
