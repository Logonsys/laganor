using Laganor.Core.Configuration;
using Laganor.Core.Engines;
using Xunit;

namespace Laganor.Core.Tests.Engines;

public sealed class DatabaseSelectorTests
{
    private static readonly DatabaseInfo[] _all =
    [
        new("master", 1, IsOnline: true, IsSystem: true),
        new("model", 1, IsOnline: true, IsSystem: true),
        new("msdb", 1, IsOnline: true, IsSystem: true),
        new("Sales", 1, IsOnline: true, IsSystem: false),
        new("archive", 1, IsOnline: false, IsSystem: false, State: "OFFLINE"),
        new("Hr", 1, IsOnline: true, IsSystem: false),
    ];

    private static IEnumerable<string> Names(DatabaseSelectionOptions selection)
        => DatabaseSelector.Apply(selection, _all).Select(d => d.Name);

    [Fact]
    public void UnitsOtherThanDatabasesPassTheSystemAndExplicitListFiltersButNotTheExcludeList()
    {
        DatabaseInfo[] units = [.. _all, new("@globals", 0, IsOnline: true, IsSystem: true) { Unit = BackupUnit.Globals }];

        Assert.Contains("@globals", DatabaseSelector.Apply(new DatabaseSelectionOptions(), units).Select(d => d.Name));
        Assert.Equal(
            ["@globals", "Sales"],
            DatabaseSelector.Apply(new DatabaseSelectionOptions { Mode = DatabaseSelectionMode.ExplicitList, Include = ["Sales"] }, units).Select(d => d.Name));
        Assert.DoesNotContain("@globals", DatabaseSelector.Apply(new DatabaseSelectionOptions { Exclude = ["@GLOBALS"] }, units).Select(d => d.Name));
    }

    [Fact]
    public void AllUserDatabasesExcludesSystemDatabasesAndSortsByName()
        => Assert.Equal(["archive", "Hr", "Sales"], Names(new DatabaseSelectionOptions()));

    [Fact]
    public void IncludeSystemDatabasesAddsSystemDatabases()
        => Assert.Equal(
            ["archive", "Hr", "master", "model", "msdb", "Sales"],
            Names(new DatabaseSelectionOptions { IncludeSystemDatabases = true }));

    [Fact]
    public void AnExactNameWinsOverOneThatDiffersOnlyInLetterCase()
    {
        DatabaseInfo[] both = [new("Orders", 1, IsOnline: true, IsSystem: false), new("orders", 1, IsOnline: true, IsSystem: false)];

        Assert.Equal(["orders", "Orders"], DatabaseSelector.Apply(new DatabaseSelectionOptions(), both).Select(d => d.Name).OrderDescending(StringComparer.Ordinal));
        Assert.Equal(["orders"], DatabaseSelector.Apply(new DatabaseSelectionOptions { Exclude = ["Orders"] }, both).Select(d => d.Name));
        Assert.Equal(["Orders"], DatabaseSelector.Apply(new DatabaseSelectionOptions { Mode = DatabaseSelectionMode.ExplicitList, Include = ["Orders"] }, both).Select(d => d.Name));
    }

    [Fact]
    public void ExcludeAppliesCaseInsensitively()
        => Assert.Equal(["Hr"], Names(new DatabaseSelectionOptions { Exclude = ["SALES", "Archive"] }));

    [Fact]
    public void ExplicitListSelectsOnlyListedDatabasesTheEngineReported()
        => Assert.Equal(
            ["msdb", "Sales"],
            Names(new DatabaseSelectionOptions
            {
                Mode = DatabaseSelectionMode.ExplicitList,
                Include = ["sales", "MSDB", "tempdb", "missing"],
            }));

    [Fact]
    public void ExplicitListStillHonoursExclude()
        => Assert.Equal(
            ["Sales"],
            Names(new DatabaseSelectionOptions
            {
                Mode = DatabaseSelectionMode.ExplicitList,
                Include = ["Sales", "Hr"],
                Exclude = ["hr"],
            }));

    [Fact]
    public void EmptyExplicitListSelectsNothing()
        => Assert.Empty(Names(new DatabaseSelectionOptions { Mode = DatabaseSelectionMode.ExplicitList }));
}
