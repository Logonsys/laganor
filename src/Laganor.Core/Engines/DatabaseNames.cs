namespace Laganor.Core.Engines;

public static class DatabaseNames
{
    public static IReadOnlySet<string> Resolve(IEnumerable<string> wanted, IEnumerable<string> existing)
    {
        ArgumentNullException.ThrowIfNull(wanted);
        ArgumentNullException.ThrowIfNull(existing);
        var names = existing.ToHashSet(StringComparer.Ordinal);
        var anyCase = names.ToLookup(n => n, StringComparer.OrdinalIgnoreCase);
        return wanted.SelectMany(w => names.Contains(w) ? [w] : anyCase[w]).ToHashSet(StringComparer.Ordinal);
    }
}
