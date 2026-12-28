using Laganor.Core.Catalog;
using Laganor.Core.Chains;
using Laganor.Core.Configuration;
using Laganor.Core.Engines;
using Laganor.Core.Retention;
using Laganor.Core.Scheduling;
using Laganor.Core.Storage;
using Laganor.Persistence.Targets;

namespace Laganor.Server.Api;

public sealed class RetentionStandings
{
    private readonly Dictionary<string, StorageTarget> _targets;
    private readonly ServerProfile? _source;
    private readonly StorageRetentionPolicy _defaults;
    private readonly TimeZoneInfo _zone;
    private readonly IReadOnlyDictionary<string, string> _newest;
    private readonly Dictionary<string, RetentionPlan> _plans = new(StringComparer.Ordinal);
    private readonly Dictionary<(string Target, string Unit), IReadOnlyDictionary<string, IReadOnlyList<RetentionReason>>> _explained = [];

    public RetentionStandings(
        IReadOnlyList<CatalogEntry> entries,
        IReadOnlyList<StorageTarget> targets,
        IDatabaseEngineRegistry engines,
        ServerProfile? source,
        StorageRetentionPolicy defaults,
        TimeZoneInfo zone,
        DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(entries);
        ArgumentNullException.ThrowIfNull(targets);
        Committed = [.. entries.Where(e => e.Copy.State == CopyState.Committed)];
        Chains = BackupChains.Of(entries, engines);
        _targets = targets.ToDictionary(t => t.Id, StringComparer.Ordinal);
        _source = source;
        _defaults = defaults;
        _zone = zone;
        Now = now;
        _newest = RetentionPlanner.NewestArtifactPerUnit(Committed);
    }

    public DateTimeOffset Now { get; }

    public IReadOnlyList<CatalogEntry> Committed { get; }

    public BackupChains Chains { get; }

    public static async Task<RetentionStandings> CreateAsync(
        string sourceId,
        IBackupCatalog catalog,
        IStorageTargetRepository targets,
        IDatabaseEngineRegistry engines,
        LaganorOptions options,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(targets);
        ArgumentNullException.ThrowIfNull(options);
        var entries = await catalog.ListAsync(new CatalogQuery { SourceId = sourceId, States = RetentionService.LinkedStates }, cancellationToken).ConfigureAwait(false);
        var stored = await targets.ListStoredAsync(cancellationToken).ConfigureAwait(false);
        return new RetentionStandings(
            entries,
            stored.Select(t => t.Target).ToList(),
            engines,
            options.Servers.FirstOrDefault(s => string.Equals(s.Id, sourceId, StringComparison.Ordinal)),
            StorageRetentionPolicy.From(options.Retention),
            ScheduleHelper.ResolveTimeZone(options.Schedule.TimeZone),
            now);
    }

    public string? TargetName(string targetId) => _targets.GetValueOrDefault(targetId)?.DisplayName;

    public RetentionStandingDto Standing(CatalogArtifact artifact, CatalogCopy copy)
    {
        ArgumentNullException.ThrowIfNull(artifact);
        ArgumentNullException.ThrowIfNull(copy);
        var unit = ArtifactNames.UnitKey(artifact);
        var key = (copy.TargetId, unit);
        if (!_explained.TryGetValue(key, out var explained))
        {
            explained = RetentionPlanner.Explain(
                Committed.Where(e => e.Copy.TargetId == copy.TargetId && string.Equals(ArtifactNames.UnitKey(e.Artifact), unit, StringComparison.Ordinal)),
                PolicyOf(copy.TargetId),
                Now,
                _zone,
                Chains);
            _explained[key] = explained;
        }

        var reasons = explained.GetValueOrDefault(artifact.ArtifactId) ?? [];
        var newest = _newest.TryGetValue(unit, out var newestId) && string.Equals(newestId, artifact.ArtifactId, StringComparison.Ordinal);
        if (reasons.Count == 0 && PlanOf(unit).KeptForDependents.TryGetValue((artifact.ArtifactId, copy.TargetId), out var until))
        {
            reasons = [new RetentionReason(RetentionRule.Chain, until)];
        }

        var rules = reasons.Select(r => new RetentionReasonDto(r.Rule, r.UntilUtc)).ToList();
        DateTimeOffset? expires = rules.Count > 0 && rules.All(r => r.UntilUtc is not null) ? rules.Max(r => r.UntilUtc) : null;
        if (expires is not null && copy.RetainUntilUtc is { } locked && locked > expires)
        {
            expires = locked;
        }

        return new RetentionStandingDto(rules, newest, rules.Count == 0, expires);
    }

    private Func<CatalogArtifact, StorageRetentionPolicy> PolicyOf(string targetId)
        => RetentionPolicies.For(_source, targetId, _targets.GetValueOrDefault(targetId)?.Retention ?? _defaults);

    private RetentionPlan PlanOf(string unit)
    {
        if (!_plans.TryGetValue(unit, out var plan))
        {
            plan = new RetentionPlan(
                Committed.Where(e => string.Equals(ArtifactNames.UnitKey(e.Artifact), unit, StringComparison.Ordinal)),
                _targets.Values.Where(t => t.Enabled).Select(t => new RetentionTarget(t.Id, PolicyOf(t.Id))),
                Chains,
                Now,
                _zone);
            _plans[unit] = plan;
        }

        return plan;
    }
}
