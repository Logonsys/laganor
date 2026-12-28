using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Laganor.Core.Catalog;
using Laganor.Core.Chains;
using Laganor.Core.Engines;
using Laganor.Core.Identity;
using Laganor.Core.Notifications;
using Laganor.Core.Restore;
using Laganor.Persistence;
using Laganor.Persistence.Audit;
using Laganor.Persistence.Profiles;
using Laganor.Persistence.Restores;
using Laganor.Persistence.Targets;
using Laganor.Server.Identity;
using Laganor.Server.Operations;
using Laganor.Server.Restores;
using Laganor.Server.Scheduling;

namespace Laganor.Server.Api;

public static class RestoreEndpoints
{
    public const string TargetType = "restore";
    public const int MaxListedBackups = 200;
    public const int DefaultTimelineDays = 8;
    public const int MaxTimelineDays = 60;

    public static void Map(RouteGroupBuilder api)
    {
        ArgumentNullException.ThrowIfNull(api);
        var sources = api.MapGroup("/sources");
        sources.MapGet("/{id}/restore/options", OptionsAsync).RequireAuthorization(Policies.Operate).Returns<RestoreOptionsDto>("GetRestoreOptions");
        sources.MapGet("/{id}/restore/timeline", TimelineAsync).RequireAuthorization(Policies.Operate).Returns<RestoreTimelineDto>("GetRestoreTimeline");
        sources.MapPost("/{id}/restore/evaluate", EvaluateAsync).RequireAuthorization(Policies.Operate).Returns<RestoreEvaluationDto>("EvaluateRestore");
        sources.MapPost("/{id}/restores", StartAsync).RequireAuthorization(Policies.Operate).StartsOperation("StartSourceRestore");
        sources.MapGet("/{id}/restores", ListAsync).RequireAuthorization(Policies.Read).Returns<PageDto<RestoreRunDto>>("ListSourceRestores");
    }

    public static ReasonDto Reason(string code, string? engineId) => new(code, DiagnosticText.Message(code, engineId), DiagnosticText.Fix(code, engineId), null);

    private static ReasonDto? ReasonOrNull(string? code, string engineId) => code is null ? null : Reason(code, engineId);

    private static async Task<IResult> OptionsAsync(
        HttpContext context,
        string id,
        IServerProfileRepository profiles,
        IDatabaseEngineRegistry engines,
        IStorageTargetRepository targets,
        RestoreCoordinator coordinator,
        SourceUnitCache unitCache)
    {
        var ct = context.RequestAborted;
        var stored = await SourceEndpoints.RequireAsync(profiles, id, ct).ConfigureAwait(false);
        var source = stored.Profile;
        var engine = engines.Resolve(source);
        var capabilities = engine.Capabilities.Restore;
        var units = await coordinator.UnitsAsync(source, ct).ConfigureAwait(false);
        var live = await unitCache.GetAsync(source, refresh: false, ct).ConfigureAwait(false);
        var databases = new List<RestoreDatabaseDto>();
        foreach (var (name, unit) in units.OrderBy(u => u.Key, StringComparer.OrdinalIgnoreCase))
        {
            var storedEntries = unit.Where(e => e.Stored(null)).ToList();
            if (storedEntries.Count == 0)
            {
                continue;
            }

            var (earliest, latest) = ChainPlanner.RestorableRange(unit, engine.Chain);
            var hasLogs = storedEntries.Any(e => e.Kind == BackupKind.Log);
            var pointInTime = capabilities?.PointInTime == true && engine.Chain is not null && hasLogs;
            var reason = pointInTime ? null
                : capabilities?.PointInTime == true ? RestoreCodes.NoLogBackups
                : capabilities?.ReasonFor(RestoreOption.PointInTime) ?? RestoreCodes.EngineCannotRestore;
            var info = live.Units.FirstOrDefault(u => string.Equals(u.Name, name, StringComparison.Ordinal));
            var newestFull = storedEntries.Where(e => e.Kind == BackupKind.Full).MaxBy(e => e.Artifact.StartedUtc);
            databases.Add(new RestoreDatabaseDto(
                name,
                info is { SizeBytes: > 0 } ? info.SizeBytes : newestFull?.Artifact.PlaintextSize,
                live.Live && info is not null,
                earliest,
                latest,
                pointInTime,
                ReasonOrNull(reason, engine.Id),
                [
                    .. storedEntries
                        .Where(e => e.Kind != BackupKind.Log || engine.Chain is not null)
                        .Where(e => e.Kind is BackupKind.Full or BackupKind.Differential)
                        .OrderByDescending(e => e.Artifact.FinishedUtc)
                        .Take(MaxListedBackups)
                        .Select(e => new RestoreBackupDto(e.Artifact.ArtifactId, e.Kind, e.Artifact.StartedUtc, e.Artifact.FinishedUtc, RestorePlanner.PointOf(e.Artifact), e.Artifact.PlaintextSize)),
                ]));
        }

        var servers = (await profiles.ListAsync(ct).ConfigureAwait(false))
            .Where(p => string.Equals(p.Profile.Engine, source.Engine, StringComparison.Ordinal))
            .OrderByDescending(p => string.Equals(p.Profile.Id, id, StringComparison.Ordinal))
            .ThenBy(p => p.Profile.DisplayName, StringComparer.OrdinalIgnoreCase)
            .Select(p => new RestoreServerDto(p.Profile.Id, p.Profile.DisplayName, p.Profile.Connection.Host, string.Equals(p.Profile.Id, id, StringComparison.Ordinal), p.Profile.Enabled))
            .ToList();
        var costs = await coordinator.ReadCostsAsync(ct).ConfigureAwait(false);
        var storage = (await targets.ListStoredAsync(ct).ConfigureAwait(false))
            .OrderBy(t => t.Target.DisplayName, StringComparer.OrdinalIgnoreCase)
            .Select(t => new RestoreStorageDto(t.Target.Id, t.Target.DisplayName, t.Target.Kind, costs.GetValueOrDefault(t.Target.Id)))
            .ToList();
        var capabilitiesDto = capabilities is null ? null : new RestoreCapabilitiesDto(
            capabilities.PointInTime,
            ReasonOrNull(capabilities.ReasonFor(RestoreOption.PointInTime), engine.Id),
            capabilities.Replace,
            ReasonOrNull(capabilities.ReasonFor(RestoreOption.Replace), engine.Id),
            capabilities.LeaveRestoring,
            ReasonOrNull(capabilities.ReasonFor(RestoreOption.LeaveRestoring), engine.Id),
            capabilities.ConsistencyCheck,
            capabilities.ConsistencyCheckName,
            ReasonOrNull(capabilities.ReasonFor(RestoreOption.ConsistencyCheck), engine.Id),
            capabilities.FilePlacements,
            ReasonOrNull(capabilities.ReasonFor(RestoreOption.FilePlacement), engine.Id),
            capabilities.ReportsTargetDiskSpace,
            ReasonOrNull(capabilities.ReasonFor(RestoreOption.TargetDiskSpace), engine.Id));
        return TypedResults.Ok(new RestoreOptionsDto(
            id,
            source.Engine,
            capabilities is not null,
            capabilities is null ? Reason(RestoreCodes.EngineCannotRestore, engine.Id) : null,
            capabilitiesDto,
            databases,
            servers,
            storage,
            context.User.MayReplace()));
    }

    private static async Task<IResult> TimelineAsync(
        HttpContext context,
        string id,
        string? database,
        int? days,
        IServerProfileRepository profiles,
        IDatabaseEngineRegistry engines,
        RestoreCoordinator coordinator,
        TimeProvider time)
    {
        var ct = context.RequestAborted;
        var stored = await SourceEndpoints.RequireAsync(profiles, id, ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(database))
        {
            throw ApiException.Validation("database", ValidationCodes.Required);
        }

        if (days is < 1 or > MaxTimelineDays)
        {
            throw ApiException.Validation("days", ValidationCodes.OutOfRange);
        }

        var chain = engines.TryResolve(stored.Profile.Engine, out var engine) ? engine.Chain : null;
        var now = time.GetUtcNow();
        var from = now - TimeSpan.FromDays(days ?? DefaultTimelineDays);
        var units = await coordinator.UnitsAsync(stored.Profile, ct).ConfigureAwait(false);
        var unit = units.GetValueOrDefault(database) ?? [];
        var failures = await coordinator.FailuresAsync(id, database, unit, now, ct).ConfigureAwait(false);
        var items = new List<RestoreTimelineItemDto>();
        ChainArtifact? previousLog = null;
        ChainArtifact? lastFull = null;
        foreach (var entry in unit.OrderBy(e => e.Artifact.StartedUtc))
        {
            var state = entry.Stored(null) ? "stored"
                : entry.Copies.Any(c => c.State is CopyState.Missing or CopyState.Deleted) ? "missing"
                : "failed";
            var continues = false;
            if (state == "stored" && chain is not null)
            {
                var current = ChainArtifact.From(entry.Artifact);
                if (entry.Kind == BackupKind.Full)
                {
                    lastFull = current;
                }
                else if (entry.Kind == BackupKind.Log)
                {
                    var anchor = previousLog ?? lastFull;
                    continues = anchor is not null && chain.FitLog(anchor, current) == LogFit.Continues;
                    previousLog = current;
                }
            }

            if (entry.Artifact.FinishedUtc >= from)
            {
                items.Add(new RestoreTimelineItemDto(entry.Kind, entry.Artifact.StartedUtc, entry.Artifact.FinishedUtc, state, entry.Artifact.ArtifactId, continues));
            }
        }

        items.AddRange(failures
            .Where(f => (f.FinishedUtc ?? f.StartedUtc) >= from)
            .Select(f => new RestoreTimelineItemDto(f.Kind, f.StartedUtc, f.FinishedUtc ?? f.StartedUtc, "failed", null, false)));
        return TypedResults.Ok(new RestoreTimelineDto(database, from, now, [.. items.OrderBy(i => i.StartedUtc)]));
    }

    private static async Task<IResult> EvaluateAsync(
        HttpContext context,
        string id,
        RestoreRequestDto? body,
        IServerProfileRepository profiles,
        RestoreCoordinator coordinator,
        TimeProvider time)
    {
        var request = EndpointSupport.Require(body);
        var stored = await SourceEndpoints.RequireAsync(profiles, id, context.RequestAborted).ConfigureAwait(false);
        var evaluation = await coordinator.EvaluateAsync(stored.Profile, request, context.User.MayReplace(), time.GetUtcNow(), context.RequestAborted)
            .ConfigureAwait(false);
        return TypedResults.Ok(ToDto(evaluation));
    }

    private static async Task<IResult> StartAsync(
        HttpContext context,
        string id,
        RestoreRequestDto? body,
        IServerProfileRepository profiles,
        RestoreCoordinator coordinator,
        IChainRestoreRunner runner,
        IRestoreRunStore runs,
        IAuditLog auditLog,
        OperationManager operations,
        AuditWriter audit,
        INotifier notifier,
        TimeProvider time)
    {
        var request = EndpointSupport.Require(body);
        var stored = await SourceEndpoints.RequireAsync(profiles, id, context.RequestAborted).ConfigureAwait(false);
        var administrator = context.User.MayReplace();
        if (request.Mode == RestoreMode.Replace && !administrator)
        {
            await EndpointSupport.AuditAsync(context, audit, "restore.refused", TargetType, null, new JsonObject { ["sourceId"] = id, ["error"] = RestoreApiCodes.ReplaceNeedsAdministrator }, AuditOutcome.Denied)
                .ConfigureAwait(false);
            throw new ApiException(StatusCodes.Status403Forbidden, RestoreApiCodes.ReplaceNeedsAdministrator);
        }

        var evaluation = await coordinator.EvaluateAsync(stored.Profile, request, administrator, time.GetUtcNow(), context.RequestAborted).ConfigureAwait(false);
        var refusal = Refusal(evaluation, request);
        if (refusal is not null)
        {
            await EndpointSupport.AuditAsync(
                    context,
                    audit,
                    "restore.refused",
                    TargetType,
                    null,
                    new JsonObject { ["sourceId"] = id, ["database"] = evaluation.Subject.Database, ["targetSourceId"] = evaluation.Target.Id, ["error"] = refusal.Code },
                    AuditOutcome.Failure)
                .ConfigureAwait(false);
            throw refusal;
        }

        var plan = evaluation.Planning.Plan!;
        var actor = context.User.Actor();
        var address = context.Connection.RemoteIpAddress?.ToString();
        var key = "restore:" + evaluation.Target.Id + "/" + evaluation.TargetDatabase.ToUpperInvariant();
        var operation = operations.Start(
            OperationKind.Restore,
            new OperationScope(SourceId: id, ArtifactId: plan.Steps[0].Artifact.ArtifactId),
            actor,
            key,
            RestoreApiCodes.TargetBusy,
            ctx => RunAsync(ctx, evaluation, runner, runs, auditLog, request.Notify == false ? null : notifier, actor, address, time));
        await EndpointSupport.AuditAsync(context, audit, "restore.started", TargetType, operation.Id, StartDetail(evaluation, request)).ConfigureAwait(false);
        return EndpointSupport.Accepted(operation);
    }

    private static ApiException? Refusal(RestoreEvaluation evaluation, RestoreRequestDto request)
    {
        if (evaluation.FieldErrors.Count > 0)
        {
            return new ApiException(StatusCodes.Status400BadRequest, ApiCodes.ValidationFailed, evaluation.FieldErrors);
        }

        if (evaluation.Planning.Plan is null)
        {
            return new ApiException(StatusCodes.Status422UnprocessableEntity, RestoreApiCodes.NotPossible);
        }

        var blocking = evaluation.Checks.Where(c => c.Blocks).ToList();
        if (blocking.Count > 0)
        {
            return new ApiException(StatusCodes.Status409Conflict, RestoreApiCodes.Blocked)
            {
                Diagnostics = [.. blocking.Select(c => DiagnosticDto.Of(c.ReasonCode ?? RestoreApiCodes.Blocked, Core.Diagnostics.DiagnosticSeverity.Error, evaluation.Subject.Engine.Id) with { Field = c.Code })],
            };
        }

        if (evaluation.Mode == RestoreMode.Replace && !string.Equals(request.Confirmation, evaluation.TargetDatabase, StringComparison.Ordinal))
        {
            return ApiException.Validation("confirmation", ApiCodes.ConfirmationRequired);
        }

        var acknowledged = request.Acknowledged ?? [];
        var missing = evaluation.AcknowledgementsNeeded.Where(c => !acknowledged.Contains(c, StringComparer.Ordinal)).ToList();
        return missing.Count > 0
            ? new ApiException(StatusCodes.Status409Conflict, RestoreApiCodes.AcknowledgementRequired)
            {
                Diagnostics = [.. missing.Select(c => new DiagnosticDto(c, Core.Diagnostics.DiagnosticSeverity.Warning, ApiText.Get(RestoreApiCodes.AcknowledgementRequired)) { Field = c })],
            }
            : null;
    }

    private static JsonObject StartDetail(RestoreEvaluation evaluation, RestoreRequestDto request)
    {
        var plan = evaluation.Planning.Plan!;
        return new JsonObject
        {
            ["sourceId"] = evaluation.Subject.Source.Id,
            ["database"] = evaluation.Subject.Database,
            ["pointUtc"] = plan.PointUtc.ToString("O", CultureInfo.InvariantCulture),
            ["stopsAtPoint"] = plan.StopsAtPoint,
            ["targetSourceId"] = evaluation.Target.Id,
            ["targetDatabase"] = evaluation.TargetDatabase,
            ["mode"] = JsonNamingPolicy.KebabCaseLower.ConvertName(evaluation.Mode.ToString()),
            ["drill"] = evaluation.Drill,
            ["check"] = evaluation.Check,
            ["leaveRestoring"] = evaluation.LeaveRestoring,
            ["placement"] = JsonNamingPolicy.KebabCaseLower.ConvertName(evaluation.Placement.ToString()),
            ["dataFolder"] = evaluation.Placement == RestoreFilePlacement.Chosen ? evaluation.DataFolder : null,
            ["logFolder"] = evaluation.Placement == RestoreFilePlacement.Chosen ? evaluation.LogFolder : null,
            ["steps"] = plan.Steps.Count,
            ["artifacts"] = new JsonArray([.. plan.Steps.Select(s => JsonValue.Create(s.Artifact.ArtifactId))]),
            ["acknowledged"] = new JsonArray([.. (request.Acknowledged ?? []).Order(StringComparer.Ordinal).Select(a => JsonValue.Create(a))]),
        };
    }

    private static async Task<object?> RunAsync(
        OperationContext context,
        RestoreEvaluation evaluation,
        IChainRestoreRunner runner,
        IRestoreRunStore runs,
        IAuditLog auditLog,
        INotifier? notifier,
        AuditActor actor,
        string? address,
        TimeProvider time)
    {
        var progress = new SyncProgress<RestoreRunProgress>(p => context.Emit(
            OperationEventTypes.Progress,
            new RestoreRunProgressDto(p.Phase, p.Step, p.Steps, p.Completed, p.Total, p.Percent, p.TargetId)));
        var execution = await ExecuteAsync(evaluation, runner, runs, auditLog, notifier, actor, address, time, context.Operation.Id, progress, context.Token).ConfigureAwait(false);
        if (execution.Cancelled)
        {
            context.EndAs(OperationState.Cancelled, RestoreFailures.Cancelled);
            return execution.Result;
        }

        if (execution.Outcome == RestoreRunOutcomes.Failed)
        {
            throw new OperationFailedException(execution.ErrorCode ?? RestoreApiCodes.NotPossible, execution.Result);
        }

        if (execution.Outcome == RestoreRunOutcomes.CompletedWithErrors)
        {
            context.EndAs(OperationState.CompletedWithErrors, execution.ErrorCode);
        }

        return execution.Result;
    }

    internal static async Task<RestoreExecution> ExecuteAsync(
        RestoreEvaluation evaluation,
        IChainRestoreRunner runner,
        IRestoreRunStore runs,
        IAuditLog auditLog,
        INotifier? notifier,
        AuditActor actor,
        string? address,
        TimeProvider time,
        string? operationId,
        IProgress<RestoreRunProgress>? progress,
        CancellationToken cancellationToken)
    {
        var plan = evaluation.Planning.Plan!;
        var subject = evaluation.Subject;
        var record = await runs.StartAsync(
                new RestoreRunRecord
                {
                    OperationId = operationId,
                    SourceId = subject.Source.Id,
                    SourceName = subject.Source.DisplayName,
                    EngineId = subject.Engine.Id,
                    Database = subject.Database,
                    TargetSourceId = evaluation.Target.Id,
                    TargetSourceName = evaluation.Target.DisplayName,
                    TargetDatabase = evaluation.TargetDatabase,
                    Mode = Name(evaluation.Mode),
                    PointKind = Name(evaluation.Point.Kind),
                    RequestedPointUtc = evaluation.Point.Utc,
                    RestoredPointUtc = plan.PointUtc,
                    StopsAtPoint = plan.StopsAtPoint,
                    Drill = evaluation.Drill,
                    CheckRequested = evaluation.Check,
                    LeaveRestoring = evaluation.LeaveRestoring,
                    Placement = Name(evaluation.Placement),
                    Steps =
                    [
                        .. plan.Steps.Select(s => new RestoreRunStep(
                            s.Artifact.ArtifactId,
                            ArtifactNames.KindName(s.Kind),
                            s.TargetId,
                            s.Artifact.StartedUtc,
                            s.Artifact.FinishedUtc,
                            evaluation.Planning.StepDownloadBytes.GetValueOrDefault(s.Artifact.ArtifactId))),
                    ],
                    DownloadBytes = evaluation.Planning.DownloadBytes,
                    PlaintextBytes = plan.PlaintextBytes,
                    DatabaseBytes = evaluation.DatabaseBytes,
                    StartedBy = actor.Name,
                    StartedUtc = time.GetUtcNow(),
                },
                CancellationToken.None)
            .ConfigureAwait(false);
        var request = new RestoreRunRequest
        {
            Target = evaluation.Target,
            Plan = plan,
            Database = evaluation.TargetDatabase,
            SourceDatabase = evaluation.Subject.Database,
            Mode = evaluation.Mode,
            LeaveRestoring = evaluation.LeaveRestoring,
            Check = evaluation.Check,
            Drill = evaluation.Drill,
            Placement = evaluation.Placement,
            DataFolder = evaluation.DataFolder,
            LogFolder = evaluation.LogFolder,
            WorkFolder = ChainRestoreRunner.RunFolderPrefix + record.Id.ToString(CultureInfo.InvariantCulture),
        };
        RestoreRunResult result;
        try
        {
            result = await runner.RunAsync(request, progress, cancellationToken).ConfigureAwait(false);
        }
        catch (RestoreRunException ex)
        {
            var outcome = ex.Cancelled ? RestoreRunOutcomes.Cancelled : RestoreRunOutcomes.Failed;
            await FinishAsync(runs, auditLog, notifier, actor, address, record, new RestoreRunFinish
            {
                Outcome = outcome,
                FailedPhase = ex.Cancelled ? null : Name(ex.Phase),
                FailedStep = ex.Cancelled ? null : ex.Step,
                ErrorCode = ex.Failure,
                ErrorDetail = ex.InnerException?.Message,
                Condition = Name(ex.Condition),
                StagingRemoved = ex.StagingRemoved,
                FinishedUtc = time.GetUtcNow(),
                DownloadMs = Ms(ex.Timings.Download),
                RestoreMs = Ms(ex.Timings.Restore),
                CheckMs = Ms(ex.Timings.Check),
            }).ConfigureAwait(false);
            var failed = Result(record, evaluation, outcome, ex.Condition, null, ex.Cancelled ? null : ex.Phase, ex.Cancelled ? null : ex.Step, ex.Failure, ex.StagingRemoved);
            return new RestoreExecution(record, outcome, ex.Failure, ex.Cancelled, failed);
        }
        catch (Exception ex) when (ex is RestoreException or EngineOperationException or UnknownEngineException)
        {
            var code = DomainErrors.CodeOf(ex);
            await FinishAsync(runs, auditLog, notifier, actor, address, record, new RestoreRunFinish
            {
                Outcome = RestoreRunOutcomes.Failed,
                ErrorCode = code,
                ErrorDetail = ex.Message,
                Condition = Name(RestoreTargetCondition.Unchanged),
                StagingRemoved = true,
                FinishedUtc = time.GetUtcNow(),
            }).ConfigureAwait(false);
            return new RestoreExecution(record, RestoreRunOutcomes.Failed, code, false, Result(record, evaluation, RestoreRunOutcomes.Failed, RestoreTargetCondition.Unchanged, null, null, null, code, true));
        }

        var checkNotRun = result.CheckResult?.NotRunCode;
        var checkFailed = result.CheckResult is { Passed: false, NotRunCode: null };
        var dropFailed = result.Condition == RestoreTargetCondition.DrillLeft;
        var finalOutcome = checkFailed && evaluation.Drill ? RestoreRunOutcomes.Failed
            : checkFailed || dropFailed || checkNotRun is not null ? RestoreRunOutcomes.CompletedWithErrors
            : RestoreRunOutcomes.Succeeded;
        var error = checkFailed ? RestoreCodes.CheckFailed : dropFailed ? RestoreCodes.DrillDropFailed : checkNotRun;
        await FinishAsync(runs, auditLog, notifier, actor, address, record, new RestoreRunFinish
        {
            Outcome = finalOutcome,
            ErrorCode = error,
            ErrorDetail = result.CheckResult?.Detail,
            Condition = Name(result.Condition),
            CheckOutcome = CheckOutcome(result.CheckResult),
            CheckErrors = checkNotRun is null ? result.CheckResult?.Errors : null,
            StagingRemoved = result.StagingRemoved,
            DownloadBytes = result.DownloadBytes,
            FinishedUtc = time.GetUtcNow(),
            DownloadMs = Ms(result.Timings.Download),
            RestoreMs = Ms(result.Timings.Restore),
            CheckMs = result.CheckResult is null || checkNotRun is not null ? null : Ms(result.Timings.Check),
        }).ConfigureAwait(false);
        var dto = Result(record, evaluation, finalOutcome, result.Condition, result.CheckResult, null, null, error, result.StagingRemoved);
        return new RestoreExecution(record, finalOutcome, error, false, dto);
    }

    private static string? CheckOutcome(ConsistencyCheckResult? check)
        => check is null ? null : check.NotRunCode is not null ? "not-run" : check.Passed ? "passed" : "failed";

    private static async Task FinishAsync(
        IRestoreRunStore runs,
        IAuditLog auditLog,
        INotifier? notifier,
        AuditActor actor,
        string? address,
        RestoreRunRecord record,
        RestoreRunFinish finish)
    {
        await runs.FinishAsync(record.Id, finish, CancellationToken.None).ConfigureAwait(false);
        if (RestoreEvent(record, finish) is { } notification)
        {
            notifier?.Publish(notification);
        }

        await auditLog.AppendAsync(
                new AuditEntry
                {
                    Action = "restore.finished",
                    Actor = actor,
                    Outcome = finish.Outcome == RestoreRunOutcomes.Succeeded ? AuditOutcome.Success : AuditOutcome.Failure,
                    TargetType = TargetType,
                    TargetId = record.Id.ToString(CultureInfo.InvariantCulture),
                    SourceAddress = address,
                    Detail = new JsonObject
                    {
                        ["operationId"] = record.OperationId,
                        ["sourceId"] = record.SourceId,
                        ["database"] = record.Database,
                        ["targetSourceId"] = record.TargetSourceId,
                        ["targetDatabase"] = record.TargetDatabase,
                        ["mode"] = record.Mode,
                        ["drill"] = record.Drill,
                        ["pointUtc"] = record.RestoredPointUtc?.ToString("O", CultureInfo.InvariantCulture),
                        ["outcome"] = finish.Outcome,
                        ["condition"] = finish.Condition,
                        ["error"] = finish.ErrorCode,
                        ["failedPhase"] = finish.FailedPhase,
                        ["failedStep"] = finish.FailedStep,
                        ["check"] = finish.CheckOutcome,
                    },
                },
                CancellationToken.None)
            .ConfigureAwait(false);
    }

    private static NotificationEvent? RestoreEvent(RestoreRunRecord record, RestoreRunFinish finish)
    {
        var kind = finish.Outcome switch
        {
            RestoreRunOutcomes.Succeeded => NotificationEventKinds.RestoreSucceeded,
            RestoreRunOutcomes.CompletedWithErrors => NotificationEventKinds.RestorePartial,
            RestoreRunOutcomes.Failed => NotificationEventKinds.RestoreFailed,
            _ => null,
        };
        if (kind is null)
        {
            return null;
        }

        var sameSource = string.Equals(record.TargetSourceId, record.SourceId, StringComparison.Ordinal);
        return new NotificationEvent(kind, BackupRunEvents.SeverityOf(kind), finish.FinishedUtc)
        {
            SourceId = record.SourceId,
            SourceName = record.SourceName,
            EngineId = record.EngineId,
            Database = record.Database,
            DestinationDatabase = record.TargetDatabase,
            DestinationSource = sameSource ? null : record.TargetSourceName,
            StartedBy = record.StartedBy,
            StartedUtc = record.StartedUtc,
            Duration = finish.FinishedUtc - record.StartedUtc,
            FailureCode = finish.ErrorCode,
        };
    }

    private static RestoreRunResultDto Result(
        RestoreRunRecord record,
        RestoreEvaluation evaluation,
        string outcome,
        RestoreTargetCondition condition,
        ConsistencyCheckResult? check,
        RestoreRunPhase? phase,
        int? step,
        string? error,
        bool stagingRemoved)
        => new(
            record.Id,
            outcome,
            condition,
            evaluation.Subject.Database,
            evaluation.Target.Id,
            evaluation.TargetDatabase,
            evaluation.Planning.Plan?.PointUtc,
            evaluation.Drill,
            CheckOutcome(check),
            check is { NotRunCode: null } ? check.Errors : null,
            phase,
            step,
            error,
            stagingRemoved)
        {
            ServerRead = evaluation.Checks.Any(c => c.Code == RestoreCheckCodes.Download && c.Variant == RestoreCheckVariants.ServerReads),
        };

    private static async Task<IResult> ListAsync(HttpContext context, string id, int? offset, int? limit, IServerProfileRepository profiles, IRestoreRunStore runs)
    {
        var (o, l) = EndpointSupport.Paging(offset, limit);
        _ = await SourceEndpoints.RequireAsync(profiles, id, context.RequestAborted).ConfigureAwait(false);
        var page = await runs.ListForSourceAsync(id, o, l, context.RequestAborted).ConfigureAwait(false);
        return TypedResults.Ok(new PageDto<RestoreRunDto>([.. page.Items.Select(ToDto)], page.Offset, page.Limit, page.TotalCount));
    }

    internal static RestoreRunDto ToDto(RestoreRunRecord record) => new(
        record.Id,
        record.OperationId,
        record.SourceId,
        record.SourceName,
        record.Database,
        record.TargetSourceId,
        record.TargetSourceName,
        record.TargetDatabase,
        Parse<RestoreMode>(record.Mode) ?? RestoreMode.NewDatabase,
        Parse<RestorePointKind>(record.PointKind) ?? RestorePointKind.Latest,
        record.RestoredPointUtc,
        record.StopsAtPoint,
        record.Drill,
        record.CheckRequested,
        record.LeaveRestoring,
        record.Outcome,
        Parse<RestoreTargetCondition>(record.Condition),
        record.CheckOutcome,
        record.CheckErrors,
        Parse<RestoreRunPhase>(record.FailedPhase),
        record.FailedStep,
        record.ErrorCode is null ? null : Reason(record.ErrorCode, record.EngineId),
        record.ErrorDetail is null ? null : Logging.LogRedactor.Redact(record.ErrorDetail),
        record.Steps.Count,
        record.DownloadBytes,
        record.StartedBy,
        record.StartedUtc,
        record.FinishedUtc);

    public static RestoreEvaluationDto ToDto(RestoreEvaluation evaluation)
    {
        ArgumentNullException.ThrowIfNull(evaluation);
        var engineId = evaluation.Subject.Engine.Id;
        var planning = evaluation.Planning;
        var names = evaluation.TargetNames;
        string NameOf(string target) => names.GetValueOrDefault(target) ?? target;
        RestorePlanViewDto? plan = null;
        if (planning.Plan is { } resolved)
        {
            var steps = resolved.Steps.Select((s, i) => new RestorePlanStepDto(
                i + 1,
                s.Artifact.ArtifactId,
                s.Kind,
                s.Artifact.StartedUtc,
                s.Artifact.FinishedUtc,
                s.Artifact.PlaintextSize,
                planning.StepDownloadBytes.GetValueOrDefault(s.Artifact.ArtifactId),
                s.TargetId,
                NameOf(s.TargetId),
                s.Artifact.KeyId,
                s.Artifact.Encrypted,
                evaluation.Proven.TryGetValue(s.Artifact.ArtifactId, out var proven)
                    ? new RestoreIntegrityDto(proven.Drill ? "drill" : "restore", proven.AtUtc)
                    : new RestoreIntegrityDto("checksum", null))).ToList();
            plan = new RestorePlanViewDto(resolved.PointUtc, resolved.StopsAtPoint, planning.DownloadBytes, planning.Files, resolved.PlaintextBytes, steps);
        }

        RestoreFallbackDto? fallback = null;
        if (planning.Fallback is { } f)
        {
            var rates = evaluation.Rates;
            double? seconds = f.ExtraBytes <= 0 ? 0
                : rates.RestoreBytesPerSecond is > 0 && rates.DownloadBytesPerSecond is > 0
                    ? (f.ExtraBytes / rates.DownloadBytesPerSecond.Value) + (f.ExtraBytes / rates.RestoreBytesPerSecond.Value)
                    : null;
            fallback = new RestoreFallbackDto(Reason(f.Reason, engineId), f.NaturalBaseUtc, f.UsedBaseUtc, f.ExtraDifferentials, f.ExtraLogs, f.ExtraBytes, seconds);
        }

        var problem = planning.Plan is null && planning.Problem is { } code ? Reason(code, engineId) : null;
        return new RestoreEvaluationDto(
            evaluation.Subject.Source.Id,
            evaluation.Subject.Database,
            plan,
            problem,
            fallback,
            [.. planning.ReadOptions.Select(o => new RestoreReadOptionDto(o.TargetId, NameOf(o.TargetId), o.Cost, o.DownloadBytes, o.Files, o.Complete))],
            planning.CheapestTarget,
            planning.Earliest,
            planning.Latest,
            planning.PointInTimeAllowed,
            planning.PointInTimeReason is { } pitReason ? Reason(pitReason, engineId)
                : evaluation.Subject.Engine.Capabilities.Restore?.ReasonFor(RestoreOption.PointInTime) is { } engineReason ? Reason(engineReason, engineId) : null,
            evaluation.Target.Id,
            evaluation.Target.DisplayName,
            evaluation.TargetDatabase,
            evaluation.Mode,
            evaluation.DataFolder,
            evaluation.LogFolder,
            [.. evaluation.FieldErrors.Select(e => new RestoreFieldErrorDto(e.Field, e.Code, DiagnosticText.Message(e.Code, engineId)))],
            [.. evaluation.Checks.Select(c => ToDto(c, engineId, NameOf))],
            evaluation.AcknowledgementsNeeded,
            evaluation.Mode == RestoreMode.Replace ? evaluation.TargetDatabase : null,
            evaluation.CanStart);
    }

    private static RestoreCheckDto ToDto(RestoreCheck check, string engineId, Func<string, string> nameOf) => new(check.Code, check.Status, check.Variant)
    {
        NeededBytes = check.NeededBytes,
        FreeBytes = check.FreeBytes,
        Path = check.Path,
        Files = check.Files,
        Downloads = check.Downloads.Count == 0 ? null : [.. check.Downloads.Select(d => new RestoreDownloadDto(d.TargetId, nameOf(d.TargetId), d.Bytes, d.Files))],
        PointUtc = check.PointUtc,
        Database = check.Database,
        Server = check.Server,
        Login = check.Login,
        Reason = check.ReasonCode is null ? null : Reason(check.ReasonCode, engineId),
        Detail = check.Detail is null ? null : Logging.LogRedactor.Redact(check.Detail),
        Keys = check.Keys.Count == 0 ? null : [.. check.Keys.Select(k => new RestoreKeyDto(k.KeyId, k.Available))],
        Sessions = check.Sessions,
        Seconds = check.Seconds,
        DownloadSeconds = check.DownloadSeconds,
        RestoreSeconds = check.RestoreSeconds,
        CheckSeconds = check.CheckSeconds,
        Basis = check.Basis is { } basis ? new RestoreRateBasisDto(basis.Drill, basis.Database, basis.FinishedUtc) : null,
        Blocks = check.Blocks,
        NeedsAcknowledgement = check.NeedsAcknowledgement,
    };

    private static string Name<TEnum>(TEnum value)
        where TEnum : struct, Enum
        => JsonNamingPolicy.KebabCaseLower.ConvertName(value.ToString());

    private static TEnum? Parse<TEnum>(string? value)
        where TEnum : struct, Enum
        => value is null ? null : Enum.GetValues<TEnum>().Cast<TEnum?>().FirstOrDefault(v => string.Equals(Name(v!.Value), value, StringComparison.Ordinal));

    private static long Ms(TimeSpan span) => (long)span.TotalMilliseconds;
}

internal sealed record RestoreExecution(RestoreRunRecord Record, string Outcome, string? ErrorCode, bool Cancelled, RestoreRunResultDto Result);
