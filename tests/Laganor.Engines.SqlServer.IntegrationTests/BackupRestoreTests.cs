using Laganor.Core.Backup;
using Laganor.Core.Restore;
using Xunit;

namespace Laganor.Engines.SqlServer.IntegrationTests;

[Collection(SqlServerTestGroup.Name)]
[Trait("Category", "Integration")]
public sealed class BackupRestoreTests(SqlServerFixture fixture)
{
    private static readonly string[] _extensions = [SqlServerEngine.BackupExtension];

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static string NewFileName(string database)
        => BackupFileName.Create(database, DateTimeOffset.UnixEpoch.AddSeconds(Random.Shared.Next()), SqlServerEngine.BackupExtension);

    [Fact]
    public async Task FullBackupReportsProgressLandsOnTheAgentSideAndVerifies()
    {
        var progress = new List<int>();
        var fileName = NewFileName(SqlServerFixture.SmallDatabase);

        var path = await fixture.BackupAsync(
            fixture.AdminProfile(), SqlServerFixture.SmallDatabase, fileName, new SynchronousProgress<int>(progress.Add), cancellationToken: Token);

        Assert.Equal(Path.Combine(fixture.AgentStagingDirectory, fileName), path);
        Assert.True(new FileInfo(path).Length > 0);
        Assert.NotEmpty(progress);
        Assert.Equal(100, progress[^1]);
        Assert.Equal(progress.Order(), progress);

        await fixture.VerifyAsync(fixture.AdminProfile(), path, Token);
        File.Delete(path);
    }

    [Fact]
    public async Task BackupWithoutChecksumStillVerifies()
    {
        var server = fixture.AdminProfile();
        new SqlServerSettings { IntegratedSecurity = false, TrustServerCertificate = true, Checksum = false }.ApplyTo(server);

        var path = await fixture.BackupAsync(
            server, SqlServerFixture.OtherDatabase, NewFileName(SqlServerFixture.OtherDatabase), compression: false, cancellationToken: Token);
        await fixture.VerifyAsync(server, path, Token);

        File.Delete(path);
    }

    [Fact]
    public async Task VerifyRejectsACorruptFile()
    {
        var path = Path.Combine(fixture.AgentStagingDirectory, NewFileName("Corrupt"));
        await File.WriteAllBytesAsync(path, new byte[64 * 1024], Token);

        await Assert.ThrowsAnyAsync<Exception>(() => fixture.VerifyAsync(fixture.AdminProfile(), path, Token));

        File.Delete(path);
    }

    [Fact]
    public async Task RestoreAsNewDatabaseBringsBackTheKnownRow()
    {
        var server = fixture.AdminProfile();
        const string restored = "LaganorSmall_Restored";
        var path = await fixture.BackupAsync(
            server, SqlServerFixture.SmallDatabase, NewFileName(SqlServerFixture.SmallDatabase), cancellationToken: Token);

        try
        {
            var progress = new List<int>();
            await fixture.RestoreAsync(server, path, restored, new SynchronousProgress<int>(progress.Add), Token);

            Assert.Equal(SqlServerFixture.KnownRowName, await fixture.ScalarAsync("SELECT Name FROM dbo.Items WHERE Id = 42;", restored, Token));
            Assert.Equal(100, progress[^1]);
            var files = await fixture.ScalarAsync(
                $"SELECT STRING_AGG(physical_name, '|') FROM sys.master_files WHERE database_id = DB_ID(N'{restored}');",
                cancellationToken: Token) as string;
            Assert.Contains($"/{restored}_", files, StringComparison.Ordinal);
            Assert.Contains(".mdf", files, StringComparison.Ordinal);
            Assert.Contains(".ldf", files, StringComparison.Ordinal);
        }
        finally
        {
            await fixture.DropDatabaseIfExistsAsync(restored);
            File.Delete(path);
        }
    }

    [Fact]
    public async Task RestoreRefusesAnExistingDatabaseName()
    {
        var server = fixture.AdminProfile();
        var path = await fixture.BackupAsync(
            server, SqlServerFixture.OtherDatabase, NewFileName(SqlServerFixture.OtherDatabase), cancellationToken: Token);

        var ex = await Assert.ThrowsAsync<RestoreException>(() =>
            fixture.RestoreAsync(server, path, SqlServerFixture.SmallDatabase, cancellationToken: Token));

        Assert.Equal(RestoreFailures.TargetDatabaseExists, ex.Failure);
        Assert.Equal(SqlServerFixture.KnownRowName, await fixture.ScalarAsync(
            "SELECT Name FROM dbo.Items WHERE Id = 42;", SqlServerFixture.SmallDatabase, Token));
        File.Delete(path);
    }

    [Fact]
    public async Task NamesNeedingEscapingSurviveBackupVerifyAndRestore()
    {
        var server = fixture.AdminProfile();
        const string restored = "Copy ]of 'Weird";
        var fileName = NewFileName(SqlServerFixture.WeirdDatabase);

        var path = await fixture.BackupAsync(server, SqlServerFixture.WeirdDatabase, fileName, cancellationToken: Token);
        try
        {
            Assert.StartsWith("Weird ]Name 'q_", Path.GetFileName(path), StringComparison.Ordinal);
            Assert.True(BackupFileName.TryParse(Path.GetFileName(path), _extensions, out var parsed));
            Assert.Equal(SqlServerFixture.WeirdDatabase, parsed.Database);

            await fixture.VerifyAsync(server, path, Token);
            await fixture.RestoreAsync(server, path, restored, cancellationToken: Token);

            Assert.Equal(SqlServerFixture.KnownRowName, await fixture.ScalarAsync("SELECT Name FROM dbo.Items WHERE Id = 42;", restored, Token));
            Assert.Contains(await fixture.Catalog().ListDatabasesAsync(server, cancellationToken: Token), d => d.Name == restored);
        }
        finally
        {
            await fixture.DropDatabaseIfExistsAsync(restored);
            File.Delete(path);
        }
    }

    [Fact]
    public async Task MissingDatabaseFailsAndLeavesNoFile()
    {
        var fileName = NewFileName("NoSuchDatabase");

        await Assert.ThrowsAnyAsync<Exception>(() =>
            fixture.BackupAsync(fixture.AdminProfile(), "NoSuchDatabase", fileName, cancellationToken: Token));

        Assert.False(File.Exists(Path.Combine(fixture.AgentStagingDirectory, fileName)));
    }

    private sealed class SynchronousProgress<T>(Action<T> report) : IProgress<T>
    {
        public void Report(T value) => report(value);
    }
}
