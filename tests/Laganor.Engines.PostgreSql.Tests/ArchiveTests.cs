using Laganor.Core.Engines;
using Laganor.Engines.PostgreSql.Archive;
using Xunit;

namespace Laganor.Engines.PostgreSql.Tests;

public sealed class ArchiveTests
{
    private static readonly string[] _list =
    [
        ";",
        "; Archive created at 2026-12-01 22:19:21",
        ";     dbname: demo",
        ";     TOC Entries: 11",
        ";     Compression: gzip",
        ";     Dump Version: 1.16-0",
        ";     Format: CUSTOM",
        ";     Integer: 4 bytes",
        ";     Offset: 8 bytes",
        ";     Dumped from database version: 13.23",
        ";     Dumped by pg_dump version: 19.0",
        ";",
        ";",
        "; Selected TOC Entries:",
        ";",
        "3595; 1262 16384 DATABASE - demo postgres",
        "2; 3079 16385 EXTENSION - citext ",
        "3596; 0 0 COMMENT - EXTENSION citext ",
        "3; 3079 16400 EXTENSION - hstore ",
        "226; 1259 16490 TABLE public t postgres",
        "3587; 0 16490 TABLE DATA public t postgres",
        "3588; 2613 16498 BLOB METADATA - 16498 postgres",
        "3589; 0 0 BLOBS - 16498 postgres",
        "3433; 2606 16497 CONSTRAINT public t t_pkey postgres",
    ];

    [Fact]
    public void TheTableOfContentsHeaderAndEntriesAreParsed()
    {
        var toc = ArchiveToc.Parse(_list);

        Assert.Equal("CUSTOM", toc.Format);
        Assert.Equal("1.16-0", toc.ArchiveVersion);
        Assert.Equal("gzip", toc.Compression);
        Assert.Equal("demo", toc.DatabaseName);
        Assert.Equal(11, toc.DeclaredEntries);
        Assert.Equal(11, toc.ObjectCount);
        Assert.Equal(9, toc.Entries);
        Assert.Equal(13, toc.ServerMajor);
        Assert.Equal(19, toc.DumpMajor);
        Assert.Equal(3595, toc.DatabaseEntryId);
        Assert.Equal(["citext", "hstore"], toc.Extensions);
    }

    [Fact]
    public void AnEmptyListingHasNoEntries()
    {
        var toc = ArchiveToc.Parse([]);

        Assert.Equal(0, toc.Entries);
        Assert.Null(toc.DumpMajor);
        Assert.Null(toc.DatabaseEntryId);
    }

    [Theory]
    [InlineData("19.0", 19)]
    [InlineData("16.4 (Ubuntu 16.4-1)", 16)]
    [InlineData("9.6.24", 9)]
    [InlineData("", null)]
    [InlineData("devel", null)]
    public void MajorVersionsAreTakenFromTheLeadingNumber(string version, int? major) => Assert.Equal(major, ArchiveToc.MajorOf(version));

    [Fact]
    public void ALibcDatabaseDefinitionIsRecreatedUnderANewName()
    {
        var definition = DatabaseDefinition.Parse(
        [
            "SET client_encoding = 'UTF8';",
            "CREATE DATABASE demo WITH TEMPLATE = template0 ENCODING = 'UTF8' LOCALE_PROVIDER = libc LOCALE = 'en_US.utf8';",
            "",
            "ALTER DATABASE demo OWNER TO postgres;",
        ]);

        Assert.Equal("postgres", definition.Owner);
        Assert.Equal("UTF8", definition.Encoding);
        Assert.Equal(
            "CREATE DATABASE \"new \"\"db\"\"\" WITH TEMPLATE = template0 OWNER = \"app owner\" ENCODING = 'UTF8' LOCALE_PROVIDER = libc LOCALE = 'en_US.utf8'",
            definition.CreateStatement("new \"db\"", "app owner"));
        Assert.Equal(
            "CREATE DATABASE \"x\" WITH TEMPLATE = template0 ENCODING = 'UTF8' LOCALE_PROVIDER = libc LOCALE = 'en_US.utf8'",
            definition.CreateStatement("x", null));
    }

    [Fact]
    public void SplitCollationAndIcuAndQuotedNamesAreUnderstood()
    {
        var definition = DatabaseDefinition.Parse(
        [
            "CREATE DATABASE \"We ird \"\" WITH x\" WITH TEMPLATE = template0 ENCODING = 'LATIN1' LC_COLLATE = 'de_DE' LC_CTYPE = 'de_DE.iso88591' ICU_LOCALE = 'und-u-ks-level2' LOCALE_PROVIDER = icu;",
            "ALTER DATABASE \"We ird \"\" WITH x\" OWNER TO \"Own\"\"er\";",
        ]);

        Assert.Equal("Own\"er", definition.Owner);
        Assert.Equal("LATIN1", definition.Encoding);
        Assert.Equal(
            ["ENCODING", "LC_COLLATE", "LC_CTYPE", "ICU_LOCALE", "LOCALE_PROVIDER"],
            definition.Options.Select(o => o.Key));
    }

    [Fact]
    public void OptionsAnOlderTargetDoesNotKnowAreLeftOutWhenTheyAreTheDefault()
    {
        var definition = DatabaseDefinition.Parse(
            ["CREATE DATABASE d WITH TEMPLATE = template0 ENCODING = 'UTF8' LOCALE_PROVIDER = libc LOCALE = 'en_US.utf8';"]);

        Assert.Equal(
            "CREATE DATABASE \"d\" WITH TEMPLATE = template0 ENCODING = 'UTF8' LOCALE = 'en_US.utf8'",
            definition.CreateStatement("d", null, 13));
        Assert.Contains("LOCALE_PROVIDER = libc", definition.CreateStatement("d", null, 15), StringComparison.Ordinal);
    }

    [Fact]
    public void AnIcuDatabaseCannotBeRecreatedOnAServerWithoutIcuLocales()
    {
        var definition = DatabaseDefinition.Parse(
            ["CREATE DATABASE d WITH TEMPLATE = template0 ENCODING = 'UTF8' LOCALE_PROVIDER = icu LOCALE = 'en_US.utf8' ICU_LOCALE = 'und';"]);

        Assert.Throws<NotSupportedException>(() => definition.CreateStatement("d", null, 14));
        Assert.Equal("icu", definition.LocaleProvider);
    }

    [Fact]
    public void ABuiltinLocaleDefinitionIsUnderstood()
    {
        var definition = DatabaseDefinition.Parse(
            ["CREATE DATABASE b WITH TEMPLATE = template0 ENCODING = 'UTF8' LOCALE_PROVIDER = builtin LOCALE = 'C.UTF-8' BUILTIN_LOCALE = 'C.UTF-8';"]);

        Assert.Equal("'C.UTF-8'", definition.Options.Single(o => o.Key == "BUILTIN_LOCALE").Value);
        Assert.Null(definition.Owner);
    }

    [Theory]
    [InlineData("CREATE DATABASE d WITH TEMPLATE = template0 CONNECTION LIMIT = 5;")]
    [InlineData("CREATE DATABASE d WITH TEMPLATE = template0 ENCODING = 'UTF8'; DROP TABLE x;")]
    [InlineData("CREATE DATABASE \"unterminated WITH TEMPLATE = template0;")]
    public void UnexpectedDatabaseDefinitionsAreRefused(string statement)
        => Assert.Throws<FormatException>(() => DatabaseDefinition.Parse([statement]));

    [Fact]
    public void AScriptWithoutCreateDatabaseIsRefused()
        => Assert.Throws<FormatException>(() => DatabaseDefinition.Parse(["SET x = 1;"]));

    [Fact]
    public void AGlobalsScriptIsCounted()
    {
        var script = GlobalsScript.Parse(
        [
            "--",
            "-- PostgreSQL database cluster dump",
            "--",
            "",
            "\\restrict abc",
            "SET client_encoding = 'UTF8';",
            "CREATE ROLE app;",
            "ALTER ROLE app WITH NOSUPERUSER LOGIN PASSWORD 'SCRAM-SHA-256$4096:x';",
            "CREATE ROLE reader;",
            "GRANT reader TO app;",
            "CREATE TABLESPACE fast OWNER app LOCATION '/fast';",
            "\\unrestrict abc",
        ]);

        Assert.Equal(new GlobalsScript(2, 1, 6), script);
    }

    [Fact]
    public void AFileWithoutTheClusterDumpHeaderIsNotAGlobalsScript()
    {
        var ex = Assert.Throws<EngineOperationException>(() => GlobalsScript.Parse(["CREATE ROLE app;"]));

        Assert.Equal(PostgreSqlErrorCodes.ArchiveUnreadable, ex.Code);
    }

    [Theory]
    [InlineData("\\! rm -rf /")]
    [InlineData("\\connect other")]
    [InlineData("\\copy t from program 'id'")]
    public void PsqlMetaCommandsOtherThanRestrictAreRefused(string line)
    {
        var ex = Assert.Throws<EngineOperationException>(() =>
            GlobalsScript.Parse(["-- PostgreSQL database cluster dump", line]));

        Assert.Equal(PostgreSqlErrorCodes.GlobalsScriptUnsafe, ex.Code);
    }

    [Fact]
    public async Task AGlobalsScriptIsReadFromAFile()
    {
        using var temp = new TempDirectory();
        var path = Path.Combine(temp.Path, "g.globals.sql");
        await File.WriteAllLinesAsync(path, ["--", "-- PostgreSQL database cluster dump", "CREATE ROLE a;"], TestContext.Current.CancellationToken);

        var script = await GlobalsScript.ReadAsync(path, TestContext.Current.CancellationToken);

        Assert.Equal(1, script.Roles);
    }
}
