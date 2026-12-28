using Laganor.Core.Catalog;
using Laganor.Core.Engines;

namespace Laganor.Core.Chains;

public sealed class BackupChains
{
    private readonly Dictionary<string, CatalogArtifact> _known = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _bases = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _depths = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ChainArtifact> _parsed = new(StringComparer.Ordinal);

    private BackupChains()
    {
    }

    public static BackupChains Of(IEnumerable<CatalogEntry> entries, IDatabaseEngineRegistry engines)
    {
        ArgumentNullException.ThrowIfNull(engines);
        return Of(entries, artifact => engines.TryResolve(artifact.EngineId, out var engine) ? engine.Chain : null);
    }

    public static BackupChains Of(IEnumerable<CatalogEntry> entries, Func<CatalogArtifact, IEngineChain?>? chainOf = null)
    {
        ArgumentNullException.ThrowIfNull(entries);
        var chains = new BackupChains();
        var stored = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in entries)
        {
            chains._known[entry.Artifact.ArtifactId] = entry.Artifact;
            if (entry.Copy.State == CopyState.Committed)
            {
                stored.Add(entry.Artifact.ArtifactId);
            }
        }

        foreach (var unit in chains._known.Values.GroupBy(ArtifactNames.UnitKey, StringComparer.Ordinal))
        {
            var fulls = unit
                .Where(a => a.ParentArtifactId is null && KindOf(a) == BackupKind.Full && stored.Contains(a.ArtifactId))
                .OrderByDescending(a => a.StartedUtc)
                .ToList();
            foreach (var artifact in unit)
            {
                chains.Place(artifact, fulls, chainOf);
            }
        }

        return chains;
    }

    public string BaseOf(string artifactId) => _bases.GetValueOrDefault(artifactId, artifactId);

    public int DepthOf(string artifactId) => _depths.GetValueOrDefault(artifactId);

    public IReadOnlySet<string> NeedsOf(string artifactId)
    {
        var start = BaseOf(artifactId);
        var needs = new HashSet<string>(StringComparer.Ordinal);
        for (var current = artifactId; BaseOf(current) == start && needs.Add(current);)
        {
            if (!_known.TryGetValue(current, out var artifact) || artifact.ParentArtifactId is not { } parent || !_known.ContainsKey(parent))
            {
                break;
            }

            current = parent;
        }

        needs.Add(start);
        return needs;
    }

    public IReadOnlyList<CatalogArtifact> DependentsOf(string artifactId)
    {
        var start = BaseOf(artifactId);
        var others = _known.Values.Where(a => a.ArtifactId != artifactId && BaseOf(a.ArtifactId) == start).ToList();
        if (artifactId == start)
        {
            return others;
        }

        var children = others.Where(a => a.ParentArtifactId is not null).ToLookup(a => a.ParentArtifactId!, StringComparer.Ordinal);
        var dependents = new List<CatalogArtifact>();
        var seen = new HashSet<string>(StringComparer.Ordinal) { artifactId };
        var open = new Queue<string>([artifactId]);
        while (open.TryDequeue(out var current))
        {
            foreach (var child in children[current].Where(c => seen.Add(c.ArtifactId)))
            {
                dependents.Add(child);
                open.Enqueue(child.ArtifactId);
            }
        }

        return dependents;
    }

    private static BackupKind KindOf(CatalogArtifact artifact) => ArtifactNames.KindOf(artifact.BackupKind);

    private CatalogArtifact? ParentOf(CatalogArtifact artifact)
        => artifact.ParentArtifactId is { } parent ? _known.GetValueOrDefault(parent) : null;

    private void Place(CatalogArtifact artifact, List<CatalogArtifact> fulls, Func<CatalogArtifact, IEngineChain?>? chainOf)
    {
        var path = new Stack<CatalogArtifact>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (var current = artifact; current is not null && !_bases.ContainsKey(current.ArtifactId) && seen.Add(current.ArtifactId); current = ParentOf(current))
        {
            path.Push(current);
        }

        while (path.TryPop(out var next))
        {
            var parent = ParentOf(next);
            var inherited = parent is null ? null : _bases.GetValueOrDefault(parent.ArtifactId);
            _depths[next.ArtifactId] = inherited is null ? 0 : _depths[parent!.ArtifactId] + 1;
            _bases[next.ArtifactId] = NewerFull(next, inherited, fulls, chainOf) ?? inherited ?? next.ArtifactId;
        }
    }

    private string? NewerFull(CatalogArtifact log, string? inherited, List<CatalogArtifact> fulls, Func<CatalogArtifact, IEngineChain?>? chainOf)
    {
        if (KindOf(log) != BackupKind.Log || chainOf?.Invoke(log) is not { } chain)
        {
            return null;
        }

        var since = inherited is null ? DateTimeOffset.MinValue : _known[inherited].StartedUtc;
        foreach (var full in fulls.SkipWhile(f => f.StartedUtc >= log.StartedUtc).TakeWhile(f => f.StartedUtc > since))
        {
            if (chain.FitLog(Parsed(full), Parsed(log)) == LogFit.Continues)
            {
                return full.ArtifactId;
            }
        }

        return null;
    }

    private ChainArtifact Parsed(CatalogArtifact artifact)
    {
        if (!_parsed.TryGetValue(artifact.ArtifactId, out var parsed))
        {
            parsed = ChainArtifact.From(artifact);
            _parsed[artifact.ArtifactId] = parsed;
        }

        return parsed;
    }
}
