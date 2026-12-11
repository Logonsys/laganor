using Laganor.Core.Backup;
using Xunit;

namespace Laganor.Engines.SqlServer.IntegrationTests;

[Collection(SqlServerTestGroup.Name)]
[Trait("Category", "Integration")]
public sealed class CancellationTests(SqlServerFixture fixture)
{
    private const string LargeDatabase = "LaganorLarge";
    private const int FillerRows = 60_000;
    private const string RunningBackupQuery =
        "SELECT COUNT(*) FROM sys.dm_exec_requests WHERE command LIKE N'BACKUP%' AND database_id = DB_ID(N'" + LargeDatabase + "');";

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task RunningBackupCanBeCancelledAndLeavesNoFile()
    {
        await fixture.DropDatabaseIfExistsAsync(LargeDatabase);
        await fixture.ExecuteAsync($"CREATE DATABASE [{LargeDatabase}]; ALTER DATABASE [{LargeDatabase}] SET RECOVERY SIMPLE;", cancellationToken: Token);
        await fixture.ExecuteAsync(
            $"CREATE TABLE dbo.Filler (Id int IDENTITY PRIMARY KEY, Payload char(7000) NOT NULL); "
            + $"INSERT dbo.Filler WITH (TABLOCK) (Payload) SELECT TOP ({FillerRows}) REPLICATE('x', 7000) "
            + "FROM sys.all_objects a CROSS JOIN sys.all_objects b;",
            LargeDatabase,
            Token);

        var fileName = BackupFileName.Create(LargeDatabase, DateTimeOffset.UnixEpoch, SqlServerEngine.BackupExtension);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(Token);

        try
        {
            var backup = fixture.BackupAsync(
                fixture.AdminProfile(), LargeDatabase, fileName, compression: false, cancellationToken: cts.Token);

            var observedRunning = false;
            while (!backup.IsCompleted && !observedRunning)
            {
                observedRunning = await fixture.ScalarAsync(RunningBackupQuery, cancellationToken: Token) is > 0;
                if (!observedRunning)
                {
                    await Task.Delay(20, Token);
                }
            }

            Assert.True(observedRunning, "The backup finished before it could be observed running.");
            await cts.CancelAsync();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => backup);
            Assert.False(File.Exists(Path.Combine(fixture.AgentStagingDirectory, fileName)));
            Assert.Equal(0, await fixture.ScalarAsync(RunningBackupQuery, cancellationToken: Token));
        }
        finally
        {
            await fixture.DropDatabaseIfExistsAsync(LargeDatabase);
        }
    }
}
