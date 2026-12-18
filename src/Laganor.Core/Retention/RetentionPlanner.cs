using Laganor.Core.Catalog;
using Laganor.Core.Configuration;
using Laganor.Core.Storage;

namespace Laganor.Core.Retention;

public enum RetentionRule
{
    Daily,
    Weekly,
    Monthly,
    Yearly,
    Days,
    KeepLast,
    KeepForever,
    Chain,
    Hold,
}

public sealed record RetentionReason(RetentionRule Rule, DateTimeOffset? UntilUtc);

public static class RetentionPlanner
{
    public static IReadOnlyDictionary<string, IReadOnlyList<RetentionReason>> Explain(
        IEnumerable<CatalogEntry> committedOfUnitOnTarget,
        StorageRetentionPolicy policy,
        DateTimeOffset nowUtc,
        TimeZoneInfo zone)
    {
        ArgumentNullException.ThrowIfNull(committedOfUnitOnTarget);
        ArgumentNullException.ThrowIfNull(policy);
        ArgumentNullException.ThrowIfNull(zone);
        var newestFirst = committedOfUnitOnTarget
            .Where(e => e.Copy.State == CopyState.Committed)
            .GroupBy(e => e.Artifact.ArtifactId, StringComparer.Ordinal)
            .Select(g => g.First())
            .OrderByDescending(e => e.Artifact.StartedUtc)
            .ThenByDescending(e => e.Artifact.ArtifactId, StringComparer.Ordinal)
            .ToList();
        var reasons = new Dictionary<string, List<RetentionReason>>(StringComparer.Ordinal);
        void Add(string id, RetentionRule rule, DateTimeOffset? until)
        {
            if (!reasons.TryGetValue(id, out var list))
            {
                list = [];
                reasons[id] = list;
            }

            list.Add(new RetentionReason(rule, until));
        }

        if (!policy.IsTiered)
        {
            foreach (var (entry, index) in newestFirst.Select((e, i) => (e, i)))
            {
                var id = entry.Artifact.ArtifactId;
                if (policy.Days <= 0)
                {
                    Add(id, RetentionRule.KeepForever, null);
                    continue;
                }

                if (index < Math.Max(0, policy.KeepLastPerUnit))
                {
                    Add(id, RetentionRule.KeepLast, null);
                }

                var until = entry.Artifact.StartedUtc.AddDays(policy.Days);
                if (until > nowUtc)
                {
                    Add(id, RetentionRule.Days, until);
                }
            }
        }
        else
        {
            var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(nowUtc, zone).DateTime);
            Explain(newestFirst, policy.KeepDaily ?? 0, zone, newest: true, local => local, today, (b, n) => b.AddDays(n), RetentionRule.Daily, Add, PerDay(policy));
            Explain(newestFirst, policy.KeepWeekly ?? 0, zone, newest: false, WeekStart, WeekStart(today), (b, n) => b.AddDays(7 * n), RetentionRule.Weekly, Add);
            Explain(newestFirst, policy.KeepMonthly ?? 0, zone, newest: false, local => new DateOnly(local.Year, local.Month, 1), new DateOnly(today.Year, today.Month, 1), (b, n) => b.AddMonths(n), RetentionRule.Monthly, Add);
            Explain(newestFirst, policy.KeepYearly ?? 0, zone, newest: false, local => new DateOnly(local.Year, 1, 1), new DateOnly(today.Year, 1, 1), (b, n) => b.AddYears(n), RetentionRule.Yearly, Add);
        }

        foreach (var entry in newestFirst.Where(e => e.Artifact.HeldUtc is not null))
        {
            Add(entry.Artifact.ArtifactId, RetentionRule.Hold, null);
        }

        KeepChainsTogether(newestFirst, reasons);
        return reasons.ToDictionary(p => p.Key, p => (IReadOnlyList<RetentionReason>)p.Value, StringComparer.Ordinal);
    }

    private static void KeepChainsTogether(List<CatalogEntry> entries, Dictionary<string, List<RetentionReason>> reasons)
    {
        var parents = entries.ToDictionary(e => e.Artifact.ArtifactId, e => e.Artifact.ParentArtifactId, StringComparer.Ordinal);
        string RootOf(string id)
        {
            var current = id;
            for (var depth = 0; depth < parents.Count; depth++)
            {
                if (!parents.TryGetValue(current, out var parent) || parent is null || !parents.ContainsKey(parent))
                {
                    break;
                }

                current = parent;
            }

            return current;
        }

        foreach (var chain in entries.GroupBy(e => RootOf(e.Artifact.ArtifactId), StringComparer.Ordinal).Where(g => g.Count() > 1))
        {
            var kept = chain.SelectMany(e => reasons.TryGetValue(e.Artifact.ArtifactId, out var own) ? own : []).ToList();
            if (kept.Count == 0)
            {
                continue;
            }

            DateTimeOffset? until = kept.Any(r => r.UntilUtc is null) ? null : kept.Max(r => r.UntilUtc);
            foreach (var member in chain.Where(e => !reasons.ContainsKey(e.Artifact.ArtifactId)))
            {
                reasons[member.Artifact.ArtifactId] = [new RetentionReason(RetentionRule.Chain, until)];
            }
        }
    }

    public static DateTimeOffset StartOfDay(DateOnly day, TimeZoneInfo zone)
    {
        ArgumentNullException.ThrowIfNull(zone);
        var local = day.ToDateTime(TimeOnly.MinValue, DateTimeKind.Unspecified);
        while (zone.IsInvalidTime(local))
        {
            local = local.AddMinutes(30);
        }

        return new DateTimeOffset(TimeZoneInfo.ConvertTimeToUtc(local, zone), TimeSpan.Zero);
    }

    private static void Explain(
        List<CatalogEntry> newestFirst,
        int count,
        TimeZoneInfo zone,
        bool newest,
        Func<DateOnly, DateOnly> bucketOf,
        DateOnly currentBucket,
        Func<DateOnly, int, DateOnly> advance,
        RetentionRule rule,
        Action<string, RetentionRule, DateTimeOffset?> add,
        int perBucket = 1)
    {
        if (count <= 0)
        {
            return;
        }

        var buckets = new Dictionary<DateOnly, int>();
        var oldest = currentBucket;
        for (var i = 1; i < count; i++)
        {
            oldest = bucketOf(oldest.AddDays(-1));
        }

        var ordered = newest ? newestFirst : Enumerable.Reverse(newestFirst);
        foreach (var entry in ordered)
        {
            var bucket = bucketOf(DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(entry.Artifact.StartedUtc, zone).DateTime));
            if (bucket < oldest || bucket > currentBucket || !Take(buckets, bucket, perBucket))
            {
                continue;
            }

            add(entry.Artifact.ArtifactId, rule, StartOfDay(advance(bucket, count), zone));
        }
    }

    public static IReadOnlyList<CatalogEntry> SelectExpiredCopies(
        IEnumerable<CatalogEntry> committedOnTarget,
        StorageRetentionPolicy policy,
        DateTimeOffset nowUtc,
        TimeZoneInfo? zone = null)
    {
        ArgumentNullException.ThrowIfNull(policy);
        return SelectExpiredCopies(committedOnTarget, _ => policy, nowUtc, zone);
    }

    public static IReadOnlyList<CatalogEntry> SelectExpiredCopies(
        IEnumerable<CatalogEntry> committedOnTarget,
        Func<CatalogArtifact, StorageRetentionPolicy> policyOf,
        DateTimeOffset nowUtc,
        TimeZoneInfo? zone = null)
    {
        ArgumentNullException.ThrowIfNull(committedOnTarget);
        ArgumentNullException.ThrowIfNull(policyOf);

        var expired = new List<CatalogEntry>();
        foreach (var unit in committedOnTarget
                     .Where(e => e.Copy.State == CopyState.Committed)
                     .GroupBy(e => ArtifactNames.UnitKey(e.Artifact), StringComparer.OrdinalIgnoreCase))
        {
            var entries = unit.ToList();
            var held = HeldWithAncestors(entries);
            expired.AddRange(ExpiredInUnit(entries, policyOf, nowUtc, zone ?? TimeZoneInfo.Utc).Where(e => !held.Contains(e.Artifact.ArtifactId)));
        }

        return expired;
    }

    public static IReadOnlySet<string> HeldWithAncestors(IReadOnlyList<CatalogEntry> entriesOfUnit)
    {
        ArgumentNullException.ThrowIfNull(entriesOfUnit);
        var byId = new Dictionary<string, CatalogArtifact>(StringComparer.Ordinal);
        foreach (var entry in entriesOfUnit)
        {
            byId[entry.Artifact.ArtifactId] = entry.Artifact;
        }

        var held = new HashSet<string>(StringComparer.Ordinal);
        foreach (var artifact in byId.Values.Where(a => a.HeldUtc is not null))
        {
            var current = artifact;
            while (current is not null && held.Add(current.ArtifactId))
            {
                current = current.ParentArtifactId is { } parent && byId.TryGetValue(parent, out var next) ? next : null;
            }
        }

        return held;
    }

    public static IReadOnlySet<string> KeptRoots(
        IReadOnlyList<CatalogEntry> roots,
        StorageRetentionPolicy policy,
        DateTimeOffset nowUtc,
        TimeZoneInfo zone)
    {
        ArgumentNullException.ThrowIfNull(roots);
        ArgumentNullException.ThrowIfNull(policy);
        ArgumentNullException.ThrowIfNull(zone);
        var newestFirst = roots
            .OrderByDescending(e => e.Artifact.StartedUtc)
            .ThenByDescending(e => e.Artifact.ArtifactId, StringComparer.Ordinal)
            .ToList();
        var kept = new HashSet<string>(StringComparer.Ordinal);
        if (!policy.IsTiered)
        {
            var cutoff = nowUtc.AddDays(-policy.Days);
            foreach (var (entry, index) in newestFirst.Select((e, i) => (e, i)))
            {
                if (index < Math.Max(0, policy.KeepLastPerUnit) || entry.Artifact.StartedUtc >= cutoff)
                {
                    kept.Add(entry.Artifact.ArtifactId);
                }
            }

            return kept;
        }

        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(nowUtc, zone).DateTime);
        Keep(newestFirst, kept, policy.KeepDaily ?? 0, zone, newest: true, local => local, today, PerDay(policy));
        Keep(newestFirst, kept, policy.KeepWeekly ?? 0, zone, newest: false, WeekStart, WeekStart(today));
        Keep(newestFirst, kept, policy.KeepMonthly ?? 0, zone, newest: false, local => new DateOnly(local.Year, local.Month, 1), new DateOnly(today.Year, today.Month, 1));
        Keep(newestFirst, kept, policy.KeepYearly ?? 0, zone, newest: false, local => new DateOnly(local.Year, 1, 1), new DateOnly(today.Year, 1, 1));
        return kept;
    }

    public static DateOnly WeekStart(DateOnly day)
    {
        var offset = ((int)day.DayOfWeek + 6) % 7;
        return day.AddDays(-offset);
    }

    public static IReadOnlyDictionary<string, string> NewestArtifactPerUnit(IEnumerable<CatalogEntry> committedOfSource)
    {
        ArgumentNullException.ThrowIfNull(committedOfSource);
        return committedOfSource
            .Where(e => e.Copy.State == CopyState.Committed)
            .GroupBy(e => ArtifactNames.UnitKey(e.Artifact), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(
                g => g.Key,
                g => g.OrderByDescending(e => e.Artifact.StartedUtc)
                    .ThenByDescending(e => e.Artifact.ArtifactId, StringComparer.Ordinal)
                    .First().Artifact.ArtifactId,
                StringComparer.OrdinalIgnoreCase);
    }

    public static bool IsLocalFileExpired(DateTimeOffset lastWriteUtc, RetentionOptions retention, DateTimeOffset nowUtc)
    {
        ArgumentNullException.ThrowIfNull(retention);
        return lastWriteUtc < nowUtc.AddDays(-retention.LocalDays);
    }

    private static IEnumerable<CatalogEntry> ExpiredInUnit(
        IReadOnlyList<CatalogEntry> unit,
        Func<CatalogArtifact, StorageRetentionPolicy> policyOf,
        DateTimeOffset nowUtc,
        TimeZoneInfo zone)
    {
        var byId = unit.GroupBy(e => e.Artifact.ArtifactId, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        var rootOf = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var id in byId.Keys)
        {
            rootOf[id] = RootOf(id, byId);
        }

        var roots = byId.Values.Where(e => rootOf[e.Artifact.ArtifactId] == e.Artifact.ArtifactId).ToList();
        var kept = new HashSet<string>(StringComparer.Ordinal);
        foreach (var group in roots.GroupBy(r => policyOf(r.Artifact), ReferenceEqualityComparer.Instance))
        {
            var policy = (StorageRetentionPolicy)group.Key!;
            if (!policy.IsTiered && policy.Days <= 0)
            {
                kept.UnionWith(group.Select(r => r.Artifact.ArtifactId));
                continue;
            }

            kept.UnionWith(KeptRoots([.. group], policy, nowUtc, zone));
        }

        var chains = byId.Values.GroupBy(e => rootOf[e.Artifact.ArtifactId], StringComparer.Ordinal);
        foreach (var chain in chains)
        {
            if (kept.Contains(chain.Key))
            {
                continue;
            }

            var members = chain.ToList();
            if (members.Any(e => e.Copy.RetainUntilUtc is { } until && until > nowUtc))
            {
                continue;
            }

            foreach (var entry in members
                         .OrderByDescending(e => Depth(e.Artifact.ArtifactId, byId))
                         .ThenByDescending(e => e.Artifact.StartedUtc)
                         .ThenByDescending(e => e.Artifact.ArtifactId, StringComparer.Ordinal))
            {
                yield return entry;
            }
        }
    }

    private static string RootOf(string id, Dictionary<string, CatalogEntry> byId)
    {
        var current = id;
        var seen = new HashSet<string>(StringComparer.Ordinal) { current };
        while (byId.TryGetValue(current, out var entry)
               && entry.Artifact.ParentArtifactId is { } parent
               && byId.ContainsKey(parent)
               && seen.Add(parent))
        {
            current = parent;
        }

        return current;
    }

    private static int Depth(string id, Dictionary<string, CatalogEntry> byId)
    {
        var depth = 0;
        var current = id;
        var seen = new HashSet<string>(StringComparer.Ordinal) { current };
        while (byId.TryGetValue(current, out var entry)
               && entry.Artifact.ParentArtifactId is { } parent
               && byId.ContainsKey(parent)
               && seen.Add(parent))
        {
            depth++;
            current = parent;
        }

        return depth;
    }

    private static int PerDay(StorageRetentionPolicy policy) => Math.Max(1, policy.KeepPerDay ?? 1);

    private static bool Take(Dictionary<DateOnly, int> buckets, DateOnly bucket, int perBucket)
    {
        var taken = buckets.GetValueOrDefault(bucket);
        if (taken >= perBucket)
        {
            return false;
        }

        buckets[bucket] = taken + 1;
        return true;
    }

    private static void Keep(
        List<CatalogEntry> newestFirst,
        HashSet<string> kept,
        int count,
        TimeZoneInfo zone,
        bool newest,
        Func<DateOnly, DateOnly> bucketOf,
        DateOnly currentBucket,
        int perBucket = 1)
    {
        if (count <= 0)
        {
            return;
        }

        var buckets = new Dictionary<DateOnly, int>();
        var oldest = currentBucket;
        for (var i = 1; i < count; i++)
        {
            oldest = bucketOf(oldest.AddDays(-1));
        }

        var ordered = newest ? newestFirst : Enumerable.Reverse(newestFirst);
        foreach (var entry in ordered)
        {
            var bucket = bucketOf(DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(entry.Artifact.StartedUtc, zone).DateTime));
            if (bucket < oldest || bucket > currentBucket || !Take(buckets, bucket, perBucket))
            {
                continue;
            }

            kept.Add(entry.Artifact.ArtifactId);
        }
    }
}
