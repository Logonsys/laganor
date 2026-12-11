using Xunit;

namespace Laganor.Engines.MySql.Tests;

public sealed class ServerVersionTests
{
    [Theory]
    [InlineData("8.0.46", 8, 0, 46)]
    [InlineData("26.10.0", 26, 10, 0)]
    [InlineData("10.6.28-MariaDB-ubu2204-log", 10, 6, 28)]
    [InlineData("5.5.5-10.6.28-MariaDB", 10, 6, 28)]
    [InlineData("8.0.36-28", 8, 0, 36)]
    [InlineData("13.1", 13, 1, 0)]
    public void ParsesServerVersionStrings(string text, int major, int minor, int patch)
    {
        Assert.Equal(new ServerVersion(major, minor, patch), ServerVersion.Parse(text));
    }

    [Theory]
    [InlineData("")]
    [InlineData("MySQL")]
    [InlineData(null)]
    public void RejectsTextWithoutAVersion(string? text)
    {
        Assert.False(ServerVersion.TryParse(text, out _));
    }

    [Fact]
    public void ComparesNumericallyAndBySeries()
    {
        Assert.True(new ServerVersion(26, 10, 0) > new ServerVersion(9, 7, 4));
        Assert.True(new ServerVersion(8, 0, 46) < new ServerVersion(8, 4, 0));
        Assert.True(new ServerVersion(8, 4, 1).SameSeries(new ServerVersion(8, 4, 13)));
        Assert.Equal(new ServerVersion(8, 4, 0), new ServerVersion(8, 4, 13).Series);
        Assert.Equal("10.6.28", new ServerVersion(10, 6, 28).ToString());
    }

    [Theory]
    [InlineData("8.0.46", "MySQL Community Server - GPL", ServerProduct.MySql)]
    [InlineData("13.1.2-MariaDB-ubu2604-log", "mariadb.org binary distribution", ServerProduct.MariaDb)]
    [InlineData("8.0.36-28", "Percona Server (GPL), Release 28", ServerProduct.Percona)]
    [InlineData("8.0.35", "Source distribution", ServerProduct.MySql)]
    public void IdentifiesTheServerProduct(string version, string comment, ServerProduct expected)
    {
        Assert.Equal(expected, ServerProducts.Identify(version, comment));
    }
}

public sealed class ClientToolIdentificationTests
{
    [Theory]
    [InlineData("mysqldump  Ver 26.10.0 for Win64 on x86_64 (MySQL Community Server - GPL)", ServerProduct.MySql, "26.10.0")]
    [InlineData("mysqldump  Ver 8.0.46 for Linux on x86_64 (MySQL Community Server - GPL)", ServerProduct.MySql, "8.0.46")]
    [InlineData("mysqldump  Ver 10.13 Distrib 5.7.44, for Linux (x86_64)", ServerProduct.MySql, "5.7.44")]
    [InlineData("mysqldump  Ver 8.0.36-28 for Linux on x86_64 (Percona Server (GPL), Release '28', Revision 'abc')", ServerProduct.Percona, "8.0.36")]
    [InlineData("C:\\tools\\mariadb-dump.exe from 13.1.2-MariaDB, client 10.20 for Win64 (AMD64)", ServerProduct.MariaDb, "13.1.2")]
    [InlineData("mysqldump  Ver 10.19 Distrib 10.6.28-MariaDB, for debian-linux-gnu (x86_64)", ServerProduct.MariaDb, "10.6.28")]
    [InlineData("mariadb  from 11.4.2-MariaDB, client 15.2 for Linux (x86_64) using readline 5.1", ServerProduct.MariaDb, "11.4.2")]
    public void ReadsProductAndVersionFromVersionOutput(string output, ServerProduct product, string version)
    {
        Assert.True(ClientToolIdentification.TryParse("/bin/tool", output + "\n", ToolSource.SearchPath, out var identity));
        Assert.Equal(product, identity!.Product);
        Assert.Equal(ServerVersion.Parse(version), identity.Version);
        Assert.Equal(ToolSource.SearchPath, identity.Source);
    }

    [Theory]
    [InlineData("")]
    [InlineData("usage: something else")]
    public void RejectsUnknownOutput(string output)
    {
        Assert.False(ClientToolIdentification.TryParse("/bin/tool", output, ToolSource.SearchPath, out _));
    }
}

public sealed class ToolCompatibilityTests
{
    private static ClientToolIdentity Tool(ServerProduct product, string version, ToolSource source = ToolSource.SearchPath, string? path = null)
        => new(path ?? $"/{product}/{version}/mysqldump", product, ServerVersion.Parse(version), source, version);

    [Fact]
    public void MySqlEngineRefusesMariaDbToolsAndTheOtherWayRound()
    {
        Assert.Equal(MySqlErrorNames.ToolWrongProduct, ToolCompatibility.RejectionOf(EngineFlavor.MySql, Tool(ServerProduct.MariaDb, "13.1.2"), new ServerVersion(8, 0, 46)));
        Assert.Equal(MySqlErrorNames.ToolWrongProduct, ToolCompatibility.RejectionOf(EngineFlavor.MariaDb, Tool(ServerProduct.MySql, "26.10.0"), new ServerVersion(10, 6, 28)));
        Assert.Equal(MySqlErrorNames.ToolWrongProduct, ToolCompatibility.RejectionOf(EngineFlavor.MariaDb, Tool(ServerProduct.Percona, "8.0.36"), new ServerVersion(10, 6, 28)));
    }

    [Fact]
    public void PerconaToolsServeMySqlServers()
    {
        Assert.Null(ToolCompatibility.RejectionOf(EngineFlavor.MySql, Tool(ServerProduct.Percona, "8.4.3"), new ServerVersion(8, 4, 3)));
    }

    [Theory]
    [InlineData("8.0.46", "8.4.13", MySqlErrorNames.ToolIncompatible)]
    [InlineData("8.4.1", "8.4.13", null)]
    [InlineData("26.10.0", "8.0.46", null)]
    [InlineData("5.7.44", "8.0.46", MySqlErrorNames.ToolIncompatible)]
    public void AToolMustBeAtLeastTheServersReleaseSeries(string tool, string server, string? expected)
    {
        Assert.Equal(expected, ToolCompatibility.RejectionOf(EngineFlavor.MySql, Tool(ServerProduct.MySql, tool), ServerVersion.Parse(server)));
    }

    [Fact]
    public void SelectionPrefersTheServersSeriesThenTheClosestNewerOne()
    {
        var tools = new[]
        {
            Tool(ServerProduct.MySql, "26.10.0"),
            Tool(ServerProduct.MySql, "8.4.13"),
            Tool(ServerProduct.MySql, "8.4.10"),
            Tool(ServerProduct.MySql, "9.7.4"),
            Tool(ServerProduct.MySql, "8.0.46"),
        };

        Assert.Equal("8.4.13", ToolCompatibility.Select(EngineFlavor.MySql, tools, new ServerVersion(8, 4, 2), []).Tool!.Version.ToString());
        Assert.Equal("9.7.4", ToolCompatibility.Select(EngineFlavor.MySql, tools, new ServerVersion(9, 1, 0), []).Tool!.Version.ToString());
    }

    [Fact]
    public void AConfiguredToolWinsOverOneOnThePath()
    {
        var tools = new[]
        {
            Tool(ServerProduct.MySql, "8.0.46", ToolSource.SearchPath),
            Tool(ServerProduct.MySql, "26.10.0", ToolSource.Configured),
        };

        Assert.Equal(ToolSource.Configured, ToolCompatibility.Select(EngineFlavor.MySql, tools, new ServerVersion(8, 0, 46), []).Tool!.Source);
    }

    [Fact]
    public void FailureNamesTellWhyNothingWasChosen()
    {
        Assert.Equal(MySqlErrorNames.ToolNotFound, ToolCompatibility.Select(EngineFlavor.MySql, [], new ServerVersion(8, 0, 0), []).FailureName);

        var wrong = ToolCompatibility.Select(EngineFlavor.MySql, [Tool(ServerProduct.MariaDb, "13.1.2")], new ServerVersion(8, 0, 0), ["/x"]);
        Assert.Equal(MySqlErrorNames.ToolWrongProduct, wrong.FailureName);
        Assert.Single(wrong.Rejected);
        Assert.Equal(["/x"], wrong.Searched);

        var old = ToolCompatibility.Select(EngineFlavor.MariaDb, [Tool(ServerProduct.MariaDb, "10.6.28"), Tool(ServerProduct.MySql, "26.10.0")], new ServerVersion(13, 1, 2), []);
        Assert.Equal(MySqlErrorNames.ToolIncompatible, old.FailureName);
        Assert.False(old.Found);
    }

    [Fact]
    public void ConfiguredDirectoriesAreSearchedThreeLevelsDeep()
    {
        using var temp = new TempDirectory();
        var deep = Path.Combine(temp.Path, "mysql", "26.10.0", "bin");
        var tooDeep = Path.Combine(deep, "extra", "more");
        Directory.CreateDirectory(tooDeep);

        var directories = ClientToolLocator.ConfiguredDirectories(temp.Path);

        Assert.Contains(temp.Path, directories);
        Assert.Contains(deep, directories);
        Assert.DoesNotContain(tooDeep, directories);
    }

    [Fact]
    public void WellKnownLocationsCoverLinuxPackagesForBothProducts()
    {
        Assert.Contains("/usr/bin", ClientToolLocator.WellKnownDirectories(EngineFlavor.MySql));
        Assert.Contains("/usr/local/mysql/bin", ClientToolLocator.WellKnownDirectories(EngineFlavor.MySql));
        Assert.Contains("/usr/local/mariadb/bin", ClientToolLocator.WellKnownDirectories(EngineFlavor.MariaDb));
    }

    [Fact]
    public async Task LocatingWithoutAnyToolReportsNotFoundAndWhereItLooked()
    {
        using var temp = new TempDirectory();
        var locator = new ClientToolLocator(() => temp.Path);

        var selection = await locator.LocateAsync(EngineFlavor.MariaDb, ToolKind.Dump, Path.Combine(temp.Path, "missing"), new ServerVersion(99, 0, 0), TestContext.Current.CancellationToken);

        Assert.False(selection.Found);
        Assert.Contains(temp.Path, selection.Searched);
        Assert.Contains(Path.Combine(temp.Path, "missing"), selection.Searched);
    }

    [Fact]
    public void FlavorsNameTheirOwnTools()
    {
        Assert.Equal(["mysqldump"], EngineFlavor.MySql.DumpToolNames);
        Assert.Equal(["mariadb-dump", "mysqldump"], EngineFlavor.MariaDb.DumpToolNames);
        Assert.Equal(["mariadb", "mysql"], EngineFlavor.MariaDb.ClientToolNames);
        Assert.Equal("mysql.tool-not-found", EngineFlavor.MySql.Code(MySqlErrorNames.ToolNotFound));
        Assert.Equal("mariadb.binlogFile", EngineFlavor.MariaDb.Key(MySqlMetadataNames.BinaryLogFile));
        Assert.True(EngineFlavor.IsSystemSchema("PERFORMANCE_SCHEMA"));
        Assert.True(EngineFlavor.MySql.IsSystemAccount("mysql.sys", "localhost"));
        Assert.False(EngineFlavor.MySql.IsSystemAccount("app", "%"));
    }
}
