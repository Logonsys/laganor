using Laganor.Core.Catalog;
using Laganor.Core.Engines;

namespace Laganor.Core.Backup;

public sealed record HeldLog(CatalogArtifact Artifact, string Path, IReadOnlyList<CatalogCopy> Copies)
{
    public bool Superseded { get; init; }
}

public static class HeldLogs
{
    public static async Task<IReadOnlyList<HeldLog>> FindAsync(
        IBackupCatalog catalog,
        string? sourceId,
        string directory,
        IReadOnlyCollection<string> knownExtensions,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(knownExtensions);
        var files = Directory.Exists(directory)
            ? new DirectoryInfo(directory).EnumerateFiles().Where(f => IsStagedBackup(f.Name, knownExtensions)).ToDictionary(f => f.Name, StringComparer.Ordinal)
            : [];
        if (files.Count == 0)
        {
            return [];
        }

        var entries = await catalog.ListAsync(new CatalogQuery { SourceId = sourceId }, cancellationToken).ConfigureAwait(false);
        var newestFull = entries
            .Where(e => e.Copy.State == CopyState.Committed && ArtifactNames.KindOf(e.Artifact.BackupKind) == BackupKind.Full)
            .GroupBy(e => ArtifactNames.UnitKey(e.Artifact), StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.Max(e => e.Artifact.StartedUtc), StringComparer.Ordinal);
        var held = new List<HeldLog>();
        foreach (var copies in entries.GroupBy(e => e.Artifact.ArtifactId, StringComparer.Ordinal))
        {
            var artifact = copies.First().Artifact;
            if (ArtifactNames.KindOf(artifact.BackupKind) == BackupKind.Log
                && copies.All(e => IsUnstored(e.Copy))
                && artifact.Parts is [var part]
                && files.TryGetValue(part.Name, out var file)
                && file.Length == part.PlaintextSize)
            {
                held.Add(new HeldLog(artifact, file.FullName, [.. copies.Select(e => e.Copy)])
                {
                    Superseded = newestFull.TryGetValue(ArtifactNames.UnitKey(artifact), out var full) && full > artifact.StartedUtc,
                });
            }
        }

        return [.. held.OrderBy(h => h.Artifact.StartedUtc).ThenBy(h => h.Artifact.ArtifactId, StringComparer.Ordinal)];
    }

    public static bool IsUnstored(CatalogCopy copy)
    {
        ArgumentNullException.ThrowIfNull(copy);
        return copy.State is CopyState.Failed or CopyState.Uploading;
    }

    public static bool IsStagedBackup(string fileName, IReadOnlyCollection<string> knownExtensions)
        => BackupFileName.IsBackupFile(ContentCompression.DecodedName(fileName), knownExtensions);
}
