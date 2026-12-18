using Laganor.Core.Configuration;
using Laganor.Core.Platform;
using Xunit;

namespace Laganor.Core.Tests.Configuration;

public sealed class ConsoleAddressFileTests : IDisposable
{
    private static string Https(string rest) => "https" + Uri.SchemeDelimiter + rest;

    private readonly string _root = Path.Combine(Path.GetTempPath(), "laganor-tests", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    [Fact]
    public void TheFileIsAnInternetShortcutToTheConsole()
    {
        Assert.Equal("[InternetShortcut]\r\nURL=" + Https("localhost:9443/") + "\r\n", ConsoleAddressFile.Content(Https("localhost:9443")));
        Assert.Equal("[InternetShortcut]\r\nURL=" + Https("backup.example.com/") + "\r\n", ConsoleAddressFile.Content(Https("backup.example.com/")));
        Assert.Equal(Https("localhost:8443"), ConsoleAddressFile.LocalUrl(8443));
    }

    [Fact]
    public void ALongerAddressIsReplacedByAShorterOneWithoutLeftovers()
    {
        Directory.CreateDirectory(_root);
        var paths = new AppPaths(_root);

        Assert.True(ConsoleAddressFile.TryWrite(paths, Https("backup-server.example.com:10443")));
        Assert.True(ConsoleAddressFile.TryWrite(paths, Https("localhost:9443")));

        Assert.Equal("[InternetShortcut]\r\nURL=" + Https("localhost:9443/") + "\r\n", File.ReadAllText(paths.ConsoleAddressPath));
    }

    [Fact]
    public void AMissingDataDirectoryIsReportedNotThrown()
        => Assert.False(ConsoleAddressFile.TryWrite(new AppPaths(Path.Combine(_root, "missing")), Https("localhost:8443")));

    [Fact]
    public void TheLayoutKeepsAnAddressTheServiceWroteUnlessToldToOverwrite()
    {
        var paths = new AppPaths(_root);
        var layout = new DataDirectoryLayout(paths, new NoHardening(), new NoStaging());

        layout.PrepareConsoleAddress(Https("localhost:8443"), overwrite: false);
        Assert.True(ConsoleAddressFile.TryWrite(paths, Https("backup.example.com")));
        layout.PrepareConsoleAddress(Https("localhost:8443"), overwrite: false);
        Assert.Contains("URL=" + Https("backup.example.com/"), File.ReadAllText(paths.ConsoleAddressPath), StringComparison.Ordinal);

        layout.PrepareConsoleAddress(Https("localhost:9443"), overwrite: true);
        Assert.Contains("URL=" + Https("localhost:9443/"), File.ReadAllText(paths.ConsoleAddressPath), StringComparison.Ordinal);
    }

    private sealed class NoHardening : IDataDirectoryHardening
    {
        public void CreateRoot(string directory) => Directory.CreateDirectory(directory);

        public void Apply(string directory, IReadOnlyCollection<string>? additionalPrincipals = null) => Directory.CreateDirectory(directory);

        public HardeningReport Check(string directory, IReadOnlyCollection<string>? additionalPrincipals = null) => HardeningReport.Hardened(directory);

        public HardeningReport CheckPrivateFile(string path, IReadOnlyCollection<string>? additionalPrincipals = null) => HardeningReport.Hardened(path);

        public FileStream CreatePrivateFile(string path, FileMode mode, FileAccess access, FileShare share) => new(path, mode, access, share);
    }

    private sealed class NoStaging : IStagingDirectoryPermissions
    {
        public void Prepare(string directory, IReadOnlyCollection<string>? additionalPrincipals = null) => Directory.CreateDirectory(directory);

        public StagingDirectoryReport Check(string directory) => throw new NotSupportedException();
    }
}
