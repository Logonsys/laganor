using Laganor.Core.Catalog;
using Laganor.Core.Chains;
using Laganor.Core.Engines;
using Laganor.Core.Storage;

namespace Laganor.Core.Restore;

public enum RestorePointKind
{
    Latest,
    Time,
    Backup,
}

public sealed record RestorePointChoice(RestorePointKind Kind, DateTimeOffset? Utc = null, string? ArtifactId = null)
{
    public static RestorePointChoice Latest { get; } = new(RestorePointKind.Latest);
}

public sealed record FailedBackupAttempt(BackupKind Kind, DateTimeOffset StartedUtc, DateTimeOffset? FinishedUtc, string? ErrorCode);

public sealed record RestoreReadOption(string TargetId, StorageReadCost Cost, long DownloadBytes, int Files, bool Complete);

public sealed record RestoreFallback(
    string Reason,
    DateTimeOffset NaturalBaseUtc,
    DateTimeOffset UsedBaseUtc,
    int ExtraDifferentials,
    int ExtraLogs,
    long ExtraBytes);

public sealed record RestoreDownload(string TargetId, long Bytes, int Files);

public sealed record RestorePlanningInput
{
    public required IReadOnlyList<ChainEntry> Unit { get; init; }

    public IReadOnlyList<FailedBackupAttempt> Failures { get; init; } = [];

    public IEngineChain? Chain { get; init; }

    public bool PointInTimeSupported { get; init; }

    public RestorePointChoice Point { get; init; } = RestorePointChoice.Latest;

    public string? ReadFrom { get; init; }

    public IReadOnlyDictionary<string, StorageReadCost> ReadCosts { get; init; } = new Dictionary<string, StorageReadCost>(StringComparer.Ordinal);
}

public sealed record RestorePlanning
{
    public RestorePlan? Plan { get; init; }

    public string? Problem { get; init; }

    public DateTimeOffset? Earliest { get; init; }

    public DateTimeOffset? Latest { get; init; }

    public bool PointInTimeAllowed { get; init; }

    public string? PointInTimeReason { get; init; }

    public RestoreFallback? Fallback { get; init; }

    public IReadOnlyList<RestoreReadOption> ReadOptions { get; init; } = [];

    public string? CheapestTarget { get; init; }

    public IReadOnlyList<RestoreDownload> Downloads { get; init; } = [];

    public IReadOnlyDictionary<string, long> StepDownloadBytes { get; init; } = new Dictionary<string, long>(StringComparer.Ordinal);

    public long DownloadBytes => Downloads.Sum(d => d.Bytes);

    public int Files => Downloads.Sum(d => d.Files);
}

public static class RestorePlanner
{
    public static DateTimeOffset PointOf(CatalogArtifact artifact)
    {
        ArgumentNullException.ThrowIfNull(artifact);
        return ArtifactNames.KindOf(artifact.BackupKind) == BackupKind.Log ? artifact.StartedUtc : artifact.FinishedUtc;
    }

    public static RestorePlanning Plan(RestorePlanningInput input)
    {
        ArgumentNullException.ThrowIfNull(input);
        var unit = input.Unit;
        var stored = unit.Where(e => e.Stored(null)).ToList();
        var (earliest, latest) = ChainPlanner.RestorableRange(unit, input.Chain);
        var hasLogs = stored.Any(e => e.Kind == BackupKind.Log);
        var pointInTimeAllowed = input.PointInTimeSupported && input.Chain is not null && hasLogs;
        var pointInTimeReason = input.PointInTimeSupported && !pointInTimeAllowed ? RestoreCodes.NoLogBackups : null;
        var baseline = new RestorePlanning
        {
            Earliest = earliest,
            Latest = latest,
            PointInTimeAllowed = pointInTimeAllowed,
            PointInTimeReason = pointInTimeReason,
        };
        if (stored.Count == 0 || latest is null)
        {
            return baseline with { Problem = RestoreCodes.NoBackups };
        }

        DateTimeOffset? wanted = null;
        switch (input.Point.Kind)
        {
            case RestorePointKind.Time:
                if (!pointInTimeAllowed)
                {
                    return baseline with { Problem = pointInTimeReason ?? RestoreCodes.OptionNotDeclared };
                }

                if (input.Point.Utc is not { } utc)
                {
                    return baseline with { Problem = RestoreCodes.PointInGap };
                }

                if (earliest is { } first && utc < first)
                {
                    return baseline with { Problem = RestoreCodes.PointBeforeEarliest };
                }

                if (utc > latest.Value)
                {
                    return baseline with { Problem = RestoreCodes.PointAfterLatest };
                }

                wanted = utc;
                break;
            case RestorePointKind.Backup:
                var chosen = stored.FirstOrDefault(e => string.Equals(e.Artifact.ArtifactId, input.Point.ArtifactId, StringComparison.Ordinal));
                if (chosen is null || (chosen.Kind != BackupKind.Full && input.Chain is null))
                {
                    return baseline with { Problem = RestoreCodes.BackupNotRestorable };
                }

                wanted = PointOf(chosen.Artifact);
                break;
        }

        var holders = stored
            .SelectMany(e => e.Copies.Where(c => c.State == CopyState.Committed).Select(c => c.TargetId))
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .ToList();
        var overall = ChainPlanner.Plan(unit, input.Chain, wanted);
        if (overall is null)
        {
            return baseline with { Problem = input.Point.Kind == RestorePointKind.Backup ? RestoreCodes.BackupNotRestorable : RestoreCodes.PointInGap };
        }

        var options = new List<RestoreReadOption>();
        foreach (var target in holders)
        {
            var only = new HashSet<string>(StringComparer.Ordinal) { target };
            var plan = ChainPlanner.Plan(unit, input.Chain, wanted, target, only);
            if (plan is null)
            {
                options.Add(new RestoreReadOption(target, CostOf(input, target), 0, 0, Complete: false));
                continue;
            }

            var complete = plan.PointUtc >= overall.PointUtc;
            options.Add(new RestoreReadOption(target, CostOf(input, target), BytesOf(unit, plan).Values.Sum(), plan.Steps.Count, complete));
        }

        var cheapest = options
            .Where(o => o.Complete && o.Cost != StorageReadCost.Offline)
            .OrderBy(o => o.Cost)
            .ThenBy(o => o.DownloadBytes)
            .ThenBy(o => o.TargetId, StringComparer.Ordinal)
            .FirstOrDefault()?.TargetId;

        RestorePlan? used;
        if (input.ReadFrom is { } readFrom)
        {
            var option = options.FirstOrDefault(o => string.Equals(o.TargetId, readFrom, StringComparison.Ordinal));
            used = option is { Complete: true }
                ? ChainPlanner.Plan(unit, input.Chain, wanted, readFrom, new HashSet<string>(StringComparer.Ordinal) { readFrom })
                : null;
            if (used is null)
            {
                return baseline with { Problem = RestoreCodes.TargetIncomplete, ReadOptions = options, CheapestTarget = cheapest };
            }
        }
        else if (cheapest is not null)
        {
            used = ChainPlanner.Plan(unit, input.Chain, wanted, cheapest, new HashSet<string>(StringComparer.Ordinal) { cheapest });
        }
        else
        {
            var preferred = options
                .Where(o => o.Cost != StorageReadCost.Offline)
                .OrderByDescending(o => o.Files)
                .ThenBy(o => o.Cost)
                .ThenBy(o => o.TargetId, StringComparer.Ordinal)
                .FirstOrDefault()?.TargetId;
            used = ChainPlanner.Plan(unit, input.Chain, wanted, preferred);
        }

        used ??= overall;
        var bytes = BytesOf(unit, used);
        var downloads = used.Steps
            .GroupBy(s => s.TargetId, StringComparer.Ordinal)
            .Select(g => new RestoreDownload(g.Key, g.Sum(s => bytes[s.Artifact.ArtifactId]), g.Count()))
            .OrderByDescending(d => d.Bytes)
            .ThenBy(d => d.TargetId, StringComparer.Ordinal)
            .ToList();
        return baseline with
        {
            Plan = used,
            ReadOptions = options,
            CheapestTarget = cheapest,
            Downloads = downloads,
            StepDownloadBytes = bytes,
            Fallback = Fallback(input, used, wanted, bytes),
        };
    }

    private static StorageReadCost CostOf(RestorePlanningInput input, string target)
        => input.ReadCosts.TryGetValue(target, out var cost) ? cost : StorageReadCost.Network;

    private static Dictionary<string, long> BytesOf(IReadOnlyList<ChainEntry> unit, RestorePlan plan)
    {
        var byId = unit.ToDictionary(e => e.Artifact.ArtifactId, StringComparer.Ordinal);
        var result = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (var step in plan.Steps)
        {
            var copy = byId[step.Artifact.ArtifactId].Copies
                .FirstOrDefault(c => c.State == CopyState.Committed && string.Equals(c.TargetId, step.TargetId, StringComparison.Ordinal));
            result[step.Artifact.ArtifactId] = copy is { CiphertextSize: > 0 } ? copy.CiphertextSize : step.Artifact.PlaintextSize;
        }

        return result;
    }

    private static RestoreFallback? Fallback(RestorePlanningInput input, RestorePlan plan, DateTimeOffset? wanted, Dictionary<string, long> bytes)
    {
        var usedFull = plan.Steps[0].Artifact;
        var limit = wanted ?? DateTimeOffset.MaxValue;
        var attempts = input.Unit
            .Where(e => e.Kind == BackupKind.Full && e.Artifact.FinishedUtc <= limit)
            .Select(e => (Started: e.Artifact.StartedUtc, Point: e.Artifact.FinishedUtc, Entry: (ChainEntry?)e))
            .Concat(input.Failures
                .Where(f => f.Kind == BackupKind.Full && (f.FinishedUtc ?? f.StartedUtc) <= limit)
                .Select(f => (Started: f.StartedUtc, Point: f.FinishedUtc ?? f.StartedUtc, Entry: (ChainEntry?)null)))
            .OrderByDescending(a => a.Point)
            .ToList();
        if (attempts.Count == 0 || attempts[0].Point <= usedFull.FinishedUtc)
        {
            return null;
        }

        var natural = attempts[0];
        string reason;
        if (natural.Entry is not { } entry)
        {
            reason = RestoreCodes.BaseFailed;
        }
        else if (entry.Stored(null))
        {
            var usedTargets = plan.Steps.Select(s => s.TargetId).ToHashSet(StringComparer.Ordinal);
            reason = entry.Copies.Any(c => c.State == CopyState.Committed && usedTargets.Contains(c.TargetId))
                ? RestoreCodes.BaseChainGap
                : RestoreCodes.BaseNotOnTarget;
        }
        else
        {
            reason = entry.Copies.Any(c => c.State is CopyState.Missing or CopyState.Deleted) ? RestoreCodes.BaseMissing : RestoreCodes.BaseFailed;
        }

        var lastLog = plan.Steps.Where(s => s.Kind == BackupKind.Log).Select(s => (DateTimeOffset?)s.Artifact.StartedUtc).Max();
        var hypotheticalLogs = input.Unit
            .Where(e => e.Kind == BackupKind.Log && e.Stored(null) && e.Artifact.StartedUtc > natural.Started && lastLog is { } last && e.Artifact.StartedUtc <= last)
            .ToList();
        var hypotheticalBytes = bytes[usedFull.ArtifactId] + hypotheticalLogs.Sum(e => e.Copies.Where(c => c.State == CopyState.Committed).Select(c => c.CiphertextSize).DefaultIfEmpty(e.Artifact.PlaintextSize).Max());
        return new RestoreFallback(
            reason,
            natural.Point,
            usedFull.FinishedUtc,
            plan.Differentials,
            plan.Logs - hypotheticalLogs.Count,
            bytes.Values.Sum() - hypotheticalBytes);
    }
}
