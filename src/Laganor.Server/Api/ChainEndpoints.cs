using Laganor.Core.Catalog;
using Laganor.Core.Chains;
using Laganor.Core.Engines;
using Laganor.Persistence;
using Laganor.Persistence.History;
using Laganor.Persistence.Profiles;
using Laganor.Persistence.Targets;
using Laganor.Server.Identity;

namespace Laganor.Server.Api;

public static class ChainEndpoints
{
    public static readonly TimeSpan BreakHistory = TimeSpan.FromDays(35);

    public static void Map(RouteGroupBuilder api)
    {
        ArgumentNullException.ThrowIfNull(api);
        var sources = api.MapGroup("/sources");
        sources.MapGet("/{id}/chains", ListAsync).RequireAuthorization(Policies.Read).Returns<SourceChainsDto>("ListSourceChains");
        sources.MapGet("/{id}/chains/{unit}/restore-plan", PlanAsync).RequireAuthorization(Policies.Read).Returns<RestorePlanDto>("GetRestorePlan");
    }

    private static async Task<IResult> ListAsync(
        HttpContext context,
        string id,
        IServerProfileRepository profiles,
        IBackupCatalog catalog,
        IRunHistoryStore history,
        IStorageTargetRepository targets,
        IDatabaseEngineRegistry engines,
        TimeProvider time)
    {
        var ct = context.RequestAborted;
        var stored = await SourceEndpoints.RequireAsync(profiles, id, ct).ConfigureAwait(false);
        var chain = engines.TryResolve(stored.Profile.Engine, out var engine) ? engine.Chain : null;
        var entries = (await catalog.ListAsync(new CatalogQuery { SourceId = id }, ct).ConfigureAwait(false))
            .Where(e => e.Artifact.UnitKind is ArtifactNames.DatabaseUnit or ArtifactNames.InstanceUnit)
            .ToList();
        var breaks = await BreaksAsync(history, id, time.GetUtcNow(), ct).ConfigureAwait(false);
        var names = (await targets.ListStoredAsync(ct).ConfigureAwait(false)).ToDictionary(t => t.Target.Id, t => t.Target.DisplayName, StringComparer.Ordinal);
        var units = new List<UnitChainDto>();
        foreach (var unit in entries.GroupBy(e => e.Artifact.Unit, StringComparer.Ordinal).OrderBy(g => g.Key, StringComparer.OrdinalIgnoreCase))
        {
            var grouped = ChainEntry.Group(unit);
            var known = grouped.SelectMany(g => g.Copies.Where(c => c.State == CopyState.Committed).Select(c => c.TargetId)).Distinct(StringComparer.Ordinal).ToList();
            var status = ChainPlanner.Status(unit.Key, grouped, chain, breaks.GetValueOrDefault(unit.Key) ?? [], known);
            units.Add(Dto(status, names, stored.Profile.Engine));
        }

        return TypedResults.Ok(new SourceChainsDto(id, stored.Profile.Engine, chain is not null, units));
    }

    private static async Task<IResult> PlanAsync(
        HttpContext context,
        string id,
        string unit,
        DateTimeOffset? pointInTimeUtc,
        string? targetId,
        IServerProfileRepository profiles,
        IBackupCatalog catalog,
        IStorageTargetRepository targets,
        IDatabaseEngineRegistry engines)
    {
        var ct = context.RequestAborted;
        var stored = await SourceEndpoints.RequireAsync(profiles, id, ct).ConfigureAwait(false);
        var chain = engines.TryResolve(stored.Profile.Engine, out var engine) ? engine.Chain : null;
        var entries = (await catalog.ListAsync(new CatalogQuery { SourceId = id, Unit = unit, UnitKind = unit == ArtifactNames.InstanceUnitName ? ArtifactNames.InstanceUnit : ArtifactNames.DatabaseUnit }, ct).ConfigureAwait(false))
            .Where(e => string.Equals(e.Artifact.Unit, unit, StringComparison.Ordinal))
            .ToList();
        if (entries.Count == 0)
        {
            throw new ApiException(StatusCodes.Status404NotFound, JobCodes.UnitNotFound);
        }

        var names = (await targets.ListStoredAsync(ct).ConfigureAwait(false)).ToDictionary(t => t.Target.Id, t => t.Target.DisplayName, StringComparer.Ordinal);
        var grouped = ChainEntry.Group(entries);
        var plan = ChainPlanner.Plan(grouped, chain, pointInTimeUtc?.ToUniversalTime(), targetId)
            ?? throw new ApiException(StatusCodes.Status422UnprocessableEntity, ChainCodes.NoRestorePoint);
        var copies = grouped.ToDictionary(g => g.Artifact.ArtifactId, g => g.Copies, StringComparer.Ordinal);
        var steps = plan.Steps.Select((step, index) =>
        {
            var copy = copies[step.Artifact.ArtifactId].FirstOrDefault(c => c.TargetId == step.TargetId && c.State == CopyState.Committed);
            return new RestoreStepDto(
                index + 1,
                step.Artifact.ArtifactId,
                step.Kind,
                step.Artifact.StartedUtc,
                step.Artifact.FinishedUtc,
                step.Artifact.PlaintextSize,
                copy?.CiphertextSize,
                step.TargetId,
                names.GetValueOrDefault(step.TargetId),
                step.Artifact.KeyId,
                step.Artifact.Encrypted,
                step.Artifact.JobId);
        }).ToList();
        return TypedResults.Ok(new RestorePlanDto(
            id,
            unit,
            pointInTimeUtc,
            plan.PointUtc,
            plan.StopsAtPoint,
            plan.Fulls,
            plan.Differentials,
            plan.Logs,
            steps.Sum(s => s.DownloadBytes ?? 0),
            steps));
    }

    public static async Task<IReadOnlyDictionary<string, IReadOnlyList<RecordedBreak>>> BreaksAsync(IRunHistoryStore history, string sourceId, DateTimeOffset now, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(history);
        try
        {
            var samples = await history.SamplesAsync(sourceId, now - BreakHistory, 0, cancellationToken).ConfigureAwait(false);
            return samples
                .SelectMany(s => s.Databases
                    .Where(d => d.ChainCode is not null && !string.Equals(d.Status, "success", StringComparison.Ordinal))
                    .Select(d => (d.Database, Break: new RecordedBreak(d.ChainCode!, s.StartedUtc))))
                .GroupBy(x => x.Database, StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => (IReadOnlyList<RecordedBreak>)[.. g.Select(x => x.Break)], StringComparer.Ordinal);
        }
        catch (PersistenceException)
        {
            return new Dictionary<string, IReadOnlyList<RecordedBreak>>(StringComparer.Ordinal);
        }
    }

    private static UnitChainDto Dto(UnitChainStatus status, IReadOnlyDictionary<string, string> names, string engineId) => new(
        status.Unit,
        status.Intact,
        [.. status.Breaks.Select(b => new ChainBreakDto(b.Code, DiagnosticText.Message(b.Code, engineId), b.ArtifactId, b.AtUtc))],
        status.Base is { } baseFull ? Member(baseFull) : null,
        [.. status.Members.Select(Member)],
        status.EarliestRestorableUtc,
        status.LatestRestorableUtc,
        [.. status.Targets.Select(t => new TargetChainDto(t.TargetId, names.GetValueOrDefault(t.TargetId), t.Complete, t.LatestRestorableUtc, t.MissingArtifactId))]);

    private static ChainMemberDto Member(CatalogArtifact artifact) => new(
        artifact.ArtifactId,
        ArtifactNames.KindOf(artifact.BackupKind),
        artifact.StartedUtc,
        artifact.FinishedUtc,
        artifact.ParentArtifactId,
        artifact.CopyOnly,
        artifact.JobId);
}
