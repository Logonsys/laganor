using Laganor.Core.Catalog;
using Laganor.Core.Tests.Fakes;

namespace Laganor.Core.Tests.Retention;

internal static class RetentionSeed
{
    public static async Task<CatalogArtifact> ArtifactAsync(
        StorageHarness harness,
        string unit,
        int daysAgo,
        string sourceId = "erp",
        params string[] targets)
    {
        var started = harness.Time.GetUtcNow().AddDays(-daysAgo);
        var artifact = new CatalogArtifact
        {
            ArtifactId = ArtifactKeys.NewArtifactId(started),
            SourceId = sourceId,
            EngineId = FakeEngine.ServerWritesId,
            Unit = unit,
            StartedUtc = started,
            FinishedUtc = started.AddMinutes(1),
            PlaintextSize = 4,
            PlaintextSha256 = new string('A', 64),
            Encrypted = true,
            Parts = [new ArtifactPart($"{unit}.bak", 4, new string('A', 64))],
        };
        await harness.Catalog.UpsertArtifactAsync(artifact);
        foreach (var target in targets)
        {
            var folder = ArtifactKeys.Folder(sourceId, unit, artifact.ArtifactId);
            var dataKey = ArtifactKeys.DataKey(folder, $"{unit}.bak", encrypted: true);
            var manifestKey = ArtifactKeys.ManifestKey(folder, encrypted: true);
            var bucket = harness.Bucket(target);
            bucket.Set(dataKey, [1, 2, 3], started);
            bucket.Set(manifestKey, [4, 5, 6], started);
            await harness.Catalog.UpsertCopyAsync(new CatalogCopy
            {
                ArtifactId = artifact.ArtifactId,
                TargetId = target,
                State = CopyState.Committed,
                ManifestKey = manifestKey,
                DataObjectKey = dataKey,
                CiphertextSize = 3,
                CiphertextSha256 = new string('B', 64),
                Parts = [new CopyPart($"{unit}.bak", dataKey, 3, new string('B', 64))],
                CreatedUtc = started,
                CommittedUtc = started,
                StateChangedUtc = started,
            });
        }

        return artifact;
    }
}
