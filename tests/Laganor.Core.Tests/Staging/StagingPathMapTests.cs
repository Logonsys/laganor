using Laganor.Core.Configuration;
using Laganor.Core.Staging;
using Xunit;

namespace Laganor.Core.Tests.Staging;

public sealed class StagingPathMapTests
{
    private static readonly string _agentRoot = Path.Combine(Path.GetTempPath(), "laganor-map", "erp");

    [Fact]
    public void WithoutServerDirectoryBothSidesUseTheAgentPath()
    {
        var map = new StagingPathMap(_agentRoot, "  ");

        Assert.False(map.IsMapped);
        Assert.Equal(_agentRoot, map.ServerDirectory);
        Assert.Equal(Path.Combine(_agentRoot, "a.bak"), map.AgentPath("a.bak"));
        Assert.Equal(map.AgentPath("a.bak"), map.ServerPath("a.bak"));

        var outside = Path.Combine(Path.GetTempPath(), "elsewhere", "b.bak");
        Assert.Equal(outside, map.ToServerPath(outside));
    }

    [Fact]
    public void LinuxDatabaseHostSeenFromAnyAgent()
    {
        var map = new StagingPathMap(_agentRoot, "/var/opt/mssql/staging");

        Assert.True(map.IsMapped);
        Assert.Equal('/', map.ServerSeparator);
        Assert.Equal(Path.Combine(_agentRoot, "Sales_20260101_000000Z.bak"), map.AgentPath("Sales_20260101_000000Z.bak"));
        Assert.Equal("/var/opt/mssql/staging/Sales_20260101_000000Z.bak", map.ServerPath("Sales_20260101_000000Z.bak"));
        Assert.Equal(
            "/var/opt/mssql/staging/restore/x.bak",
            map.ToServerPath(Path.Combine(_agentRoot, "restore", "x.bak")));
    }

    [Fact]
    public void WindowsDatabaseHostSeenFromAnyAgent()
    {
        var map = new StagingPathMap(_agentRoot, @"D:\Laganor\Staging");

        Assert.Equal('\\', map.ServerSeparator);
        Assert.Equal(@"D:\Laganor\Staging\a.bak", map.ServerPath("a.bak"));
        Assert.Equal(@"D:\Laganor\Staging\restore\a.bak", map.ToServerPath(Path.Combine(_agentRoot, "restore", "a.bak")));
    }

    [Fact]
    public void UncServerDirectoryUsesBackslashes()
    {
        var map = new StagingPathMap(_agentRoot, @"\\files01\laganor-staging\erp\");

        Assert.Equal(@"\\files01\laganor-staging\erp\a.bak", map.ServerPath("a.bak"));
        Assert.Equal(@"\\files01\laganor-staging\erp\sub\a.bak", map.ToServerPath(Path.Combine(_agentRoot, "sub", "a.bak")));
    }

    [Theory]
    [InlineData("/var/opt/mssql/staging/", "/var/opt/mssql/staging/a.bak")]
    [InlineData("/var/opt/mssql/staging/" + "/", "/var/opt/mssql/staging/a.bak")]
    [InlineData(@"D:\Staging\", @"D:\Staging\a.bak")]
    [InlineData(@"D:\", @"D:\a.bak")]
    [InlineData("D:", @"D:\a.bak")]
    [InlineData("C:/Staging/", @"C:/Staging\a.bak")]
    [InlineData("/", "/a.bak")]
    [InlineData(" /mnt/x ", "/mnt/x/a.bak")]
    public void TrailingSeparatorsAreNormalized(string serverDirectory, string expected)
        => Assert.Equal(expected, new StagingPathMap(_agentRoot, serverDirectory).ServerPath("a.bak"));

    [Fact]
    public void AgentDirectoryWithTrailingSeparatorMapsTheSame()
    {
        var map = new StagingPathMap(_agentRoot + Path.DirectorySeparatorChar, "/staging");

        Assert.Equal("/staging/a.bak", map.ToServerPath(Path.Combine(_agentRoot, "a.bak")));
        Assert.Equal("/staging", map.ToServerPath(_agentRoot));
    }

    [Fact]
    public void PathOutsideTheAgentDirectoryCannotBeMapped()
    {
        var map = new StagingPathMap(_agentRoot, "/staging");

        Assert.Throws<ArgumentException>(() => map.ToServerPath(Path.Combine(Path.GetTempPath(), "other", "a.bak")));
        Assert.Throws<ArgumentException>(() => map.ToServerPath(Path.Combine(_agentRoot, "..", "a.bak")));
    }

    [Theory]
    [InlineData("a/b.bak")]
    [InlineData(@"a\b.bak")]
    [InlineData("..")]
    [InlineData(" ")]
    public void FileNamesMustNotContainDirectories(string fileName)
    {
        var map = new StagingPathMap(_agentRoot, "/staging");

        Assert.ThrowsAny<ArgumentException>(() => map.ServerPath(fileName));
        Assert.ThrowsAny<ArgumentException>(() => map.AgentPath(fileName));
    }

    [Theory]
    [InlineData("/var/opt/mssql", '/')]
    [InlineData(@"D:\x", '\\')]
    [InlineData("D:", '\\')]
    [InlineData("C:/x", '\\')]
    [InlineData(@"\\host\share", '\\')]
    [InlineData("relative", '\\')]
    public void SeparatorFollowsTheDatabaseHostPath(string path, char expected)
        => Assert.Equal(expected, StagingPathMap.SeparatorOf(path));

    [Fact]
    public void LaganorOptionsBuildsTheMapFromTheServerProfile()
    {
        var paths = new AppPaths(Path.Combine(Path.GetTempPath(), "laganor-data"));
        var options = new LaganorOptions();
        var server = new ServerProfile { Id = "erp", ServerStagingDirectory = "/var/opt/mssql/staging" };

        var map = options.StagingMapFor(server, paths);

        Assert.Equal(options.StagingFor(server, paths), map.AgentDirectory);
        Assert.Equal("/var/opt/mssql/staging", map.ServerDirectory);
        Assert.False(options.StagingMapFor(new ServerProfile { Id = "x" }, paths).IsMapped);
    }

    [Fact]
    public void EnginesWithoutSharedStagingGetAnUnmappedMap()
    {
        var paths = new AppPaths(Path.Combine(Path.GetTempPath(), "laganor-data"));
        var server = new ServerProfile { Id = "erp", ServerStagingDirectory = "/srv/staging" };

        var map = new LaganorOptions().StagingMapFor(server, paths, sharedStaging: false);

        Assert.False(map.IsMapped);
        Assert.Equal(map.AgentPath("a.dump"), map.ServerPath("a.dump"));
    }
}
