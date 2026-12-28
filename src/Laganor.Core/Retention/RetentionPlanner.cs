using Laganor.Core.Catalog;
using Laganor.Core.Chains;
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
        ArgumentNullException.ThrowIfNull(policy);
        return Explain(committedOfUnitOnTarget, _ => policy, nowUtc, zone);
    }

    public static IReadOnlyDictionary<string, IReadOnlyList<RetentionReason>> Explain(
        IEnumerable<CatalogEntry> committedOfUnitOnTarget,
        Func<CatalogArtifact, StorageRetentionPolicy> policyOf,
        DateTimeOffset nowUtc,
        TimeZoneInfo zone,
        BackupChains? chains = null)
    {
        ArgumentNullException.ThrowIfNull(committedOfUnitOnTarget);
        ArgumentNullException.ThrowIfNull(policyOf);
        ArgumentNullException.ThrowIfNull(zone);
        var newestFirst = committedOfUnitOnTarget
            .Where(e => e.Copy.State == CopyState.Committed)
            .GroupBy(e => e.Artifact.ArtifactId, StringComparer.Ordinal)
            .Select(g => g.First())
            .OrderByDescending(e => e.Artifact.StartedUtc)
            .ThenByDescending(e => e.Artifact.ArtifactId, StringComparer.Ordinal)
            .ToList();
        chains ??= BackupChains.Of(newestFirst);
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

        foreach (var group in newestFirst.GroupBy<CatalogEntry, object>(e => policyOf(e.Artifact), ReferenceEqualityComparer.Instance))
        {
            ApplyPolicy([.. group], (StorageRetentionPolicy)group.Key, chains, nowUtc, zone, Add);
        }

        KeepChainsTogether(newestFirst, chains, reasons, Add);
        return reasons.ToDictionary(p => p.Key, p => (IReadOnlyList<RetentionReason>)p.Value, StringComparer.Ordinal);
    }

    private static void ApplyPolicy(
        List<CatalogEntry> newestFirst,
        StorageRetentionPolicy policy,
        BackupChains chains,
        DateTimeOffset nowUtc,
        TimeZoneInfo zone,
        Action<string, RetentionRule, DateTimeOffset?> add)
    {
        if (policy.IsTiered)
        {
            var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(nowUtc, zone).DateTime);
            var perDay = Math.Max(1, policy.KeepPerDay ?? 1);
            IEnumerable<CatalogEntry> NewestOf(List<CatalogEntry> day) => day.Take(perDay).Union(day.Where(StartsChain).Take(perDay));
            IEnumerable<CatalogEntry> FirstOf(List<CatalogEntry> bucket) => [bucket.FindLast(StartsChain) ?? bucket[^1]];
            AddTier(newestFirst, policy.KeepDaily ?? 0, zone, local => local, today, (b, n) => b.AddDays(n), RetentionRule.Daily, NewestOf, add);
            AddTier(newestFirst, policy.KeepWeekly ?? 0, zone, WeekStart, WeekStart(today), (b, n) => b.AddDays(7 * n), RetentionRule.Weekly, FirstOf, add);
            AddTier(newestFirst, policy.KeepMonthly ?? 0, zone, local => new DateOnly(local.Year, local.Month, 1), new DateOnly(today.Year, today.Month, 1), (b, n) => b.AddMonths(n), RetentionRule.Monthly, FirstOf, add);
            AddTier(newestFirst, policy.KeepYearly ?? 0, zone, local => new DateOnly(local.Year, 1, 1), new DateOnly(today.Year, 1, 1), (b, n) => b.AddYears(n), RetentionRule.Yearly, FirstOf, add);
            return;
        }

        if (policy.Days <= 0)
        {
            newestFirst.ForEach(e => add(e.Artifact.ArtifactId, RetentionRule.KeepForever, null));
            return;
        }

        foreach (var chain in newestFirst
                     .GroupBy(e => chains.BaseOf(e.Artifact.ArtifactId), StringComparer.Ordinal)
                     .Select(g => (Entries: g, Start: g.FirstOrDefault(StartsChain) ?? g.Last()))
                     .OrderByDescending(c => c.Start.Artifact.StartedUtc)
                     .ThenByDescending(c => c.Start.Artifact.ArtifactId, StringComparer.Ordinal)
                     .Take(Math.Max(0, policy.KeepLastPerUnit)))
        {
            add(chain.Start.Artifact.ArtifactId, RetentionRule.KeepLast, null);
        }

        foreach (var entry in newestFirst)
        {
            var until = entry.Artifact.StartedUtc.AddDays(policy.Days);
            if (until >= nowUtc)
            {
                add(entry.Artifact.ArtifactId, RetentionRule.Days, until);
            }
        }

        bool StartsChain(CatalogEntry entry) => chains.BaseOf(entry.Artifact.ArtifactId) == entry.Artifact.ArtifactId;
    }

    private static void KeepChainsTogether(
        List<CatalogEntry> entries,
        BackupChains chains,
        Dictionary<string, List<RetentionReason>> reasons,
        Action<string, RetentionRule, DateTimeOffset?> add)
    {
        foreach (var chain in entries.GroupBy(e => chains.BaseOf(e.Artifact.ArtifactId), StringComparer.Ordinal))
        {
            var ids = chain.Select(e => e.Artifact.ArtifactId).ToList();
            var kept = ids.SelectMany(id => reasons.GetValueOrDefault(id) ?? []).ToList();
            if (kept.Count > 0)
            {
                DateTimeOffset? until = kept.Any(r => r.UntilUtc is null) ? null : kept.Max(r => r.UntilUtc);
                foreach (var id in ids.Where(id => !KeptUntil(reasons, id, until)))
                {
                    add(id, RetentionRule.Chain, until);
                }
            }

            foreach (var held in chain.Where(e => e.Artifact.HeldUtc is not null).Select(e => e.Artifact.ArtifactId))
            {
                add(held, RetentionRule.Hold, null);
                var needs = chains.NeedsOf(held);
                foreach (var id in ids.Where(id => needs.Contains(id) && !KeptUntil(reasons, id, null)))
                {
                    add(id, RetentionRule.Chain, null);
                }
            }
        }
    }

    private static bool KeptUntil(Dictionary<string, List<RetentionReason>> reasons, string id, DateTimeOffset? until)
        => reasons.TryGetValue(id, out var own) && own.Any(r => r.UntilUtc is null || r.UntilUtc >= until);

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

    private static void AddTier(
        List<CatalogEntry> newestFirst,
        int count,
        TimeZoneInfo zone,
        Func<DateOnly, DateOnly> bucketOf,
        DateOnly currentBucket,
        Func<DateOnly, int, DateOnly> advance,
        RetentionRule rule,
        Func<List<CatalogEntry>, IEnumerable<CatalogEntry>> choose,
        Action<string, RetentionRule, DateTimeOffset?> add)
    {
        if (count <= 0)
        {
            return;
        }

        var oldest = currentBucket;
        for (var i = 1; i < count; i++)
        {
            oldest = bucketOf(oldest.AddDays(-1));
        }

        foreach (var bucket in newestFirst
                     .GroupBy(e => bucketOf(DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(e.Artifact.StartedUtc, zone).DateTime)))
                     .Where(g => g.Key >= oldest && g.Key <= currentBucket))
        {
            var until = StartOfDay(advance(bucket.Key, count), zone);
            foreach (var entry in choose([.. bucket]))
            {
                add(entry.Artifact.ArtifactId, rule, until);
            }
        }
    }

    public static IReadOnlyList<CatalogEntry> SelectExpiredCopies(
        IEnumerable<CatalogEntry> committedOnTarget,
        StorageRetentionPolicy policy,
        DateTimeOffset nowUtc,
        TimeZoneInfo? zone = null)
    {
        ArgumentNullException.ThrowIfNull(policy);
        return [.. SelectExpiredChains(committedOnTarget, _ => policy, nowUtc, zone ?? TimeZoneInfo.Utc).SelectMany(chain => chain)];
    }

    public static IReadOnlyList<IReadOnlyList<CatalogEntry>> SelectExpiredChains(
        IEnumerable<CatalogEntry> committedOnTarget,
        Func<CatalogArtifact, StorageRetentionPolicy> policyOf,
        DateTimeOffset nowUtc,
        TimeZoneInfo zone,
        BackupChains? chains = null)
    {
        ArgumentNullException.ThrowIfNull(committedOnTarget);
        ArgumentNullException.ThrowIfNull(policyOf);
        ArgumentNullException.ThrowIfNull(zone);
        var committed = committedOnTarget.Where(e => e.Copy.State == CopyState.Committed).ToList();
        chains ??= BackupChains.Of(committed);
        var expired = new List<IReadOnlyList<CatalogEntry>>();
        foreach (var unit in committed.GroupBy(e => ArtifactNames.UnitKey(e.Artifact), StringComparer.Ordinal))
        {
            var reasons = Explain(unit, policyOf, nowUtc, zone, chains);
            foreach (var chain in unit.GroupBy(e => chains.BaseOf(e.Artifact.ArtifactId), StringComparer.Ordinal))
            {
                if (chain.Any(e => e.Copy.RetainUntilUtc is { } until && until > nowUtc))
                {
                    continue;
                }

                var members = chain
                    .Where(e => !reasons.ContainsKey(e.Artifact.ArtifactId))
                    .OrderByDescending(e => chains.DepthOf(e.Artifact.ArtifactId))
                    .ThenByDescending(e => e.Artifact.StartedUtc)
                    .ThenByDescending(e => e.Artifact.ArtifactId, StringComparer.Ordinal)
                    .ToList();
                if (members.Count > 0)
                {
                    expired.Add(members);
                }
            }
        }

        return expired;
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
            .GroupBy(e => ArtifactNames.UnitKey(e.Artifact), StringComparer.Ordinal)
            .ToDictionary(
                g => g.Key,
                g => g.OrderByDescending(e => e.Artifact.StartedUtc)
                    .ThenByDescending(e => e.Artifact.ArtifactId, StringComparer.Ordinal)
                    .First().Artifact.ArtifactId,
                StringComparer.Ordinal);
    }

    public static bool IsLocalFileExpired(DateTimeOffset lastWriteUtc, RetentionOptions retention, DateTimeOffset nowUtc)
    {
        ArgumentNullException.ThrowIfNull(retention);
        return lastWriteUtc < nowUtc.AddDays(-retention.LocalDays);
    }
}
