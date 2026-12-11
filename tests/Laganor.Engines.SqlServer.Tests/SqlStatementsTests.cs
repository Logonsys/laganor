using Xunit;

namespace Laganor.Engines.SqlServer.Tests;

public sealed class SqlStatementsTests
{
    [Theory]
    [InlineData("Sales", "[Sales]")]
    [InlineData("a]b", "[a]]b]")]
    [InlineData("]]", "[]]]]]")]
    [InlineData("Weird ]Name 'q", "[Weird ]]Name 'q]")]
    [InlineData("[x]", "[[x]]]")]
    public void IdentifiersAreBracketQuotedWithClosingBracketsDoubled(string name, string expected)
        => Assert.Equal(expected, SqlStatements.QuoteIdentifier(name));

    [Theory]
    [InlineData("")]
    [InlineData("  ")]
    public void EmptyIdentifiersAreRejected(string name)
        => Assert.Throws<ArgumentException>(() => SqlStatements.QuoteIdentifier(name));

    [Fact]
    public void OverlongIdentifiersAreRejected()
    {
        Assert.Equal(130, SqlStatements.QuoteIdentifier(new string('a', 128)).Length);
        Assert.Throws<ArgumentException>(() => SqlStatements.QuoteIdentifier(new string('a', 129)));
    }

    [Fact]
    public void DatabaseFileSizeQueryQuotesTheDatabase()
        => Assert.Equal(
            "SELECT CAST(SUM(CAST(size AS bigint)) AS bigint) * 8 * 1024 FROM [x]];DROP TABLE t;--].sys.database_files;",
            SqlStatements.DatabaseFileSize("x];DROP TABLE t;--"));

    [Theory]
    [InlineData(false, false, false, "FORMAT, INIT, STATS = 5")]
    [InlineData(true, false, false, "FORMAT, INIT, STATS = 5, COPY_ONLY")]
    [InlineData(true, true, false, "FORMAT, INIT, STATS = 5, COPY_ONLY, CHECKSUM")]
    [InlineData(true, true, true, "FORMAT, INIT, STATS = 5, COPY_ONLY, CHECKSUM, COMPRESSION")]
    [InlineData(false, false, true, "FORMAT, INIT, STATS = 5, COMPRESSION")]
    public void BackupOptionsFollowTheSettings(bool copyOnly, bool checksum, bool compression, string expected)
    {
        Assert.Equal(expected, string.Join(", ", SqlStatements.BackupOptions(copyOnly, checksum, compression)));
        Assert.Equal(
            $"BACKUP DATABASE @database TO DISK = @path WITH {expected};",
            SqlStatements.BackupDatabase(copyOnly, checksum, compression));
    }

    [Fact]
    public void ProbeBackupIsAlwaysCopyOnly()
    {
        Assert.Equal("BACKUP DATABASE @database TO DISK = @path WITH FORMAT, INIT, COPY_ONLY;", SqlStatements.ProbeBackup(false));
        Assert.Equal(
            "BACKUP DATABASE @database TO DISK = @path WITH FORMAT, INIT, COPY_ONLY, COMPRESSION;",
            SqlStatements.ProbeBackup(true));
    }

    [Fact]
    public void RestoreStatementIsFullyParameterized()
    {
        Assert.Equal(
            "RESTORE DATABASE @database FROM DISK = @path WITH MOVE @logical0 TO @physical0, MOVE @logical1 TO @physical1, RECOVERY, STATS = 5;",
            SqlStatements.RestoreDatabase(2));
        Assert.Throws<ArgumentOutOfRangeException>(() => SqlStatements.RestoreDatabase(0));
    }

    [Fact]
    public void ProvisioningScriptsQuoteThroughQuotename()
    {
        Assert.Contains("QUOTENAME(@login)", SqlStatements.CreateSqlLogin, StringComparison.Ordinal);
        Assert.Contains("QUOTENAME(@password, '''')", SqlStatements.CreateSqlLogin, StringComparison.Ordinal);
        Assert.Contains("QUOTENAME(@login)", SqlStatements.GrantBackupOperator, StringComparison.Ordinal);
    }
}
