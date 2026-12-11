using Laganor.Core;
using Laganor.Core.Engines;
using Xunit;

namespace Laganor.Engines.MySql.Tests;

public sealed class OptionFileTests
{
    private static readonly char _backslash = (char)92;

    private static ConnectionTarget Tcp(TlsMode mode = TlsMode.Preferred, string? ca = null, bool publicKey = false)
        => new(ConnectionTransport.Tcp, "db.example", 3307, null, mode, ca, publicKey, 12);

    [Fact]
    public void QuotesValuesWithTheEscapesTheClientsUnderstand()
    {
        var value = "p\"a'ss#w" + _backslash + "rd;x\ny\tz";

        var quoted = OptionFileContent.Quote(value);

        Assert.Equal("\"p" + _backslash + "\"a'ss#w" + _backslash + _backslash + "rd;x" + _backslash + "ny" + _backslash + "tz\"", quoted);
    }

    [Fact]
    public void WritesTheConnectionThePasswordAndTheDatabase()
    {
        var content = OptionFileContent.Build(EngineFlavor.MySql, Tcp(), new ConnectionCredential("backup", "s3cret"), "restored_db");
        var lines = content.Split('\n', StringSplitOptions.RemoveEmptyEntries);

        Assert.Equal("[client]", lines[0]);
        Assert.Contains("user=\"backup\"", lines);
        Assert.Contains("password=\"s3cret\"", lines);
        Assert.Contains("protocol=TCP", lines);
        Assert.Contains("host=\"db.example\"", lines);
        Assert.Contains("port=3307", lines);
        Assert.Contains("connect-timeout=12", lines);
        Assert.Contains("[mysql]", lines);
        Assert.Contains("loose-default-character-set=utf8mb4", lines);
        Assert.Contains("database=\"restored_db\"", lines);
        Assert.Contains("ssl-mode=PREFERRED", lines);
    }

    [Fact]
    public void OmitsTheDatabaseForTheDumpTool()
    {
        var content = OptionFileContent.Build(EngineFlavor.MySql, Tcp(), new ConnectionCredential("backup", "x"));

        Assert.DoesNotContain("database=", content, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(TlsMode.None, "ssl-mode=DISABLED")]
    [InlineData(TlsMode.Required, "ssl-mode=REQUIRED")]
    [InlineData(TlsMode.VerifyCa, "ssl-mode=VERIFY_CA")]
    [InlineData(TlsMode.VerifyFull, "ssl-mode=VERIFY_IDENTITY")]
    public void MapsTlsModesForMySqlTools(TlsMode mode, string expected)
    {
        var content = OptionFileContent.Build(EngineFlavor.MySql, Tcp(mode, "/etc/ca.pem"), new ConnectionCredential("u", "p"));

        Assert.Contains(expected, content, StringComparison.Ordinal);
        Assert.Equal(mode != TlsMode.None, content.Contains("ssl-ca=\"/etc/ca.pem\"", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(TlsMode.None, new[] { "skip-ssl" })]
    [InlineData(TlsMode.Preferred, new[] { "loose-ssl-verify-server-cert=0" })]
    [InlineData(TlsMode.Required, new[] { "ssl", "loose-ssl-verify-server-cert=0" })]
    [InlineData(TlsMode.VerifyCa, new[] { "ssl", "ssl-ca=\"/etc/ca.pem\"", "loose-ssl-verify-server-cert=0" })]
    [InlineData(TlsMode.VerifyFull, new[] { "ssl", "ssl-ca=\"/etc/ca.pem\"", "ssl-verify-server-cert" })]
    public void MapsTlsModesForMariaDbTools(TlsMode mode, string[] expected)
    {
        var lines = OptionFileContent.Build(EngineFlavor.MariaDb, Tcp(mode, "/etc/ca.pem"), new ConnectionCredential("u", "p")).Split('\n');

        foreach (var line in expected)
        {
            Assert.Contains(line, lines);
        }

        Assert.DoesNotContain(lines, l => l.StartsWith("ssl-mode", StringComparison.Ordinal));
    }

    [Fact]
    public void UsesSocketsAndPipes()
    {
        var socket = OptionFileContent.Build(
            EngineFlavor.MariaDb,
            new ConnectionTarget(ConnectionTransport.Socket, "localhost", 3306, "/run/mysqld/mysqld.sock", TlsMode.None, null, false, 5),
            new ConnectionCredential("u", "p"));
        var pipe = OptionFileContent.Build(
            EngineFlavor.MySql,
            new ConnectionTarget(ConnectionTransport.Pipe, ".", 3306, "MySQL", TlsMode.None, null, false, 5),
            new ConnectionCredential("u", "p"));

        Assert.Contains("protocol=SOCKET\nsocket=\"/run/mysqld/mysqld.sock\"", socket, StringComparison.Ordinal);
        Assert.DoesNotContain("port=", socket, StringComparison.Ordinal);
        Assert.Contains("protocol=PIPE", pipe, StringComparison.Ordinal);
        Assert.Contains("socket=\"MySQL\"", pipe, StringComparison.Ordinal);
    }

    [Fact]
    public void AsksForThePublicKeyOnlyWhenAllowed()
    {
        Assert.Contains("loose-get-server-public-key", OptionFileContent.Build(EngineFlavor.MySql, Tcp(publicKey: true), new ConnectionCredential("u", "p")), StringComparison.Ordinal);
        Assert.DoesNotContain("public-key", OptionFileContent.Build(EngineFlavor.MySql, Tcp(), new ConnectionCredential("u", "p")), StringComparison.Ordinal);
    }

    [Fact]
    public void CreatesTheFileOwnerOnlyInThePrivateTemporaryDirectoryAndDeletesIt()
    {
        using var temp = new TempDirectory();
        var paths = new AppPaths(temp.Path);
        var hardening = new RecordingHardening();
        var factory = new ClientOptionFileFactory(paths, new FixedTimeProvider(DateTimeOffset.UnixEpoch.AddYears(56)), hardening);

        string path;
        using (var file = factory.Create("[client]\npassword=\"x\"\n"))
        {
            path = file.Path;
            Assert.Equal(paths.TemporaryDirectory, Path.GetDirectoryName(path));
            Assert.Equal([paths.TemporaryDirectory], hardening.Applied);
            Assert.Equal([path], hardening.PrivateFiles);
            Assert.Equal("[client]\npassword=\"x\"\n", File.ReadAllText(path));
            Assert.Equal("--defaults-file=" + path, file.Argument);
        }

        Assert.False(File.Exists(path));
    }

    [Fact]
    public void RemovesStaleOptionFilesLeftByACrash()
    {
        using var temp = new TempDirectory();
        var paths = new AppPaths(temp.Path);
        Directory.CreateDirectory(paths.TemporaryDirectory);
        var stale = Path.Combine(paths.TemporaryDirectory, "client-old.cnf");
        File.WriteAllText(stale, "secret");
        File.SetLastWriteTimeUtc(stale, new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        var factory = new ClientOptionFileFactory(paths, new FixedTimeProvider(new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero)), new RecordingHardening());

        using var file = factory.Create("x");

        Assert.False(File.Exists(stale));
    }

    [Fact]
    public void RefusesToWriteAPasswordWithoutThePlatformService()
    {
        using var temp = new TempDirectory();
        var factory = new ClientOptionFileFactory(new AppPaths(temp.Path), TimeProvider.System);

        var error = Assert.Throws<EngineOperationException>(() => factory.Create("x"));

        Assert.Equal(EngineErrorCodes.PasswordUnavailable, error.Code);
    }

    [Fact]
    public void CredentialsNeverPrintThePassword()
    {
        Assert.DoesNotContain("s3cret", new ConnectionCredential("u", "s3cret").ToString(), StringComparison.Ordinal);
    }
}
