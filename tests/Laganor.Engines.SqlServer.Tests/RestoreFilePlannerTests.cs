using Xunit;

namespace Laganor.Engines.SqlServer.Tests;

public sealed class RestoreFilePlannerTests
{
    [Fact]
    public void LinuxHostFilesAreRenamedAfterTheNewDatabase()
    {
        var plan = RestoreFilePlanner.Plan(
            "Sales_Copy",
            [new("Sales", "D"), new("Sales_log", "L"), new("Sales_2", "D")],
            "/var/opt/mssql/data/",
            "/var/opt/mssql/log");

        Assert.Equal(
            [
                new FileRelocation("Sales", "/var/opt/mssql/data/Sales_Copy_Sales.mdf"),
                new FileRelocation("Sales_log", "/var/opt/mssql/log/Sales_Copy_Sales_log.ldf"),
                new FileRelocation("Sales_2", "/var/opt/mssql/data/Sales_Copy_Sales_2.ndf"),
            ],
            plan);
    }

    [Fact]
    public void WindowsHostUsesBackslashes()
    {
        var plan = RestoreFilePlanner.Plan("New", [new("a", "D"), new("b", "L")], @"D:\Data", @"E:\Logs\");

        Assert.Equal(@"D:\Data\New_a.mdf", plan[0].PhysicalPath);
        Assert.Equal(@"E:\Logs\New_b.ldf", plan[1].PhysicalPath);
    }

    [Fact]
    public void NamesAreSanitizedAndFileStreamContainersHaveNoExtension()
    {
        var plan = RestoreFilePlanner.Plan("Odd:Name]", [new("x/y", "D"), new("fs", "S"), new("ft", "F")], "/data", "/log");

        Assert.Equal("/data/Odd_Name]_x_y.mdf", plan[0].PhysicalPath);
        Assert.Equal("/data/Odd_Name]_fs", plan[1].PhysicalPath);
        Assert.Equal("/data/Odd_Name]_ft", plan[2].PhysicalPath);
        Assert.Equal("x/y", plan[0].LogicalName);
    }

    [Fact]
    public void CollidingNamesGetASuffix()
    {
        var plan = RestoreFilePlanner.Plan("N", [new("a:b", "D"), new("a?b", "D"), new("A*B", "D")], "/d", "/d");

        Assert.Equal(["/d/N_a_b.mdf", "/d/N_a_b.ndf", "/d/N_A_B_2.ndf"], plan.Select(p => p.PhysicalPath));
    }

    [Theory]
    [InlineData("/var/opt/mssql/data/", "/var/opt/mssql/log/", "/var/opt/mssql/data/master.mdf", "/var/opt/mssql/data/", "/var/opt/mssql/log/")]
    [InlineData("", "", @"C:\SQL\DATA\master.mdf", @"C:\SQL\DATA\", @"C:\SQL\DATA\")]
    [InlineData(null, @"L:\Logs", "/var/opt/mssql/data/master.mdf", "/var/opt/mssql/data/", @"L:\Logs")]
    [InlineData(null, null, null, "", "")]
    public void DefaultDirectoriesFallBackToTheMasterDataFile(
        string? data, string? log, string? master, string expectedData, string expectedLog)
    {
        var (dataDirectory, logDirectory) = RestoreFilePlanner.ResolveDirectories(data, log, master);

        Assert.Equal(expectedData, dataDirectory);
        Assert.Equal(expectedLog, logDirectory);
    }
}
