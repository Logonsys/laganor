using System.Globalization;
using Laganor.Core.Engines;
using Laganor.Engines.PostgreSql.Tools;
using Npgsql;
using Xunit;

namespace Laganor.Engines.PostgreSql.Tests;

public sealed class ClassificationTests
{
    [Theory]
    [InlineData("pg_dump: error: connection to server at \"db\" (10.0.0.1), port 5432 failed: FATAL:  password authentication failed for user \"backup\"", PostgreSqlErrorCodes.AuthenticationFailed)]
    [InlineData("pg_dump: error: connection to server at \"db\" failed: fe_sendauth: no password supplied", PostgreSqlErrorCodes.AuthenticationFailed)]
    [InlineData("pg_dump: error: connection to server at \"db\" failed: FATAL:  no pg_hba.conf entry for host \"10.0.0.2\"", PostgreSqlErrorCodes.ConnectionRejected)]
    [InlineData("pg_dump: error: aborting because of server version mismatch", PostgreSqlErrorCodes.ToolVersionMismatch)]
    [InlineData("pg_restore: error: unsupported version (1.16) in file header", PostgreSqlErrorCodes.ToolVersionMismatch)]
    [InlineData("pg_dump: error: connection to server at \"db\" failed: server does not support SSL, but SSL was required", PostgreSqlErrorCodes.TlsFailed)]
    [InlineData("pg_dump: error: connection to server failed: SSL error: certificate verify failed", PostgreSqlErrorCodes.TlsFailed)]
    [InlineData("pg_dump: error: query failed: ERROR:  query would be affected by row-level security policy for table \"t\"", PostgreSqlErrorCodes.RowLevelSecurity)]
    [InlineData("pg_dump: error: query failed: ERROR:  canceling statement due to lock timeout", PostgreSqlErrorCodes.LockTimeout)]
    [InlineData("pg_dump: error: query failed: ERROR:  canceling statement due to statement timeout CONTEXT:  waiting for AccessShareLock on relation 16385 of database 16384", PostgreSqlErrorCodes.LockTimeout)]
    [InlineData("pg_dump: error: Dumping the contents of table \"t\" failed: ERROR:  canceling statement due to conflict with recovery", PostgreSqlErrorCodes.StandbyConflict)]
    [InlineData("pg_dump: error: could not write to output file: No space left on device", PostgreSqlErrorCodes.StagingWriteFailed)]
    [InlineData("pg_dump: error: this build does not support compression with zstd", PostgreSqlErrorCodes.CompressionUnsupported)]
    [InlineData("pg_dump: error: query failed: ERROR:  permission denied for table secret", PostgreSqlErrorCodes.PermissionDenied)]
    [InlineData("pg_dump: error: connection to server at \"db\" failed: FATAL:  database \"nope\" does not exist", PostgreSqlErrorCodes.DatabaseNotFound)]
    [InlineData("pg_dump: error: connection to server at \"db\" (10.0.0.1), port 5432 failed: Connection refused", PostgreSqlErrorCodes.ConnectionFailed)]
    [InlineData("pg_dump: error: could not translate host name \"nope\" to address", PostgreSqlErrorCodes.ConnectionFailed)]
    [InlineData("pg_restore: error: input file does not appear to be a valid archive", PostgreSqlErrorCodes.ArchiveUnreadable)]
    [InlineData("pg_restore: error: could not read input file: end of file", PostgreSqlErrorCodes.ArchiveUnreadable)]
    [InlineData("pg_dump: error: something unexpected", PostgreSqlErrorCodes.ToolFailed)]
    public void KnownToolMessagesMapToNamespacedCodes(string line, string code)
        => Assert.Equal(code, ToolFailures.Classify([line]));

    [Fact]
    public void ARelationThatDoesNotExistIsNotAMissingDatabase()
        => Assert.Equal(PostgreSqlErrorCodes.ToolFailed, ToolFailures.Classify(["pg_dump: error: relation \"x\" does not exist"]));

    [Fact]
    public void TheSummaryPrefersErrorLines()
    {
        var summary = ToolFailures.Summarize(["pg_dump: last built-in OID is 16383", "pg_dump: error: boom", "", "pg_dump: detail: more"]);

        Assert.Equal("pg_dump: error: boom", summary);
    }

    [Fact]
    public void AFailureWithoutOutputStillNamesTheExitCode()
    {
        var ex = ToolFailures.ToException("pg_dump", new ToolResult(5, [], TimedOut: false));

        Assert.Equal(PostgreSqlErrorCodes.ToolFailed, ex.Code);
        Assert.Contains("exit code 5", ex.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("28P01", "", PostgreSqlErrorCodes.AuthenticationFailed)]
    [InlineData("28000", "no pg_hba.conf entry for host", PostgreSqlErrorCodes.ConnectionRejected)]
    [InlineData("28000", "role \"x\" is not permitted to log in", PostgreSqlErrorCodes.AuthenticationFailed)]
    [InlineData("3D000", "", PostgreSqlErrorCodes.DatabaseNotFound)]
    [InlineData("42501", "", PostgreSqlErrorCodes.PermissionDenied)]
    [InlineData("55P03", "", PostgreSqlErrorCodes.LockTimeout)]
    [InlineData("XX000", "", PostgreSqlErrorCodes.ToolFailed)]
    public void ServerErrorsMapByTheirSqlState(string sqlState, string message, string code)
        => Assert.Equal(code, PostgreSqlErrors.CodeOf(sqlState, message));

    [Fact]
    public void DriverErrorsBecomeEngineErrors()
    {
        var socket = PostgreSqlErrors.Translate(new NpgsqlException("Failed to connect", new System.Net.Sockets.SocketException(10061)));
        var engine = new EngineOperationException(PostgreSqlErrorCodes.ToolFailed, "x");

        Assert.Equal(PostgreSqlErrorCodes.ConnectionFailed, Assert.IsType<EngineOperationException>(socket).Code);
        Assert.Same(engine, PostgreSqlErrors.Translate(engine));
        Assert.Equal(PostgreSqlErrorCodes.TlsFailed, PostgreSqlErrors.CodeOf(new NpgsqlException("x", new System.Security.Authentication.AuthenticationException("bad cert"))));
    }

    [Theory]
    [InlineData("simple", "\"simple\"")]
    [InlineData("with \"quote\"", "\"with \"\"quote\"\"\"")]
    public void IdentifiersAreAlwaysQuoted(string identifier, string quoted)
    {
        Assert.Equal(quoted, PostgreSqlStatements.QuoteIdentifier(identifier));
        Assert.Equal(identifier, PostgreSqlStatements.UnquoteIdentifier(quoted));
    }

    [Fact]
    public void LiteralsDoubleTheirQuotesAndRefuseNul()
    {
        Assert.Equal("'it''s'", PostgreSqlStatements.QuoteLiteral("it's"));
        Assert.Throws<ArgumentException>(() => PostgreSqlStatements.QuoteLiteral("a\0b"));
    }

    [Theory]
    [InlineData("")]
    [InlineData("nul\0")]
    public void InvalidNamesAreRefused(string name)
        => Assert.Throws<EngineOperationException>(() => PostgreSqlStatements.ValidateIdentifier(name));

    [Fact]
    public void NamesAreLimitedTo63Bytes()
    {
        PostgreSqlStatements.ValidateIdentifier(new string('a', 63));
        Assert.Throws<EngineOperationException>(() => PostgreSqlStatements.ValidateIdentifier(new string('a', 64)));
        Assert.Throws<EngineOperationException>(() => PostgreSqlStatements.ValidateIdentifier(new string('\u00e7', 32)));
    }

    [Theory]
    [InlineData(130023, "'c'::text")]
    [InlineData(150000, "d.daticulocale")]
    [InlineData(190000, "d.datlocale")]
    public void TheDatabaseListUsesTheLocaleColumnsOfTheServerVersion(int version, string expected)
        => Assert.Contains(expected, PostgreSqlStatements.Databases(version), StringComparison.Ordinal);

    [Fact]
    public void ProvisioningStatementsQuoteEveryName()
    {
        Assert.Equal("GRANT pg_read_all_data TO \"we\"\"ird\"", ProvisioningStatements.GrantReadAllData("we\"ird"));
        Assert.Equal("GRANT CONNECT ON DATABASE \"d\" TO \"r\"", ProvisioningStatements.GrantConnect("d", "r"));
        Assert.Equal("ALTER ROLE \"r\" BYPASSRLS", ProvisioningStatements.GrantBypassRls("r"));
        Assert.EndsWith("PASSWORD 'SCRAM-SHA-256$4096:x'", ProvisioningStatements.CreateRole("r", "SCRAM-SHA-256$4096:x"), StringComparison.Ordinal);
        Assert.DoesNotContain("PASSWORD", ProvisioningStatements.CreateRole("r", null), StringComparison.Ordinal);
        Assert.Contains("GRANT SELECT ON ALL SEQUENCES IN SCHEMA \"s\" TO \"r\"", ProvisioningStatements.GrantSchemaRead("s", "r"), StringComparison.Ordinal);
    }

    [Fact]
    public void ScramVerifiersHaveThePostgreSqlFormatAndAreSalted()
    {
        var fixedSalt = Enumerable.Range(1, ScramVerifier.SaltLength).Select(i => (byte)i).ToArray();
        var first = ScramVerifier.Create("pencil", fixedSalt, ScramVerifier.Iterations);
        var again = ScramVerifier.Create("pencil", fixedSalt, ScramVerifier.Iterations);
        var random = ScramVerifier.Create("pencil");

        Assert.Equal(first, again);
        Assert.NotEqual(first, random);
        var parts = first.Split('$');
        Assert.Equal("SCRAM-SHA-256", parts[0]);
        Assert.StartsWith(ScramVerifier.Iterations.ToString(CultureInfo.InvariantCulture) + ":" + Convert.ToBase64String(fixedSalt), parts[1], StringComparison.Ordinal);
        Assert.Equal(2, parts[2].Split(':').Length);
        Assert.Equal(32, Convert.FromBase64String(parts[2].Split(':')[0]).Length);
    }
}
