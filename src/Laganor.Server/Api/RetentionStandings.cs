using Laganor.Core.Catalog;
using Laganor.Core.Configuration;
using Laganor.Core.Retention;
using Laganor.Core.Scheduling;
using Laganor.Core.Storage;
using Laganor.Persistence.Targets;

namespace Laganor.Server.Api;

public sealed class RetentionStandings
{
    private readonly IReadOnlyList<CatalogEntry> _committed;
    private readonly Dictionary<string, StorageTarget> _targets;
    private readonly StorageRetentionPolicy _defaults;
    private readonly TimeZoneInfo _zone;
    private readonly IReadOnlyDictionary<string, string> _newest;
    private readonly Dictionary<(string Target, string Unit), IReadOnlyDictionary<string, IReadOnlyList<RetentionReason>>> _explained = [];

    public RetentionStandings(IReadOnlyList<CatalogEntry> committed, IReadOnlyList<StorageTarget> targets, StorageRetentionPolicy defaults, TimeZoneInfo zone, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(committed);
        ArgumentNullException.ThrowIfNull(targets);
        _committed = committed;
        _targets = targets.ToDictionary(t => t.Id, StringComparer.Ordinal);
        _defaults = defaults;
        _zone = zone;
        Now = now;
        _newest = RetentionPlanner.NewestArtifactPerUnit(committed);
    }

    public DateTimeOffset Now { get; }

    public IReadOnlyList<CatalogEntry> Committed => _committed;

    public static async Task<RetentionStandings> CreateAsync(
        string sourceId,
        IBackupCatalog catalog,
        IStorageTargetRepository targets,
        LaganorOptions options,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(targets);
        ArgumentNullException.ThrowIfNull(options);
        var committed = await catalog.ListAsync(new CatalogQuery { SourceId = sourceId, States = [CopyState.Committed] }, cancellationToken).ConfigureAwait(false);
        var stored = await targets.ListStoredAsync(cancellationToken).ConfigureAwait(false);
        return new RetentionStandings(
            committed,
            stored.Select(t => t.Target).ToList(),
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
        var key = (copy.TargetId, unit.ToUpperInvariant());
        if (!_explained.TryGetValue(key, out var explained))
        {
            var policy = _targets.GetValueOrDefault(copy.TargetId)?.Retention ?? _defaults;
            explained = RetentionPlanner.Explain(
                _committed.Where(e => e.Copy.TargetId == copy.TargetId && string.Equals(ArtifactNames.UnitKey(e.Artifact), unit, StringComparison.OrdinalIgnoreCase)),
                policy,
                Now,
                _zone);
            _explained[key] = explained;
        }

        var reasons = explained.GetValueOrDefault(artifact.ArtifactId) ?? [];
        var newest = _newest.TryGetValue(unit, out var newestId) && string.Equals(newestId, artifact.ArtifactId, StringComparison.Ordinal);
        var rules = reasons.Select(r => new RetentionReasonDto(r.Rule, r.UntilUtc)).ToList();
        DateTimeOffset? expires = rules.Count > 0 && rules.All(r => r.UntilUtc is not null) ? rules.Max(r => r.UntilUtc) : null;
        if (expires is not null && copy.RetainUntilUtc is { } locked && locked > expires)
        {
            expires = locked;
        }

        return new RetentionStandingDto(rules, newest, rules.Count == 0, expires);
    }
}
