using Laganor.Core.Catalog;
using Laganor.Core.Configuration;
using Laganor.Core.Storage;

namespace Laganor.Core.Retention;

public static class RetentionPolicies
{
    public static Func<CatalogArtifact, StorageRetentionPolicy> For(ServerProfile? server, string targetId, StorageRetentionPolicy targetPolicy)
    {
        ArgumentNullException.ThrowIfNull(targetId);
        ArgumentNullException.ThrowIfNull(targetPolicy);
        var overrides = new Dictionary<string, StorageRetentionPolicy>(StringComparer.Ordinal);
        foreach (var job in server?.Jobs ?? [])
        {
            if (job.TargetFor(targetId)?.Retention is { } policy)
            {
                overrides[job.Id] = policy;
            }
        }

        return artifact => artifact.JobId is { } jobId && overrides.TryGetValue(jobId, out var policy) ? policy : targetPolicy;
    }
}
