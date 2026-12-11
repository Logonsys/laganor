using Laganor.Engines.PostgreSql.Tools;
using Xunit;

namespace Laganor.Engines.PostgreSql.Tests;

public sealed class RestoreSettingToleranceTests
{
    private const string UnknownTransactionTimeout = "pg_restore: error: could not execute query: ERROR:  unrecognized configuration parameter \"transaction_timeout\"";

    [Theory]
    [InlineData(13, true)]
    [InlineData(16, true)]
    [InlineData(17, false)]
    [InlineData(19, false)]
    public void TransactionTimeoutIsToleratedOnlyWhenTheTargetDoesNotKnowIt(int targetMajor, bool tolerated)
    {
        Assert.Equal(tolerated, RestoreSettingTolerance.IsTolerated(UnknownTransactionTimeout, targetMajor));
        Assert.Equal(tolerated, RestoreSettingTolerance.Applies(targetMajor));
    }

    [Theory]
    [InlineData("pg_restore: error: could not execute query: ERROR:  unrecognized configuration parameter \"statement_timeout\"")]
    [InlineData("pg_restore: error: could not execute query: ERROR:  permission denied for table secret")]
    [InlineData("pg_restore: error: could not execute query: ERROR:  relation \"transaction_timeout\" does not exist")]
    public void EveryOtherRestoreErrorIsStillAnError(string line)
        => Assert.False(RestoreSettingTolerance.IsTolerated(line, 13));

    [Fact]
    public void ACleanOrOnlyToleratedRunIsNotAFailure()
    {
        Assert.False(PostgreSqlBackupService.RestoreFailed(timedOut: false, exitCode: 0, exitOnError: true, errorCount: 0, toleratedCount: 0));
        Assert.False(PostgreSqlBackupService.RestoreFailed(timedOut: false, exitCode: 1, exitOnError: true, errorCount: 0, toleratedCount: 3));
        Assert.False(PostgreSqlBackupService.RestoreFailed(timedOut: false, exitCode: 1, exitOnError: false, errorCount: 2, toleratedCount: 0));
    }

    [Fact]
    public void AnyOtherErrorStillFailsTheRestore()
    {
        Assert.True(PostgreSqlBackupService.RestoreFailed(timedOut: false, exitCode: 1, exitOnError: true, errorCount: 1, toleratedCount: 3));
        Assert.True(PostgreSqlBackupService.RestoreFailed(timedOut: false, exitCode: 1, exitOnError: true, errorCount: 0, toleratedCount: 0));
        Assert.True(PostgreSqlBackupService.RestoreFailed(timedOut: true, exitCode: 0, exitOnError: false, errorCount: 0, toleratedCount: 0));
    }
}
