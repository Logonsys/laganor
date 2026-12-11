using System.Text.Json;
using System.Text.Json.Nodes;
using Laganor.Core;
using Laganor.Core.Backup;
using Laganor.Core.Catalog;
using Laganor.Core.Configuration;
using Laganor.Core.Engines;
using Laganor.Core.Restore;
using Laganor.Core.Retention;
using Laganor.Core.Storage;
using Laganor.Engines.MySql;
using Laganor.Engines.PostgreSql;
using Laganor.Persistence.Catalog;
using Laganor.Persistence.Profiles;
using Laganor.Persistence.Targets;
using Laganor.Server.Identity;
using Laganor.Server.Operations;
using Microsoft.Extensions.Options;

namespace Laganor.Server.Api;

public sealed record CopyArtifactRequest(string? FromTargetId);

public sealed record ArtifactCopyResultDto(string ArtifactId, string FromTargetId, string ToTargetId, long Size, DateTimeOffset? RetainUntilUtc);

public sealed record CopyProgressDto(ArtifactCopyPhase Phase, long Completed, long Total, string TargetId);

public sealed record PreparedDownloadDto(string DownloadId, string FileName, long Size, DateTimeOffset ExpiresUtc);

public sealed record ArtifactDependentsDto(string BackupKind, int Count);

public sealed record ArtifactRetentionDto(string TargetId, string? TargetName, RetentionStandingDto Retention);

public sealed record ArtifactContextDto(
    string ArtifactId,
    long? RunId,
    string? JobId,
    string? JobName,
    string? Trigger,
    string? StartedBy,
    string? ParentArtifactId,
    string? ParentBackupKind,
    DateTimeOffset? ParentStartedUtc,
    IReadOnlyList<ArtifactDependentsDto> Dependents,
    IReadOnlyList<ArtifactRetentionDto> Retention);

public static class CatalogEndpoints
{
    public const string ArtifactTarget = "backup-artifact";

    public static void Map(RouteGroupBuilder api)
    {
        ArgumentNullException.ThrowIfNull(api);

        var catalog = api.MapGroup("/catalog");
        catalog.MapGet("/artifacts", ListAsync).RequireAuthorization(Policies.Read).Returns<PageDto<ArtifactDto>>("ListArtifacts");
        catalog.MapGet("/artifacts/{id}", GetAsync).RequireAuthorization(Policies.Read).Returns<ArtifactDto>("GetArtifact");
        catalog.MapGet("/artifacts/{id}/context", ContextAsync).RequireAuthorization(Policies.Read).Returns<ArtifactContextDto>("GetArtifactContext");
        catalog.MapPut("/artifacts/{id}/hold", (HttpContext c, string id, IArtifactHolds h, IBackupCatalog b, TimeProvider t, AuditWriter a) => HoldAsync(c, id, true, h, b, t, a))
            .RequireAuthorization(Policies.Administer).Returns<ArtifactDto>("HoldArtifact");
        catalog.MapDelete("/artifacts/{id}/hold", (HttpContext c, string id, IArtifactHolds h, IBackupCatalog b, TimeProvider t, AuditWriter a) => HoldAsync(c, id, false, h, b, t, a))
            .RequireAuthorization(Policies.Administer).Returns<ArtifactDto>("ReleaseArtifact");
        catalog.MapDelete("/artifacts/{id}", (HttpContext c, string id, IManualDeletion d, AuditWriter a) => DeleteAsync(c, id, null, d, a))
            .RequireAuthorization(Policies.Administer).Returns<DeletionResultDto>("DeleteArtifact");
        catalog.MapDelete("/artifacts/{id}/copies/{targetId}", (HttpContext c, string id, string targetId, IManualDeletion d, AuditWriter a) => DeleteAsync(c, id, targetId, d, a))
            .RequireAuthorization(Policies.Administer).Returns<DeletionResultDto>("DeleteArtifactCopy");
        catalog.MapPost("/artifacts/{id}/download", StartDownloadAsync).RequireAuthorization(Policies.Administer).StartsOperation("PrepareArtifactDownload");
        catalog.MapGet("/downloads/{downloadId}", DownloadAsync).RequireAuthorization(Policies.Administer).WithName("DownloadPreparedArtifact").Produces(StatusCodes.Status200OK, contentType: "application/octet-stream");
        catalog.MapPost("/artifacts/{id}/copies/{targetId}", StartCopyAsync).RequireAuthorization(Policies.Operate).StartsOperation("StartArtifactCopy");
        catalog.MapPost("/artifacts/{id}/copies/{targetId}/verify", StartVerifyAsync).RequireAuthorization(Policies.Operate).StartsOperation("StartCopyVerification");
        catalog.MapPost("/targets/{targetId}/retention", StartRetentionAsync).RequireAuthorization(Policies.Administer).StartsOperation("StartRetention");
        catalog.MapPost("/targets/{targetId}/sweep", StartSweepAsync).RequireAuthorization(Policies.Operate).StartsOperation("StartConsistencySweep");
        catalog.MapPost("/targets/{targetId}/rebuild", StartRebuildAsync).RequireAuthorization(Policies.Administer).StartsOperation("StartCatalogRebuild");

        var restores = api.MapGroup("/restores");
        restores.MapPost("/", StartRestoreAsync).RequireAuthorization(Policies.Operate).StartsOperation("StartRestore");
        restores.MapPost("/globals", StartGlobalsRestoreAsync).RequireAuthorization(Policies.Administer).StartsOperation("StartGlobalsRestore");
    }

    private static async Task<IResult> ListAsync(
        HttpContext context,
        ICatalogReader reader,
        string? sourceId,
        string? unit,
        string? unitKind,
        string? backupKind,
        string? targetId,
        string? state,
        DateTimeOffset? from,
        DateTimeOffset? to,
        string? keyId,
        int? offset,
        int? limit)
    {
        var (o, l) = EndpointSupport.Paging(offset, limit);
        EndpointSupport.RequireRange(from, to);
        var page = await reader.QueryAsync(
                new ArtifactQuery
                {
                    SourceId = sourceId,
                    Unit = unit,
                    UnitKind = unitKind,
                    BackupKind = backupKind,
                    TargetId = targetId,
                    CopyState = EndpointSupport.ParseEnum<CopyState>(state, "state"),
                    FromUtc = from,
                    ToUtc = to,
                    KeyId = keyId,
                    Offset = o,
                    Limit = l,
                },
                context.RequestAborted)
            .ConfigureAwait(false);
        return TypedResults.Ok(ApiPaging.Map(page, a => ArtifactDto.From(a.Artifact, a.Copies, includeMetadata: false)));
    }

    private static async Task<IResult> HoldAsync(HttpContext context, string id, bool hold, IArtifactHolds holds, IBackupCatalog catalog, TimeProvider time, AuditWriter audit)
    {
        var actor = context.User.Actor();
        var artifact = await holds.SetAsync(id, hold ? time.GetUtcNow() : null, actor.Name, context.RequestAborted).ConfigureAwait(false) ?? throw EndpointSupport.NotFound();
        await EndpointSupport.AuditAsync(
                context,
                audit,
                hold ? "catalog.hold-set" : "catalog.hold-released",
                ArtifactTarget,
                id,
                new JsonObject { ["sourceId"] = artifact.SourceId, ["unit"] = artifact.Unit })
            .ConfigureAwait(false);
        var copies = await catalog.GetCopiesAsync(id, context.RequestAborted).ConfigureAwait(false);
        return TypedResults.Ok(ArtifactDto.From(artifact, copies, includeMetadata: true));
    }

    private static async Task<IResult> ContextAsync(
        HttpContext context,
        string id,
        IBackupCatalog catalog,
        IStorageTargetRepository targets,
        Laganor.Persistence.History.IRunHistoryStore history,
        IOptionsMonitor<LaganorOptions> options,
        TimeProvider time)
    {
        var artifact = await catalog.GetArtifactAsync(id, context.RequestAborted).ConfigureAwait(false) ?? throw EndpointSupport.NotFound();
        var copies = await catalog.GetCopiesAsync(id, context.RequestAborted).ConfigureAwait(false);
        var standings = await RetentionStandings.CreateAsync(artifact.SourceId, catalog, targets, options.CurrentValue, time.GetUtcNow(), context.RequestAborted).ConfigureAwait(false);
        var run = await history.FindByArtifactAsync(id, context.RequestAborted).ConfigureAwait(false);
        var unit = standings.Committed
            .Select(e => e.Artifact)
            .Where(a => string.Equals(ArtifactNames.UnitKey(a), ArtifactNames.UnitKey(artifact), StringComparison.OrdinalIgnoreCase))
            .GroupBy(a => a.ArtifactId, StringComparer.Ordinal)
            .Select(g => g.First())
            .ToList();
        var dependents = new List<CatalogArtifact>();
        var frontier = new HashSet<string>(StringComparer.Ordinal) { id };
        while (frontier.Count > 0)
        {
            var next = unit.Where(a => a.ParentArtifactId is { } parent && frontier.Contains(parent) && dependents.TrueForAll(d => d.ArtifactId != a.ArtifactId)).ToList();
            dependents.AddRange(next);
            frontier = [.. next.Select(a => a.ArtifactId)];
        }

        var parent = artifact.ParentArtifactId is { } parentId ? unit.Find(a => a.ArtifactId == parentId) : null;
        return TypedResults.Ok(new ArtifactContextDto(
            id,
            run?.RunId,
            run?.JobId ?? artifact.JobId,
            run?.JobName,
            run?.Trigger,
            run?.StartedBy,
            artifact.ParentArtifactId,
            parent?.BackupKind,
            parent?.StartedUtc,
            [.. dependents.GroupBy(d => d.BackupKind, StringComparer.Ordinal).OrderBy(g => g.Key, StringComparer.Ordinal).Select(g => new ArtifactDependentsDto(g.Key, g.Count()))],
            [.. copies.Where(c => c.State == CopyState.Committed).Select(c => new ArtifactRetentionDto(c.TargetId, standings.TargetName(c.TargetId), standings.Standing(artifact, c)))]));
    }

    private static async Task<IResult> GetAsync(HttpContext context, string id, IBackupCatalog catalog)
    {
        var artifact = await catalog.GetArtifactAsync(id, context.RequestAborted).ConfigureAwait(false) ?? throw EndpointSupport.NotFound();
        var copies = await catalog.GetCopiesAsync(id, context.RequestAborted).ConfigureAwait(false);
        return TypedResults.Ok(ArtifactDto.From(artifact, copies, includeMetadata: true));
    }

    private static async Task<IResult> DeleteAsync(HttpContext context, string id, string? targetId, IManualDeletion deletion, AuditWriter audit)
    {
        var actor = context.User.Actor();
        var result = await deletion.DeleteAsync(id, targetId, new DeletionActor(actor.Id, actor.Name), context.RequestAborted).ConfigureAwait(false);
        var code = result.Outcome switch
        {
            ManualDeletionOutcome.Deleted => null,
            ManualDeletionOutcome.NotFound => ApiCodes.NotFound,
            ManualDeletionOutcome.NewestProtected => ApiCodes.NewestArtifactProtected,
            ManualDeletionOutcome.Immutable => ApiCodes.CopyImmutable,
            ManualDeletionOutcome.Held => ApiCodes.ArtifactHeld,
            _ => ApiCodes.CopyDeleteFailed,
        };
        if (code is not null && result.Outcome != ManualDeletionOutcome.NotFound)
        {
            await EndpointSupport.AuditAsync(
                    context,
                    audit,
                    "catalog.delete-refused",
                    ArtifactTarget,
                    id,
                    new JsonObject { ["targetId"] = targetId, ["error"] = code, ["deleted"] = result.DeletedTargets.Count },
                    Laganor.Persistence.Audit.AuditOutcome.Failure)
                .ConfigureAwait(false);
        }

        return code switch
        {
            null => TypedResults.Ok(new DeletionResultDto(id, result.DeletedTargets)),
            ApiCodes.NotFound => throw EndpointSupport.NotFound(),
            ApiCodes.CopyImmutable => throw new ApiException(StatusCodes.Status409Conflict, code) { RetainUntilUtc = result.RetainUntilUtc },
            ApiCodes.CopyDeleteFailed => throw new ApiException(StatusCodes.Status502BadGateway, code)
            {
                Diagnostics = result.ErrorCode is { } error ? [DiagnosticDto.Of(error)] : null,
            },
            _ => throw new ApiException(StatusCodes.Status409Conflict, code),
        };
    }

    private static async Task<(CatalogArtifact Artifact, ServerProfile Source)> ResolveArtifactAsync(
        string id,
        IBackupCatalog catalog,
        IServerProfileRepository profiles,
        CancellationToken cancellationToken)
    {
        var artifact = await catalog.GetArtifactAsync(id, cancellationToken).ConfigureAwait(false) ?? throw EndpointSupport.NotFound();
        var stored = await profiles.GetAsync(artifact.SourceId, cancellationToken).ConfigureAwait(false);
        var source = stored?.Profile ?? new ServerProfile { Id = artifact.SourceId, Name = artifact.SourceId, Engine = artifact.EngineId };
        return (artifact, source);
    }

    private static async Task<IResult> StartDownloadAsync(
        HttpContext context,
        string id,
        IBackupCatalog catalog,
        IServerProfileRepository profiles,
        IRestoreService restore,
        OperationManager operations,
        PreparedDownloads downloads,
        AuditWriter audit)
    {
        var (artifact, source) = await ResolveArtifactAsync(id, catalog, profiles, context.RequestAborted).ConfigureAwait(false);
        var copies = await catalog.GetCopiesAsync(id, context.RequestAborted).ConfigureAwait(false);
        if (!copies.Any(c => c.State == CopyState.Committed) || artifact.Parts is not [var part])
        {
            throw new ApiException(StatusCodes.Status409Conflict, ApiCodes.ArtifactNotRestorable);
        }

        var actor = context.User.Actor();
        var operation = operations.Start(
            OperationKind.Download,
            new OperationScope(SourceId: artifact.SourceId, ArtifactId: id),
            actor,
            ArtifactKey(id),
            ApiCodes.OperationConflict,
            async ctx =>
            {
                var path = downloads.NewPath();
                try
                {
                    await restore.RestoreAsync(
                            new RestoreRequest { SourceServer = source, ArtifactId = id, Verify = false, OutputPath = path, KeepCompressed = true },
                            Progress(ctx),
                            ctx.Token)
                        .ConfigureAwait(false);
                }
                catch (RestoreException ex)
                {
                    PreparedDownloads.Delete(path);
                    throw new OperationFailedException(ex.Failure, (object?)null);
                }
                catch (OperationCanceledException)
                {
                    PreparedDownloads.Delete(path);
                    throw;
                }

                var prepared = downloads.Add(path, id, Path.GetFileName(part.Name), actor.Id);
                return new PreparedDownloadDto(prepared.Id, prepared.FileName, prepared.Size, prepared.ExpiresUtc);
            });
        await EndpointSupport.AuditAsync(context, audit, "catalog.download-prepared", ArtifactTarget, id, new JsonObject { ["operationId"] = operation.Id })
            .ConfigureAwait(false);
        return EndpointSupport.Accepted(operation);
    }

    private static async Task<IResult> DownloadAsync(HttpContext context, string downloadId, PreparedDownloads downloads, AuditWriter audit)
    {
        var prepared = downloads.Take(downloadId, context.User.Actor().Id) ?? throw EndpointSupport.NotFound();
        await EndpointSupport.AuditAsync(context, audit, "catalog.artifact-downloaded", ArtifactTarget, prepared.ArtifactId, new JsonObject { ["size"] = prepared.Size })
            .ConfigureAwait(false);
        var stream = new FileStream(prepared.Path, FileMode.Open, FileAccess.Read, FileShare.None, 1 << 16, FileOptions.DeleteOnClose | FileOptions.Asynchronous | FileOptions.SequentialScan);
        context.Response.Headers.CacheControl = "no-store";
        return TypedResults.File(stream, "application/octet-stream", prepared.FileName);
    }

    private static async Task<IResult> StartCopyAsync(
        HttpContext context,
        string id,
        string targetId,
        CopyArtifactRequest? request,
        IBackupCatalog catalog,
        IServerProfileRepository profiles,
        IStorageTargetStore targets,
        IArtifactCopier copier,
        OperationManager operations,
        AuditWriter audit)
    {
        var (artifact, _) = await ResolveArtifactAsync(id, catalog, profiles, context.RequestAborted).ConfigureAwait(false);
        var target = await targets.GetAsync(targetId, context.RequestAborted).ConfigureAwait(false) ?? throw EndpointSupport.NotFound();
        var copies = await catalog.GetCopiesAsync(id, context.RequestAborted).ConfigureAwait(false);
        var from = string.IsNullOrWhiteSpace(request?.FromTargetId) ? null : request.FromTargetId;
        if (from is not null && !copies.Any(c => string.Equals(c.TargetId, from, StringComparison.Ordinal) && c.State == CopyState.Committed))
        {
            throw new ApiException(StatusCodes.Status400BadRequest, ApiCodes.ValidationFailed, [("fromTargetId", RestoreFailures.NoCopyAvailable)]);
        }

        var conflict = CopyConflictOf(artifact, copies, target, from);
        if (conflict is not null)
        {
            throw new ApiException(StatusCodes.Status409Conflict, conflict);
        }

        var operation = operations.Start(
            OperationKind.Copy,
            new OperationScope(SourceId: artifact.SourceId, TargetId: targetId, ArtifactId: id),
            context.User.Actor(),
            ArtifactKey(id),
            ApiCodes.OperationConflict,
            async ctx =>
            {
                try
                {
                    var result = await copier.CopyAsync(
                            new ArtifactCopyRequest { ArtifactId = id, ToTargetId = targetId, FromTargetId = from },
                            new SyncProgress<ArtifactCopyProgress>(p =>
                                ctx.Emit(OperationEventTypes.Progress, new CopyProgressDto(p.Phase, p.Bytes, p.Total, targetId))),
                            ctx.Token)
                        .ConfigureAwait(false);
                    return new ArtifactCopyResultDto(result.ArtifactId, result.FromTargetId, result.ToTargetId, result.CiphertextSize, result.RetainUntilUtc);
                }
                catch (ArtifactCopyException ex)
                {
                    throw new OperationFailedException(ex.Code, (object?)null);
                }
            });
        await EndpointSupport.AuditAsync(context, audit, "catalog.copy-started", ArtifactTarget, id, new JsonObject { ["targetId"] = targetId, ["operationId"] = operation.Id })
            .ConfigureAwait(false);
        return EndpointSupport.Accepted(operation);
    }

    private static string? CopyConflictOf(CatalogArtifact artifact, IReadOnlyList<CatalogCopy> copies, StorageTarget target, string? from)
    {
        if (string.Equals(from, target.Id, StringComparison.Ordinal))
        {
            return CopyFailures.SameTarget;
        }

        var there = copies.FirstOrDefault(c => string.Equals(c.TargetId, target.Id, StringComparison.Ordinal));
        if (there is { State: CopyState.Committed })
        {
            return CopyFailures.AlreadyThere;
        }

        if (there is { State: CopyState.Uploading })
        {
            return CopyFailures.InProgress;
        }

        if (!target.Enabled)
        {
            return StorageErrorCodes.TargetDisabled;
        }

        if (artifact.Parts.Count != 1)
        {
            return ApiCodes.ArtifactNotRestorable;
        }

        return copies.Any(c => c.State == CopyState.Committed) ? null : RestoreFailures.NoCopyAvailable;
    }

    private static async Task<IResult> StartVerifyAsync(
        HttpContext context,
        string id,
        string targetId,
        IBackupCatalog catalog,
        IServerProfileRepository profiles,
        IRestoreService restore,
        OperationManager operations,
        AuditWriter audit,
        TimeProvider time)
    {
        var (artifact, source) = await ResolveArtifactAsync(id, catalog, profiles, context.RequestAborted).ConfigureAwait(false);
        var copies = await catalog.GetCopiesAsync(id, context.RequestAborted).ConfigureAwait(false);
        if (!copies.Any(c => string.Equals(c.TargetId, targetId, StringComparison.Ordinal) && c.State == CopyState.Committed))
        {
            throw EndpointSupport.NotFound();
        }

        var operation = operations.Start(
            OperationKind.Verify,
            new OperationScope(SourceId: artifact.SourceId, TargetId: targetId, ArtifactId: id),
            context.User.Actor(),
            ArtifactKey(id),
            ApiCodes.OperationConflict,
            async ctx =>
            {
                RestoreResult result;
                try
                {
                    result = await restore.RestoreAsync(
                            new RestoreRequest { SourceServer = source, ArtifactId = id, PreferredTargetId = targetId, Verify = true },
                            Progress(ctx),
                            ctx.Token)
                        .ConfigureAwait(false);
                }
                catch (RestoreException ex)
                {
                    var failure = ex.Attempts.FirstOrDefault(a => a.TargetId == targetId)?.FailureCode ?? ex.Failure;
                    throw new OperationFailedException(ex.Failure, new VerifyResultDto(false, targetId, null, VerificationOutcome.NotRequested, failure));
                }

                TryDelete(result.BackupPath);
                var used = string.Equals(result.UsedTargetId, targetId, StringComparison.Ordinal);
                var passed = used && result.Verification != VerificationOutcome.Failed;
                var dto = new VerifyResultDto(
                    passed,
                    targetId,
                    result.UsedTargetId,
                    result.Verification,
                    used ? (passed ? null : RestoreFailures.VerificationFailed) : result.Attempts.FirstOrDefault(a => a.TargetId == targetId)?.FailureCode);
                if (!passed)
                {
                    throw new OperationFailedException(dto.FailureCode ?? RestoreFailures.VerificationFailed, dto);
                }

                var current = (await catalog.GetCopiesAsync(id, ctx.Token).ConfigureAwait(false))
                    .FirstOrDefault(c => string.Equals(c.TargetId, targetId, StringComparison.Ordinal) && c.State == CopyState.Committed);
                if (current is not null)
                {
                    await catalog.UpsertCopyAsync(current with { VerifiedUtc = time.GetUtcNow() }, ctx.Token).ConfigureAwait(false);
                }

                return dto;
            });
        await EndpointSupport.AuditAsync(context, audit, "catalog.verify-started", ArtifactTarget, id, new JsonObject { ["targetId"] = targetId, ["operationId"] = operation.Id })
            .ConfigureAwait(false);
        return EndpointSupport.Accepted(operation);
    }

    private static async Task<IResult> StartRetentionAsync(
        HttpContext context,
        string targetId,
        IStorageTargetRepository targets,
        IServerProfileRepository profiles,
        IRetentionService retention,
        OperationManager operations,
        AuditWriter audit)
    {
        _ = await StorageTargetEndpoints.RequireAsync(targets, targetId, context.RequestAborted).ConfigureAwait(false);
        var operation = operations.Start(
            OperationKind.Retention,
            new OperationScope(TargetId: targetId),
            context.User.Actor(),
            MaintenanceKey(targetId),
            ApiCodes.OperationConflict,
            async ctx =>
            {
                var sources = await profiles.ListAsync(ctx.Token).ConfigureAwait(false);
                var total = RetentionReport.Empty;
                foreach (var source in sources)
                {
                    var report = await retention.ApplyToTargetAsync(source.Profile, targetId, ctx.Token).ConfigureAwait(false);
                    total = new RetentionReport(
                        total.Deleted + report.Deleted,
                        total.ImmutableRefused + report.ImmutableRefused,
                        total.Protected + report.Protected,
                        total.Failed + report.Failed);
                    ctx.Emit(OperationEventTypes.Progress, new { sourceId = source.Profile.Id, deleted = report.Deleted });
                }

                return new RetentionResultDto(sources.Count, total.Deleted, total.ImmutableRefused, total.Protected, total.Failed);
            });
        await EndpointSupport.AuditAsync(context, audit, "catalog.retention-started", StorageTargetEndpoints.TargetType, targetId, new JsonObject { ["operationId"] = operation.Id })
            .ConfigureAwait(false);
        return EndpointSupport.Accepted(operation);
    }

    private static async Task<IResult> StartSweepAsync(
        HttpContext context,
        string targetId,
        SweepRequest? body,
        IStorageTargetRepository targets,
        ICatalogMaintenance maintenance,
        OperationManager operations,
        AuditWriter audit)
    {
        _ = await StorageTargetEndpoints.RequireAsync(targets, targetId, context.RequestAborted).ConfigureAwait(false);
        var deleteOrphans = body?.DeleteOrphans ?? false;
        if (deleteOrphans && context.User.Role() is not Laganor.Core.Identity.UserRole.Administrator)
        {
            throw new ApiException(StatusCodes.Status403Forbidden, ApiCodes.Forbidden);
        }

        if (body?.GracePeriodHours is < 0 or > 24 * 365)
        {
            throw ApiException.Validation("gracePeriodHours", Laganor.Persistence.ValidationCodes.OutOfRange);
        }

        var options = new CatalogSweepOptions
        {
            DeleteOrphans = deleteOrphans,
            GracePeriod = body?.GracePeriodHours is { } hours ? TimeSpan.FromHours(hours) : CatalogSweepOptions.DefaultGracePeriod,
            ActorName = context.User.Actor().Name,
        };
        var operation = operations.Start(
            OperationKind.Sweep,
            new OperationScope(TargetId: targetId),
            context.User.Actor(),
            MaintenanceKey(targetId),
            ApiCodes.OperationConflict,
            async ctx =>
            {
                var report = await maintenance.SweepAsync(targetId, options, ctx.Token).ConfigureAwait(false);
                return new SweepResultDto(report.TargetId, report.MissingCopies.Count, report.OrphanObjects.Count, report.OrphansDeleted);
            });
        await EndpointSupport.AuditAsync(
                context,
                audit,
                "catalog.sweep-started",
                StorageTargetEndpoints.TargetType,
                targetId,
                new JsonObject { ["operationId"] = operation.Id, ["deleteOrphans"] = deleteOrphans })
            .ConfigureAwait(false);
        return EndpointSupport.Accepted(operation);
    }

    private static async Task<IResult> StartRebuildAsync(
        HttpContext context,
        string targetId,
        IStorageTargetRepository targets,
        ICatalogMaintenance maintenance,
        OperationManager operations,
        AuditWriter audit)
    {
        _ = await StorageTargetEndpoints.RequireAsync(targets, targetId, context.RequestAborted).ConfigureAwait(false);
        var actor = context.User.Actor().Name;
        var operation = operations.Start(
            OperationKind.Rebuild,
            new OperationScope(TargetId: targetId),
            context.User.Actor(),
            MaintenanceKey(targetId),
            ApiCodes.OperationConflict,
            async ctx =>
            {
                var report = await maintenance.RebuildAsync(targetId, actor, ctx.Token).ConfigureAwait(false);
                return new RebuildResultDto(
                    report.TargetId,
                    report.ObjectsListed,
                    report.ManifestsRead,
                    report.ArtifactsRecorded,
                    report.CopiesCommitted,
                    report.CopiesMissingData,
                    report.Problems.Count);
            });
        await EndpointSupport.AuditAsync(context, audit, "catalog.rebuild-started", StorageTargetEndpoints.TargetType, targetId, new JsonObject { ["operationId"] = operation.Id })
            .ConfigureAwait(false);
        return EndpointSupport.Accepted(operation);
    }

    private static async Task<IResult> StartRestoreAsync(
        HttpContext context,
        RestoreRequestBody? body,
        IBackupCatalog catalog,
        IServerProfileRepository profiles,
        IDatabaseEngineRegistry engines,
        IRestoreService restore,
        OperationManager operations,
        AuditWriter audit)
    {
        var request = EndpointSupport.Require(body);
        var errors = new List<(string, string)>();
        if (string.IsNullOrWhiteSpace(request.ArtifactId))
        {
            errors.Add(("artifactId", Laganor.Persistence.ValidationCodes.Required));
        }

        if (string.IsNullOrWhiteSpace(request.SourceId))
        {
            errors.Add(("sourceId", Laganor.Persistence.ValidationCodes.Required));
        }

        if (string.IsNullOrWhiteSpace(request.NewDatabaseName))
        {
            errors.Add(("newDatabaseName", Laganor.Persistence.ValidationCodes.Required));
        }

        if (errors.Count > 0)
        {
            throw new ApiException(StatusCodes.Status400BadRequest, ApiCodes.ValidationFailed, errors);
        }

        var (artifact, source) = await ResolveArtifactAsync(request.ArtifactId!, catalog, profiles, context.RequestAborted).ConfigureAwait(false);
        var destination = (await profiles.GetAsync(request.SourceId!, context.RequestAborted).ConfigureAwait(false)
            ?? throw ApiException.Validation("sourceId", Laganor.Persistence.ValidationCodes.InvalidFormat)).Profile.Clone();
        if (artifact.UnitKind != ArtifactNames.DatabaseUnit || !string.Equals(destination.Engine, artifact.EngineId, StringComparison.Ordinal))
        {
            throw new ApiException(StatusCodes.Status409Conflict, ApiCodes.ArtifactNotRestorable);
        }

        if (request.Options is { Count: > 0 } restoreOptions)
        {
            var engine = engines.Resolve(destination);
            var optionErrors = EngineSettingRules.Validate(engine.Settings, restoreOptions, "options", restoreOnly: true).ToList();
            if (optionErrors.Count > 0)
            {
                throw new ApiException(StatusCodes.Status400BadRequest, ApiCodes.ValidationFailed, optionErrors);
            }

            foreach (var (key, value) in restoreOptions)
            {
                destination.EngineSettings[key] = value;
            }
        }

        var newName = request.NewDatabaseName!.Trim();
        var operation = operations.Start(
            OperationKind.Restore,
            new OperationScope(SourceId: destination.Id, TargetId: request.PreferredTargetId, ArtifactId: artifact.ArtifactId),
            context.User.Actor(),
            ArtifactKey(artifact.ArtifactId),
            ApiCodes.OperationConflict,
            async ctx =>
            {
                RestoreResult result;
                try
                {
                    result = await restore.RestoreAsync(
                            new RestoreRequest
                            {
                                SourceServer = source,
                                ArtifactId = artifact.ArtifactId,
                                PreferredTargetId = request.PreferredTargetId,
                                Verify = request.Verify ?? true,
                                RestoreTarget = destination,
                                NewDatabaseName = newName,
                            },
                            Progress(ctx),
                            ctx.Token)
                        .ConfigureAwait(false);
                }
                catch (RestoreException ex)
                {
                    throw new OperationFailedException(
                        ex.Failure,
                        new RestoreResultDto(null, VerificationOutcome.NotRequested, null, [.. ex.Attempts.Select(a => new RestoreAttemptDto(a.TargetId, a.Succeeded, a.FailureCode))]));
                }

                TryDelete(result.BackupPath);
                return new RestoreResultDto(
                    result.RestoredDatabase,
                    result.Verification,
                    result.UsedTargetId,
                    [.. result.Attempts.Select(a => new RestoreAttemptDto(a.TargetId, a.Succeeded, a.FailureCode))]);
            });
        await EndpointSupport.AuditAsync(
                context,
                audit,
                "restore.started",
                ArtifactTarget,
                artifact.ArtifactId,
                new JsonObject
                {
                    ["operationId"] = operation.Id,
                    ["sourceId"] = destination.Id,
                    ["newDatabaseName"] = newName,
                    ["options"] = request.Options is null ? null : new JsonArray([.. request.Options.Keys.Order(StringComparer.Ordinal).Select(k => JsonValue.Create(k))]),
                })
            .ConfigureAwait(false);
        return EndpointSupport.Accepted(operation);
    }

    private static async Task<IResult> StartGlobalsRestoreAsync(
        HttpContext context,
        GlobalsRestoreRequestBody? body,
        IBackupCatalog catalog,
        IServerProfileRepository profiles,
        IDatabaseEngineRegistry engines,
        IRestoreService restore,
        IOptionsMonitor<LaganorOptions> options,
        AppPaths paths,
        OperationManager operations,
        AuditWriter audit)
    {
        var request = EndpointSupport.Require(body);
        if (string.IsNullOrWhiteSpace(request.ArtifactId))
        {
            throw ApiException.Validation("artifactId", Laganor.Persistence.ValidationCodes.Required);
        }

        if (string.IsNullOrWhiteSpace(request.SourceId))
        {
            throw ApiException.Validation("sourceId", Laganor.Persistence.ValidationCodes.Required);
        }

        if (!string.Equals(request.Confirmation, request.SourceId, StringComparison.Ordinal))
        {
            throw ApiException.Validation("confirmation", ApiCodes.ConfirmationRequired);
        }

        var (artifact, source) = await ResolveArtifactAsync(request.ArtifactId, catalog, profiles, context.RequestAborted).ConfigureAwait(false);
        var destination = (await profiles.GetAsync(request.SourceId, context.RequestAborted).ConfigureAwait(false)
            ?? throw ApiException.Validation("sourceId", Laganor.Persistence.ValidationCodes.InvalidFormat)).Profile;
        if (artifact.UnitKind != ArtifactNames.GlobalsUnit || !string.Equals(destination.Engine, artifact.EngineId, StringComparison.Ordinal))
        {
            throw new ApiException(StatusCodes.Status409Conflict, ApiCodes.ArtifactNotRestorable);
        }

        var engine = engines.Resolve(destination);
        if (engine.Backup is not (IPostgreSqlBackup or MySqlBackupService))
        {
            throw new ApiException(StatusCodes.Status409Conflict, ApiCodes.GlobalsRestoreUnsupported);
        }

        var operation = operations.Start(
            OperationKind.GlobalsRestore,
            new OperationScope(SourceId: destination.Id, TargetId: request.PreferredTargetId, ArtifactId: artifact.ArtifactId),
            context.User.Actor(),
            ArtifactKey(artifact.ArtifactId),
            ApiCodes.OperationConflict,
            async ctx =>
            {
                var fetched = await restore.RestoreAsync(
                        new RestoreRequest { SourceServer = source, ArtifactId = artifact.ArtifactId, PreferredTargetId = request.PreferredTargetId, Verify = false },
                        Progress(ctx),
                        ctx.Token)
                    .ConfigureAwait(false);
                try
                {
                    var staged = new StagedArtifact(
                        destination,
                        options.CurrentValue.StagingMapFor(destination, paths, engine.Capabilities.RequiresSharedStaging),
                        fetched.BackupPath)
                    {
                        Metadata = MetadataOf(artifact),
                        UnitKind = artifact.UnitKind,
                    };
                    ctx.Emit(OperationEventTypes.Progress, new RestoreProgressDto(RestorePhase.Restoring, 0, 0, fetched.UsedTargetId));
                    return engine.Backup switch
                    {
                        IPostgreSqlBackup pg => GlobalsResult(engine.Id, await pg.RestoreGlobalsAsync(staged, stopOnError: false, ctx.Token).ConfigureAwait(false), fetched.UsedTargetId),
                        MySqlBackupService mysql => GlobalsResult(engine.Id, await mysql.RestoreAccountsAsync(staged, new AccountsRestoreOptions(), ctx.Token).ConfigureAwait(false), fetched.UsedTargetId),
                        _ => throw new OperationFailedException(ApiCodes.GlobalsRestoreUnsupported, result: null),
                    };
                }
                finally
                {
                    TryDelete(fetched.BackupPath);
                }
            });
        await EndpointSupport.AuditAsync(
                context,
                audit,
                "restore.globals-started",
                ArtifactTarget,
                artifact.ArtifactId,
                new JsonObject { ["operationId"] = operation.Id, ["sourceId"] = destination.Id })
            .ConfigureAwait(false);
        return EndpointSupport.Accepted(operation);
    }

    private static GlobalsRestoreResultDto GlobalsResult(string engine, GlobalsRestoreResult result, string? usedTarget)
    {
        var dto = new GlobalsRestoreResultDto(engine, Math.Max(0, (result.Script?.Roles ?? 0) - result.ErrorCount), result.AlreadyExisted, result.ErrorCount, usedTarget);
        return result.ErrorCount - result.AlreadyExisted > 0 ? throw new OperationFailedException(RestoreFailures.RestoreFailed, dto) : dto;
    }

    private static GlobalsRestoreResultDto GlobalsResult(string engine, AccountsRestoreResult result, string? usedTarget)
    {
        var dto = new GlobalsRestoreResultDto(engine, result.Created.Count, result.Skipped.Count, result.Failed.Count, usedTarget);
        return result.Success ? dto : throw new OperationFailedException(RestoreFailures.RestoreFailed, dto);
    }

    private static Dictionary<string, string> MetadataOf(CatalogArtifact artifact)
    {
        var metadata = new Dictionary<string, string>(StringComparer.Ordinal);
        try
        {
            if (JsonNode.Parse(artifact.EngineMetadata) is JsonObject values)
            {
                foreach (var (key, value) in values)
                {
                    if (value is JsonValue scalar && scalar.TryGetValue<string>(out var text))
                    {
                        metadata[key] = text;
                    }
                }
            }
        }
        catch (JsonException)
        {
        }

        return metadata;
    }

    private static SyncProgress<RestoreProgress> Progress(OperationContext context)
        => new(p => context.Emit(OperationEventTypes.Progress, new RestoreProgressDto(p.Phase, p.Completed, p.Total, p.TargetId)));

    private static string ArtifactKey(string artifactId) => "artifact:" + artifactId;

    private static string MaintenanceKey(string targetId) => "maintenance:" + targetId;

    private static void TryDelete(string path)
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
}
