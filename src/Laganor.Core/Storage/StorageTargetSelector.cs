using Laganor.Core.Configuration;

namespace Laganor.Core.Storage;

public sealed record SkippedTarget(string TargetId, string Code);

public sealed record TargetSelection(IReadOnlyList<StorageTarget> Usable, IReadOnlyList<SkippedTarget> Skipped)
{
    public string Describe()
        => Skipped.Count == 0
            ? "no storage target is configured"
            : string.Join(", ", Skipped.Select(s => $"{s.TargetId} ({s.Code})"));
}

public static class StorageTargetSelector
{
    public static async Task<TargetSelection> SelectAsync(
        ServerProfile source,
        IStorageTargetStore store,
        IStorageProviderRegistry registry,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(registry);

        var all = await store.ListAsync(cancellationToken).ConfigureAwait(false);
        var usable = new List<StorageTarget>();
        var skipped = new List<SkippedTarget>();
        var requested = source.StorageTargets is { Count: > 0 } ids
            ? ids.Distinct(StringComparer.Ordinal).ToList()
            : null;

        if (requested is null)
        {
            foreach (var target in all.Where(t => t.Enabled).OrderBy(t => t.Id, StringComparer.Ordinal))
            {
                Classify(target, registry, usable, skipped);
            }

            return new TargetSelection(usable, skipped);
        }

        foreach (var id in requested)
        {
            var target = all.FirstOrDefault(t => string.Equals(t.Id, id, StringComparison.Ordinal));
            if (target is null)
            {
                skipped.Add(new SkippedTarget(id, StorageErrorCodes.TargetNotFound));
            }
            else if (!target.Enabled)
            {
                skipped.Add(new SkippedTarget(id, StorageErrorCodes.TargetDisabled));
            }
            else
            {
                Classify(target, registry, usable, skipped);
            }
        }

        return new TargetSelection(usable, skipped);
    }

    private static void Classify(
        StorageTarget target,
        IStorageProviderRegistry registry,
        List<StorageTarget> usable,
        List<SkippedTarget> skipped)
    {
        if (registry.Validate(target).FirstOrDefault(d => d.IsError) is { } first)
        {
            skipped.Add(new SkippedTarget(target.Id, first.Code));
        }
        else
        {
            usable.Add(target);
        }
    }
}
