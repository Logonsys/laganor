using Laganor.Core.Catalog;
using Laganor.Core.Chains;
using Laganor.Core.Storage;

namespace Laganor.Core.Retention;

public sealed record RetentionTarget(string Id, Func<CatalogArtifact, StorageRetentionPolicy> PolicyOf);

public sealed record RetentionTargetPlan(string TargetId, IReadOnlyList<CatalogEntry> Expired);

public enum RetentionVerdict
{
    Delete,
    KeptForDependents,
    KeptAsNewest,
}

public sealed class RetentionPlan
{
    private readonly IReadOnlyList<CatalogEntry> _committed;
    private readonly Dictionary<string, RetentionTarget> _targets;
    private readonly DateTimeOffset _now;
    private readonly TimeZoneInfo _zone;
    private readonly HashSet<(string ArtifactId, string TargetId)> _expiring;
    private readonly Lazy<IReadOnlyDictionary<(string ArtifactId, string TargetId), DateTimeOffset?>> _kept;

    public RetentionPlan(IEnumerable<CatalogEntry> entries, IEnumerable<RetentionTarget> targets, BackupChains chains, DateTimeOffset now, TimeZoneInfo zone)
    {
        ArgumentNullException.ThrowIfNull(entries);
        ArgumentNullException.ThrowIfNull(targets);
        ArgumentNullException.ThrowIfNull(chains);
        ArgumentNullException.ThrowIfNull(zone);
        _committed = [.. entries.Where(e => e.Copy.State == CopyState.Committed)];
        _targets = targets.ToDictionary(t => t.Id, StringComparer.Ordinal);
        _now = now;
        _zone = zone;
        Chains = chains;
        Newest = RetentionPlanner.NewestArtifactPerUnit(_committed);
        Targets =
        [
            .. _targets.Values
                .OrderBy(t => t.Id, StringComparer.Ordinal)
                .Select(t => new RetentionTargetPlan(t.Id, [.. RetentionPlanner.SelectExpiredChains(On(t.Id), t.PolicyOf, now, zone, chains).SelectMany(chain => chain)])),
        ];
        _expiring = Targets.SelectMany(t => t.Expired).Select(KeyOf).ToHashSet();
        Needed = _committed
            .Where(e => !_expiring.Contains(KeyOf(e)))
            .SelectMany(DependsOn)
            .ToHashSet(StringComparer.Ordinal);
        _kept = new(FindKept);
    }

    public BackupChains Chains { get; }

    public IReadOnlyList<RetentionTargetPlan> Targets { get; }

    public IReadOnlyDictionary<string, string> Newest { get; }

    public IReadOnlySet<string> Needed { get; }

    public IReadOnlyDictionary<(string ArtifactId, string TargetId), DateTimeOffset?> KeptForDependents => _kept.Value;

    public RetentionProgress Begin() => new(this, _committed.GroupBy(e => e.Artifact.ArtifactId, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal));

    private static (string ArtifactId, string TargetId) KeyOf(CatalogEntry entry) => (entry.Artifact.ArtifactId, entry.Copy.TargetId);

    private IEnumerable<CatalogEntry> On(string targetId) => _committed.Where(e => string.Equals(e.Copy.TargetId, targetId, StringComparison.Ordinal));

    private IEnumerable<string> DependsOn(CatalogEntry entry) => Chains.NeedsOf(entry.Artifact.ArtifactId).Where(id => id != entry.Artifact.ArtifactId);

    private Dictionary<(string ArtifactId, string TargetId), DateTimeOffset?> FindKept()
    {
        var kept = new List<CatalogEntry>();
        var staysForever = new HashSet<string>(StringComparer.Ordinal);
        var progress = Begin();
        foreach (var entry in Targets.SelectMany(t => t.Expired))
        {
            switch (progress.Judge(entry))
            {
                case RetentionVerdict.Delete:
                    progress.Deleted(entry);
                    break;
                case RetentionVerdict.KeptForDependents:
                    kept.Add(entry);
                    break;
                default:
                    staysForever.UnionWith(DependsOn(entry));
                    break;
            }
        }

        if (kept.Count == 0)
        {
            return [];
        }

        var untils = new Dictionary<string, DateTimeOffset?>(StringComparer.Ordinal);
        foreach (var onTarget in _committed.Where(e => !_expiring.Contains(KeyOf(e))).GroupBy(e => e.Copy.TargetId, StringComparer.Ordinal))
        {
            var explained = _targets.TryGetValue(onTarget.Key, out var target)
                ? On(onTarget.Key)
                    .GroupBy(e => ArtifactNames.UnitKey(e.Artifact), StringComparer.Ordinal)
                    .SelectMany(unit => RetentionPlanner.Explain(unit, target.PolicyOf, _now, _zone, Chains))
                    .ToDictionary(StringComparer.Ordinal)
                : [];
            foreach (var entry in onTarget)
            {
                var until = UntilOf(entry, explained.GetValueOrDefault(entry.Artifact.ArtifactId) ?? []);
                foreach (var id in DependsOn(entry))
                {
                    untils[id] = untils.TryGetValue(id, out var known) ? Later(known, until) : until;
                }
            }
        }

        return kept.ToDictionary(KeyOf, e => staysForever.Contains(e.Artifact.ArtifactId) ? null : untils.GetValueOrDefault(e.Artifact.ArtifactId));
    }

    private static DateTimeOffset? UntilOf(CatalogEntry entry, IReadOnlyList<RetentionReason> reasons)
        => reasons.Count == 0
            ? entry.Copy.RetainUntilUtc
            : reasons.Any(r => r.UntilUtc is null) ? null : Later(reasons.Max(r => r.UntilUtc), entry.Copy.RetainUntilUtc ?? DateTimeOffset.MinValue);

    private static DateTimeOffset? Later(DateTimeOffset? first, DateTimeOffset? second)
        => first is null || second is null ? null : first > second ? first : second;
}

public sealed class RetentionProgress
{
    private readonly RetentionPlan _plan;
    private readonly Dictionary<string, int> _remaining;
    private readonly HashSet<(string ArtifactId, string TargetId)> _blocked = [];

    internal RetentionProgress(RetentionPlan plan, Dictionary<string, int> remaining)
    {
        _plan = plan;
        _remaining = remaining;
    }

    public RetentionVerdict Judge(CatalogEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        var id = entry.Artifact.ArtifactId;
        var last = _remaining.GetValueOrDefault(id) <= 1;
        if (_blocked.Contains((id, entry.Copy.TargetId)) || (last && _plan.Needed.Contains(id)))
        {
            Stays(entry);
            return RetentionVerdict.KeptForDependents;
        }

        if (last && _plan.Newest.TryGetValue(ArtifactNames.UnitKey(entry.Artifact), out var newest) && string.Equals(newest, id, StringComparison.Ordinal))
        {
            Stays(entry);
            return RetentionVerdict.KeptAsNewest;
        }

        return RetentionVerdict.Delete;
    }

    public void Deleted(CatalogEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        _remaining[entry.Artifact.ArtifactId] = _remaining.GetValueOrDefault(entry.Artifact.ArtifactId) - 1;
    }

    public void Stays(CatalogEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        foreach (var id in _plan.Chains.NeedsOf(entry.Artifact.ArtifactId))
        {
            _blocked.Add((id, entry.Copy.TargetId));
        }
    }
}
