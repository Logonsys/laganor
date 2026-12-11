namespace Laganor.Core.Configuration;

public enum DatabaseSelectionMode
{
    AllUserDatabases,
    ExplicitList,
}

public sealed class DatabaseSelectionOptions
{
    public DatabaseSelectionMode Mode { get; set; } = DatabaseSelectionMode.AllUserDatabases;

    public List<string> Include { get; set; } = [];

    public List<string> Exclude { get; set; } = [];

    public bool IncludeSystemDatabases { get; set; }

    public DatabaseSelectionOptions Clone() => new()
    {
        Mode = Mode,
        Include = [.. Include],
        Exclude = [.. Exclude],
        IncludeSystemDatabases = IncludeSystemDatabases,
    };
}
