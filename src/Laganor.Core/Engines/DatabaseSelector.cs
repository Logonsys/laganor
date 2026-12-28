using Laganor.Core.Configuration;

namespace Laganor.Core.Engines;

public static class DatabaseSelector
{
    public static IReadOnlyList<DatabaseInfo> Apply(DatabaseSelectionOptions selection, IEnumerable<DatabaseInfo> all)
    {
        ArgumentNullException.ThrowIfNull(selection);
        ArgumentNullException.ThrowIfNull(all);

        var listed = all.ToList();
        IEnumerable<DatabaseInfo> candidates = listed;

        if (selection.Mode == DatabaseSelectionMode.ExplicitList)
        {
            var include = DatabaseNames.Resolve(selection.Include, listed.Select(d => d.Name));
            candidates = candidates.Where(d => d.Unit != BackupUnit.Database || include.Contains(d.Name));
        }
        else if (!selection.IncludeSystemDatabases)
        {
            candidates = candidates.Where(d => d.Unit != BackupUnit.Database || !d.IsSystem);
        }

        if (selection.Exclude.Count > 0)
        {
            var exclude = DatabaseNames.Resolve(selection.Exclude, listed.Select(d => d.Name));
            candidates = candidates.Where(d => !exclude.Contains(d.Name));
        }

        return [.. candidates.OrderBy(d => d.Name, StringComparer.OrdinalIgnoreCase).ThenBy(d => d.Name, StringComparer.Ordinal)];
    }
}
