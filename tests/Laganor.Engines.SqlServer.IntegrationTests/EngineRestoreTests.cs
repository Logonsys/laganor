using Laganor.Core.Chains;
using Laganor.Core.Configuration;
using Laganor.Core.Engines;
using Laganor.Core.Restore;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Laganor.Engines.SqlServer.IntegrationTests;

[Collection(SqlServerTestGroup.Name)]
[Trait("Category", "Integration")]
public sealed class EngineRestoreTests(SqlServerFixture fixture) : IAsyncLifetime
{
    private static readonly int[] _allRows = [1, 2, 3, 4, 5];
    private static readonly int[] _rowsAtThePoint = [1, 2, 3, 4];
    private static readonly int[] _rowsOfTheFull = [1];

    private readonly string _database = "LaganorRestore_" + Guid.NewGuid().ToString("N")[..8];
    private readonly List<string> _files = [];
    private readonly List<string> _restored = [];
    private int _sequence;

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private SqlServerRestore Restore => new(fixture.Connections, NullLogger<SqlServerRestore>.Instance);

    private ServerProfile Server => fixture.AdminProfile(_database);

    public async ValueTask InitializeAsync()
    {
        var quoted = SqlStatements.QuoteIdentifier(_database);
        await fixture.ExecuteAsync($"CREATE DATABASE {quoted}; ALTER DATABASE {quoted} SET RECOVERY FULL;");
        await fixture.ExecuteAsync("CREATE TABLE dbo.Items (Id int NOT NULL PRIMARY KEY, Name nvarchar(64) NOT NULL);", _database);
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var database in _restored.Append(_database))
        {
            await fixture.DropDatabaseIfExistsAsync(database);
        }

        foreach (var file in _files)
        {
            File.Delete(file);
        }
    }

    private async Task InsertAsync(int id) => await fixture.ExecuteAsync($"INSERT dbo.Items (Id, Name) VALUES ({id}, N'row-{id}');", _database, Token);

    private async Task<ChainRestoreStep> BackupAsync(BackupKind kind)
    {
        var extension = kind == BackupKind.Log ? SqlServerEngine.LogBackupExtension : SqlServerEngine.BackupExtension;
        var fileName = $"{_database}_{Interlocked.Increment(ref _sequence):000}{extension}";
        var started = DateTimeOffset.UtcNow;
        var artifact = await fixture.BackupService().BackupAsync(
            new BackupRequest
            {
                Server = Server,
                Database = _database,
                Method = new BackupMethod(kind, BackupUnit.Database, extension),
                Staging = fixture.StagingMap(Server),
                FileName = fileName,
                CopyOnly = false,
            },
            cancellationToken: Token);
        _files.Add(artifact.Path);
        return new ChainRestoreStep(artifact.Path, new ChainArtifact(fileName, kind, false, started, DateTimeOffset.UtcNow, artifact.Metadata));
    }

    private async Task<DateTimeOffset> ServerUtcNowAsync()
    {
        var value = (DateTime)(await fixture.ScalarAsync("SELECT SYSUTCDATETIME();", cancellationToken: Token))!;
        return new DateTimeOffset(DateTime.SpecifyKind(value, DateTimeKind.Utc));
    }

    private async Task<int[]> RowsAsync(string database)
    {
        var ids = (string?)await fixture.ScalarAsync("SELECT STRING_AGG(CAST(Id AS nvarchar(10)), ',') WITHIN GROUP (ORDER BY Id) FROM dbo.Items;", database, Token) ?? "";
        return [.. ids.Split(',', StringSplitOptions.RemoveEmptyEntries).Select(int.Parse)];
    }

    private async Task RestoreAsync(string database, RestoreMode mode, DateTimeOffset? stopAt, bool leaveRestoring, RestoreFilePlacement placement, params ChainRestoreStep[] steps)
    {
        if (mode == RestoreMode.NewDatabase)
        {
            _restored.Add(database);
        }

        await Restore.RestoreAsync(
            new EngineRestoreRequest
            {
                Server = Server,
                Staging = fixture.StagingMap(Server),
                Steps = steps,
                Database = database,
                Mode = mode,
                StopAtUtc = stopAt,
                LeaveRestoring = leaveRestoring,
                Placement = placement,
            },
            cancellationToken: Token);
    }

    private async Task<(ChainRestoreStep Full, ChainRestoreStep Differential, ChainRestoreStep Log1, ChainRestoreStep Log2, DateTimeOffset Point)> ChainAsync()
    {
        await InsertAsync(1);
        var full = await BackupAsync(BackupKind.Full);
        await InsertAsync(2);
        var differential = await BackupAsync(BackupKind.Differential);
        await InsertAsync(3);
        var log1 = await BackupAsync(BackupKind.Log);
        await InsertAsync(4);
        await Task.Delay(1500, Token);
        var point = await ServerUtcNowAsync();
        await Task.Delay(1500, Token);
        await InsertAsync(5);
        var log2 = await BackupAsync(BackupKind.Log);
        return (full, differential, log1, log2, point);
    }

    [Fact]
    public async Task ANewDatabaseIsRestoredToTheLatestPointAndToAPointInTimeAndChecked()
    {
        var (full, differential, log1, log2, point) = await ChainAsync();
        Assert.NotEmpty(SqlServerRestore.FilesFrom(full.Artifact.Metadata));

        await RestoreAsync(_database + "_latest", RestoreMode.NewDatabase, null, false, RestoreFilePlacement.ServerDefault, full, differential, log1, log2);
        await RestoreAsync(_database + "_point", RestoreMode.NewDatabase, point, false, RestoreFilePlacement.Original, full, differential, log1, log2);

        Assert.Equal(_allRows, await RowsAsync(_database + "_latest"));
        Assert.Equal(_rowsAtThePoint, await RowsAsync(_database + "_point"));
        Assert.True((await Restore.CheckAsync(Server, _database + "_point", Token)).Passed);
        var facts = await Restore.InspectAsync(new RestoreTargetQuery { Server = Server, Database = _database + "_point" }, Token);
        Assert.True(facts is { Reachable: true, DatabaseExists: true, CanRestore: true });
        var taken = await Assert.ThrowsAsync<RestoreException>(() => RestoreAsync(_database + "_point", RestoreMode.NewDatabase, null, false, RestoreFilePlacement.ServerDefault, full));
        Assert.Equal(RestoreFailures.TargetDatabaseExists, taken.Failure);
    }

    [Fact]
    public async Task ReplacingOverwritesTheExistingDatabaseInPlace()
    {
        var (full, differential, log1, log2, point) = await ChainAsync();
        await InsertAsync(99);
        var facts = await Restore.InspectAsync(new RestoreTargetQuery { Server = Server, Database = _database, Mode = RestoreMode.Replace, Placement = RestoreFilePlacement.Original }, Token);
        Assert.True(facts is { DatabaseExists: true, CanRestore: true });

        await RestoreAsync(_database, RestoreMode.Replace, point, false, RestoreFilePlacement.Original, full, differential, log1, log2);

        Assert.Equal(_rowsAtThePoint, await RowsAsync(_database));
    }

    [Fact]
    public async Task ADatabaseCanBeLeftRestoringAndIsDroppedCleanly()
    {
        await InsertAsync(1);
        var full = await BackupAsync(BackupKind.Full);
        var name = _database + "_restoring";

        await RestoreAsync(name, RestoreMode.NewDatabase, null, true, RestoreFilePlacement.ServerDefault, full);

        Assert.Equal(SqlServerRestore.RestoringState, await fixture.ScalarAsync($"SELECT state_desc FROM sys.databases WHERE name = N'{name}';", cancellationToken: Token));
        Assert.True(await Restore.ExistsAsync(Server, name, Token));
        await Restore.DropAsync(Server, name, Token);
        Assert.False(await Restore.ExistsAsync(Server, name, Token));
    }

    [Fact]
    public async Task AChosenFolderThatDoesNotExistIsReportedAndNamesAreValidated()
    {
        var facts = await Restore.InspectAsync(
            new RestoreTargetQuery { Server = Server, Database = _database + "_x", Placement = RestoreFilePlacement.Chosen, DataFolder = "/no/such/folder/" },
            Token);

        Assert.Equal("/no/such/folder/", facts.MissingFolder);
        Assert.Equal(SqlServerRestoreCodes.NameReserved, Restore.ValidateName("master"));
        Assert.Equal(RestoreCodes.NameInvalid, Restore.ValidateName(" padded"));
        Assert.Null(Restore.ValidateName("Billing_restore_1201"));
    }

    [Fact]
    public async Task AFullBackupAloneRestoresIntoANewDatabase()
    {
        await InsertAsync(1);
        var full = await BackupAsync(BackupKind.Full);
        await InsertAsync(2);

        await RestoreAsync(_database + "_full", RestoreMode.NewDatabase, null, false, RestoreFilePlacement.ServerDefault, full);

        Assert.Equal(_rowsOfTheFull, await RowsAsync(_database + "_full"));
    }
}
