using Laganor.Core.Configuration;

namespace Laganor.Core.Engines;

public static class DatabaseSelector
{
    public static IReadOnlyList<DatabaseInfo> Apply(DatabaseSelectionOptions selection, IEnumerable<DatabaseInfo> all)
    {
        ArgumentNullException.ThrowIfNull(selection);
        ArgumentNullException.ThrowIfNull(all);

        var candidates = all;

        if (selection.Mode == DatabaseSelectionMode.ExplicitList)
        {
            var include = new HashSet<string>(selection.Include, StringComparer.OrdinalIgnoreCase);
            candidates = candidates.Where(d => d.Unit != BackupUnit.Database || include.Contains(d.Name));
        }
        else if (!selection.IncludeSystemDatabases)
        {
            candidates = candidates.Where(d => d.Unit != BackupUnit.Database || !d.IsSystem);
        }

        if (selection.Exclude.Count > 0)
        {
            var exclude = new HashSet<string>(selection.Exclude, StringComparer.OrdinalIgnoreCase);
            candidates = candidates.Where(d => !exclude.Contains(d.Name));
        }

        return [.. candidates.OrderBy(d => d.Name, StringComparer.OrdinalIgnoreCase)];
    }
}
