using Laganor.Core.Catalog;
using Laganor.Core.Engines;

namespace Laganor.Core.Chains;

public static class ChainUnits
{
    public static IReadOnlyDictionary<string, IReadOnlyList<ChainEntry>> ForDatabases(IEnumerable<CatalogEntry> entries, IEngineChain? chain)
    {
        ArgumentNullException.ThrowIfNull(entries);
        var all = entries.ToList();
        var units = all
            .Where(e => e.Artifact.UnitKind == ArtifactNames.DatabaseUnit)
            .GroupBy(e => e.Artifact.Unit, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => ChainEntry.Group(g), StringComparer.Ordinal);
        var instance = ChainEntry.Group(all.Where(e => e.Artifact.UnitKind == ArtifactNames.InstanceUnit));
        if (instance.Count == 0 || chain is null)
        {
            return units;
        }

        var contents = instance
            .Where(e => e.Kind == BackupKind.Full)
            .ToDictionary(e => e.Artifact.ArtifactId, e => chain.DatabasesIn(ChainArtifact.From(e.Artifact)) ?? [], StringComparer.Ordinal);
        foreach (var database in contents.Values.SelectMany(d => d).Distinct(StringComparer.Ordinal))
        {
            var own = units.TryGetValue(database, out var existing) ? existing : [];
            var cluster = instance.Where(e => e.Kind != BackupKind.Full || contents[e.Artifact.ArtifactId].Contains(database, StringComparer.Ordinal));
            units[database] = [.. own.Concat(cluster).OrderBy(e => e.Artifact.StartedUtc).ThenBy(e => e.Artifact.ArtifactId, StringComparer.Ordinal)];
        }

        return units;
    }
}
