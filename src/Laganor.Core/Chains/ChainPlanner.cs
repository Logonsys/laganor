using Laganor.Core.Catalog;
using Laganor.Core.Engines;

namespace Laganor.Core.Chains;

public sealed record ChainEntry(CatalogArtifact Artifact, IReadOnlyList<CatalogCopy> Copies)
{
    public BackupKind Kind => ArtifactNames.KindOf(Artifact.BackupKind);

    public bool StoredOn(string targetId) => Copies.Any(c => c.State == CopyState.Committed && string.Equals(c.TargetId, targetId, StringComparison.Ordinal));

    public bool Stored(IReadOnlySet<string>? targets)
        => Copies.Any(c => c.State == CopyState.Committed && (targets is null || targets.Contains(c.TargetId)));

    public static IReadOnlyList<ChainEntry> Group(IEnumerable<CatalogEntry> entries)
    {
        ArgumentNullException.ThrowIfNull(entries);
        return
        [
            .. entries
                .GroupBy(e => e.Artifact.ArtifactId, StringComparer.Ordinal)
                .Select(g => new ChainEntry(g.First().Artifact, [.. g.Select(e => e.Copy)]))
                .OrderBy(e => e.Artifact.StartedUtc)
                .ThenBy(e => e.Artifact.ArtifactId, StringComparer.Ordinal),
        ];
    }
}

public sealed record RecordedBreak(string Code, DateTimeOffset OccurredUtc);

public sealed record RestoreStep(CatalogArtifact Artifact, string TargetId)
{
    public BackupKind Kind => ArtifactNames.KindOf(Artifact.BackupKind);
}

public sealed record RestorePlan(IReadOnlyList<RestoreStep> Steps, DateTimeOffset PointUtc, bool StopsAtPoint)
{
    public int Fulls => Steps.Count(s => s.Kind == BackupKind.Full);

    public int Differentials => Steps.Count(s => s.Kind == BackupKind.Differential);

    public int Logs => Steps.Count(s => s.Kind == BackupKind.Log);

    public long PlaintextBytes => Steps.Sum(s => s.Artifact.PlaintextSize);

    public long LocalBytes => Steps.Sum(s => s.Artifact.Parts.Count == 0 ? s.Artifact.PlaintextSize : s.Artifact.Parts.Sum(p => p.LocalSize));
}

public sealed record ChainBreak(string Code, string? ArtifactId, DateTimeOffset? AtUtc);

public sealed record TargetChainStatus(string TargetId, bool Complete, DateTimeOffset? LatestRestorableUtc, string? MissingArtifactId);

public sealed record UnitChainStatus(
    string Unit,
    bool Intact,
    IReadOnlyList<ChainBreak> Breaks,
    CatalogArtifact? Base,
    IReadOnlyList<CatalogArtifact> Members,
    DateTimeOffset? EarliestRestorableUtc,
    DateTimeOffset? LatestRestorableUtc,
    IReadOnlyList<TargetChainStatus> Targets);

public static class ChainPlanner
{
    public const int MaxFullsConsidered = 20;

    public static RestorePlan? Plan(
        IReadOnlyList<ChainEntry> unit,
        IEngineChain? chain,
        DateTimeOffset? pointInTimeUtc = null,
        string? preferredTarget = null,
        IReadOnlySet<string>? allowedTargets = null)
    {
        ArgumentNullException.ThrowIfNull(unit);
        var stored = unit.Where(e => e.Stored(allowedTargets)).ToList();
        var fulls = stored
            .Where(e => e.Kind == BackupKind.Full && (pointInTimeUtc is null || e.Artifact.FinishedUtc <= pointInTimeUtc))
            .OrderByDescending(e => e.Artifact.FinishedUtc)
            .ThenByDescending(e => e.Artifact.ArtifactId, StringComparer.Ordinal)
            .Take(MaxFullsConsidered)
            .ToList();
        (List<ChainEntry> Steps, DateTimeOffset Point, bool StopAt)? best = null;
        foreach (var full in fulls)
        {
            var candidate = Build(full, stored, chain, pointInTimeUtc);
            if (candidate is null)
            {
                continue;
            }

            if (pointInTimeUtc is not null)
            {
                best = candidate;
                break;
            }

            if (best is null || candidate.Value.Point > best.Value.Point
                || (candidate.Value.Point == best.Value.Point && candidate.Value.Steps.Count < best.Value.Steps.Count))
            {
                best = candidate;
            }
        }

        if (best is not { } chosen)
        {
            return null;
        }

        var targets = ChooseTargets(chosen.Steps, preferredTarget, allowedTargets);
        return new RestorePlan([.. chosen.Steps.Select(s => new RestoreStep(s.Artifact, targets[s.Artifact.ArtifactId]))], chosen.Point, chosen.StopAt);
    }

    public static (DateTimeOffset? Earliest, DateTimeOffset? Latest) RestorableRange(
        IReadOnlyList<ChainEntry> unit,
        IEngineChain? chain,
        IReadOnlySet<string>? allowedTargets = null)
    {
        ArgumentNullException.ThrowIfNull(unit);
        var earliest = unit
            .Where(e => e.Kind == BackupKind.Full && e.Stored(allowedTargets))
            .Select(e => (DateTimeOffset?)e.Artifact.FinishedUtc)
            .Min();
        var latest = Plan(unit, chain, null, null, allowedTargets)?.PointUtc;
        return (earliest, latest);
    }

    public static UnitChainStatus Status(
        string unitName,
        IReadOnlyList<ChainEntry> unit,
        IEngineChain? chain,
        IReadOnlyList<RecordedBreak> recordedBreaks,
        IReadOnlyCollection<string> knownTargets)
    {
        ArgumentNullException.ThrowIfNull(unit);
        ArgumentNullException.ThrowIfNull(recordedBreaks);
        ArgumentNullException.ThrowIfNull(knownTargets);
        var breaks = new List<ChainBreak>();
        var byId = unit.ToDictionary(e => e.Artifact.ArtifactId, StringComparer.Ordinal);
        var stored = unit.Where(e => e.Stored(null)).ToList();
        var baseFull = stored
            .Where(e => e.Kind == BackupKind.Full)
            .OrderByDescending(e => e.Artifact.StartedUtc)
            .ThenByDescending(e => e.Artifact.ArtifactId, StringComparer.Ordinal)
            .FirstOrDefault();
        var members = new List<CatalogArtifact>();
        if (baseFull is null)
        {
            if (unit.Count > 0)
            {
                breaks.Add(new ChainBreak(ChainCodes.NoBase, null, null));
            }
        }
        else
        {
            var after = unit.Where(e => e.Artifact.StartedUtc > baseFull.Artifact.StartedUtc && e.Kind != BackupKind.Full).ToList();
            foreach (var dependent in after)
            {
                if (dependent.Artifact.ParentArtifactId is not { } parentId)
                {
                    continue;
                }

                if (!byId.TryGetValue(parentId, out var parent))
                {
                    breaks.Add(new ChainBreak(ChainCodes.BaseMissing, dependent.Artifact.ArtifactId, dependent.Artifact.StartedUtc));
                }
                else if (!parent.Stored(null))
                {
                    breaks.Add(new ChainBreak(ChainCodes.BaseFailed, parent.Artifact.ArtifactId, parent.Artifact.StartedUtc));
                }
            }

            if (chain is not null)
            {
                members.AddRange(after
                    .Where(e => e.Kind == BackupKind.Differential && e.Stored(null) && chain.IsDifferentialBase(ChainArtifact.From(baseFull.Artifact), ChainArtifact.From(e.Artifact)))
                    .Select(e => e.Artifact));
                var previous = ChainArtifact.From(baseFull.Artifact);
                foreach (var log in after.Where(e => e.Kind == BackupKind.Log && e.Stored(null)))
                {
                    var current = ChainArtifact.From(log.Artifact);
                    var fit = chain.FitLog(previous, current);
                    if (fit == LogFit.Before)
                    {
                        continue;
                    }

                    if (fit == LogFit.Gap)
                    {
                        breaks.Add(new ChainBreak(ChainCodes.LogGap, log.Artifact.ArtifactId, log.Artifact.StartedUtc));
                    }

                    members.Add(log.Artifact);
                    previous = current;
                }
            }

            foreach (var recorded in recordedBreaks.Where(b => b.OccurredUtc > baseFull.Artifact.StartedUtc))
            {
                breaks.Add(new ChainBreak(recorded.Code, null, recorded.OccurredUtc));
            }
        }

        var distinct = breaks.DistinctBy(b => (b.Code, b.ArtifactId)).OrderBy(b => b.AtUtc ?? DateTimeOffset.MinValue).ToList();
        var (earliest, latest) = RestorableRange(unit, chain);
        var overall = Plan(unit, chain);
        var targets = new List<TargetChainStatus>();
        foreach (var target in knownTargets.Order(StringComparer.Ordinal))
        {
            var only = new HashSet<string>(StringComparer.Ordinal) { target };
            var plan = Plan(unit, chain, null, target, only);
            var complete = overall is not null && plan is not null && plan.PointUtc >= overall.PointUtc;
            var missing = complete || overall is null
                ? null
                : overall.Steps.FirstOrDefault(s => !byId[s.Artifact.ArtifactId].StoredOn(target))?.Artifact.ArtifactId;
            targets.Add(new TargetChainStatus(target, complete, plan?.PointUtc, missing));
        }

        return new UnitChainStatus(
            unitName,
            distinct.Count == 0 && baseFull is not null,
            distinct,
            baseFull?.Artifact,
            members,
            earliest,
            latest,
            targets);
    }

    private static (List<ChainEntry> Steps, DateTimeOffset Point, bool StopAt)? Build(
        ChainEntry full,
        List<ChainEntry> stored,
        IEngineChain? chain,
        DateTimeOffset? pointInTimeUtc)
    {
        var steps = new List<ChainEntry> { full };
        var point = full.Artifact.FinishedUtc;
        if (chain is null)
        {
            return pointInTimeUtc is null || pointInTimeUtc == point ? (steps, point, false) : null;
        }

        var fullArtifact = ChainArtifact.From(full.Artifact);
        var differential = stored
            .Where(e => e.Kind == BackupKind.Differential
                        && e.Artifact.StartedUtc > full.Artifact.StartedUtc
                        && (pointInTimeUtc is null || e.Artifact.FinishedUtc <= pointInTimeUtc)
                        && chain.IsDifferentialBase(fullArtifact, ChainArtifact.From(e.Artifact)))
            .OrderByDescending(e => e.Artifact.FinishedUtc)
            .FirstOrDefault();
        if (differential is not null)
        {
            steps.Add(differential);
            point = differential.Artifact.FinishedUtc;
        }

        if (pointInTimeUtc is { } target && target == point)
        {
            return (steps, point, false);
        }

        var previous = ChainArtifact.From((differential ?? full).Artifact);
        var startedAfter = (differential ?? full).Artifact.StartedUtc;
        foreach (var log in stored
                     .Where(e => e.Kind == BackupKind.Log && e.Artifact.StartedUtc > startedAfter)
                     .OrderBy(e => e.Artifact.StartedUtc)
                     .ThenBy(e => e.Artifact.ArtifactId, StringComparer.Ordinal))
        {
            var current = ChainArtifact.From(log.Artifact);
            var fit = chain.FitLog(previous, current);
            if (fit == LogFit.Before)
            {
                continue;
            }

            if (fit == LogFit.Gap)
            {
                break;
            }

            steps.Add(log);
            previous = current;
            if (log.Artifact.StartedUtc > point)
            {
                point = log.Artifact.StartedUtc;
            }

            if (pointInTimeUtc is { } wanted && log.Artifact.StartedUtc >= wanted)
            {
                return (steps, wanted, true);
            }
        }

        if (pointInTimeUtc is null)
        {
            return (steps, point, false);
        }

        return null;
    }

    private static Dictionary<string, string> ChooseTargets(List<ChainEntry> steps, string? preferred, IReadOnlySet<string>? allowed)
    {
        var counts = steps
            .SelectMany(s => s.Copies.Where(c => c.State == CopyState.Committed && (allowed is null || allowed.Contains(c.TargetId))).Select(c => c.TargetId).Distinct(StringComparer.Ordinal))
            .GroupBy(t => t, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var step in steps)
        {
            var available = step.Copies
                .Where(c => c.State == CopyState.Committed && (allowed is null || allowed.Contains(c.TargetId)))
                .Select(c => c.TargetId)
                .Distinct(StringComparer.Ordinal)
                .ToList();
            result[step.Artifact.ArtifactId] = preferred is not null && available.Contains(preferred, StringComparer.Ordinal)
                ? preferred
                : available.OrderByDescending(t => counts.GetValueOrDefault(t)).ThenBy(t => t, StringComparer.Ordinal).First();
        }

        return result;
    }
}
