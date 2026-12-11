using Laganor.Engines.PostgreSql.Tools;
using Xunit;

namespace Laganor.Engines.PostgreSql.Tests;

public sealed class ClientToolLocatorTests : IDisposable
{
    private readonly TempDirectory _temp = new();

    public void Dispose() => _temp.Dispose();

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static ClientToolLocator Locator(string? path = null, params VersionedRoot[] roots)
        => new(
            new ToolProcessRunner(),
            new FixedEnvironment(new Dictionary<string, string> { [ClientToolLocator.PathVariable] = path ?? "" }),
            new ClientToolSearchRoots { VersionedRoots = roots });

    [Theory]
    [InlineData("pg_dump (PostgreSQL) 17.10", 17, 10, "17.10")]
    [InlineData("pg_dump (PostgreSQL) 16.4 (Ubuntu 16.4-1.pgdg22.04+1)", 16, 4, "16.4")]
    [InlineData("pg_dump (PostgreSQL) 19devel", 19, 0, "19devel")]
    [InlineData("pg_dump (PostgreSQL) 19beta1", 19, 0, "19beta1")]
    [InlineData("pg_dump (PostgreSQL) 9.6.24", 9, 6, "9.6.24")]
    public void VersionOutputIsParsed(string output, int major, int minor, string text)
    {
        Assert.True(ToolVersion.TryParse(output, out var version));
        Assert.Equal(new ToolVersion(major, minor, text), version);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("pg_dump 17")]
    [InlineData("mysqldump  Ver 8.0")]
    public void UnrelatedOutputIsNotAVersion(string? output) => Assert.False(ToolVersion.TryParse(output, out _));

    [Fact]
    public void SelectionPrefersTheClosestCompatibleMajorAndThenTheMoreSpecificSource()
    {
        var installed = new[]
        {
            Set("/path/19", 19, 0, ClientToolSource.Path),
            Set("/known/17", 17, 8, ClientToolSource.WellKnown),
            Set("/configured/17", 17, 2, ClientToolSource.Configured),
            Set("/known/15", 15, 3, ClientToolSource.WellKnown),
        };

        Assert.Equal("/configured/17", ClientToolLocator.Select(installed, 16).Selected!.Directory);
        Assert.Equal("/configured/17", ClientToolLocator.Select(installed, 17).Selected!.Directory);
        Assert.Equal("/known/15", ClientToolLocator.Select(installed, 13).Selected!.Directory);
        Assert.Equal("/path/19", ClientToolLocator.Select(installed, 19).Selected!.Directory);
    }

    [Fact]
    public void ToolsOlderThanTheServerAreNeverSelected()
    {
        var selection = ClientToolLocator.Select([Set("/a", 15, 0, ClientToolSource.Path), Set("/b", 17, 4, ClientToolSource.Path)], 18);

        Assert.False(selection.Found);
        Assert.Equal(18, selection.RequiredMajor);
        Assert.Equal("/b", selection.NewestInstalled!.Directory);
    }

    [Fact]
    public async Task DiscoversVersionedInstallationsUnderAConfiguredRootAndOnThePath()
    {
        var root = Path.Combine(_temp.Path, "tools");
        FakeTools.Install(Path.Combine(root, "17"), "17.10");
        FakeTools.Install(Path.Combine(root, "19", "pgsql", "bin"), "19.0");
        var onPath = FakeTools.Install(Path.Combine(_temp.Path, "path-bin"), "18.6");

        var found = await Locator(onPath).DiscoverAsync([root], Token);

        Assert.Equal(
            [(17, ClientToolSource.Configured), (19, ClientToolSource.Configured), (18, ClientToolSource.Path)],
            found.Select(t => (t.Version.Major, t.Source)));
        Assert.All(found, t => Assert.Equal(ClientToolSet.RequiredTools.Count, t.Paths.Count));
        var selection = await Locator(onPath).SelectAsync([root], 18, Token);
        Assert.Equal(onPath, selection.Selected!.Directory);
    }

    [Fact]
    public async Task DiscoversWellKnownVersionedDirectoriesByTheirPrefix()
    {
        var usr = Path.Combine(_temp.Path, "usr");
        FakeTools.Install(Path.Combine(usr, "pgsql-16", "bin"), "16.9");
        FakeTools.Install(Path.Combine(usr, "other-16", "bin"), "16.1");

        var found = await Locator(null, new VersionedRoot(usr, "pgsql-")).DiscoverAsync([], Token);

        var set = Assert.Single(found);
        Assert.Equal(ClientToolSource.WellKnown, set.Source);
        Assert.Equal("16.9", set.Version.Text);
    }

    [Fact]
    public async Task ADirectoryWithoutEveryToolIsIgnored()
    {
        var partial = Path.Combine(_temp.Path, "partial");
        FakeTools.Install(partial, "17.1", ClientTool.PgDump, ClientTool.PgRestore);

        Assert.Empty(await Locator(partial).DiscoverAsync([], Token));
    }

    [Fact]
    public async Task ADirectoryListedTwiceIsProbedOnce()
    {
        var bin = FakeTools.Install(Path.Combine(_temp.Path, "bin"), "17.1");

        var found = await Locator(bin + Path.PathSeparator + bin).DiscoverAsync([bin], Token);

        Assert.Equal(ClientToolSource.Configured, Assert.Single(found).Source);
    }

    [Theory]
    [InlineData("17", "", true)]
    [InlineData("latest", "", false)]
    [InlineData("pgsql-16", "pgsql-", true)]
    [InlineData("pgsql-", "pgsql-", false)]
    [InlineData("postgresql@15", "postgresql@", true)]
    [InlineData("postgresql17", "postgresql", true)]
    [InlineData("postgresql-common", "postgresql", false)]
    public void VersionedNamesStartWithTheirPrefixAndADigit(string name, string prefix, bool expected)
        => Assert.Equal(expected, ClientToolLocator.IsVersionedName(name, prefix));

    [Fact]
    public void TheDefaultSearchRootsCoverTheCommonInstallLocations()
    {
        var roots = ClientToolSearchRoots.Default.VersionedRoots.Select(r => r.Directory.Replace('\\', '/')).ToList();

        Assert.Contains("/usr/lib/postgresql", roots);
        Assert.Contains("/usr", roots);
        Assert.Contains("/usr/libexec", roots);
        Assert.Contains("/opt/homebrew/opt", roots);
    }

    private static ClientToolSet Set(string directory, int major, int minor, ClientToolSource source)
        => new(directory, new ToolVersion(major, minor, $"{major}.{minor}"), source) { Paths = new Dictionary<ClientTool, string>() };
}
