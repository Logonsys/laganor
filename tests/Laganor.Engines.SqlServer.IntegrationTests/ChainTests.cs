using Laganor.Core.Backup;
using Laganor.Core.Chains;
using Laganor.Core.Configuration;
using Laganor.Core.Engines;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Laganor.Engines.SqlServer.IntegrationTests;

[Collection(SqlServerTestGroup.Name)]
[Trait("Category", "Integration")]
public sealed class ChainTests(SqlServerFixture fixture) : IAsyncLifetime
{
    private static readonly int[] _allRows = [1, 2, 3, 4, 5];
    private static readonly int[] _rowsAtThePoint = [1, 2, 3, 4];

    private readonly string _database = "LaganorChain_" + Guid.NewGuid().ToString("N")[..8];
    private readonly List<string> _files = [];
    private readonly List<string> _restored = [];
    private int _sequence;

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private SqlServerChain Chain => new(fixture.Connections, NullLogger<SqlServerChain>.Instance);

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

    private async Task<ChainArtifact> BackupAsync(BackupKind kind, bool? copyOnly = false)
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
                Compression = true,
                CopyOnly = copyOnly,
            },
            cancellationToken: Token);
        _files.Add(artifact.Path);
        Assert.Equal(kind == BackupKind.Full && copyOnly == true, artifact.CopyOnly);
        return new ChainArtifact(fileName, kind, artifact.CopyOnly ?? false, started, DateTimeOffset.UtcNow, artifact.Metadata);
    }

    private async Task<DateTimeOffset> ServerUtcNowAsync()
    {
        var value = (DateTime)(await fixture.ScalarAsync("SELECT SYSUTCDATETIME();", cancellationToken: Token))!;
        return new DateTimeOffset(DateTime.SpecifyKind(value, DateTimeKind.Utc));
    }

    private Task<ChainCheckResult> CheckAsync(BackupKind kind, params (ChainArtifact Artifact, bool Stored)[] candidates)
        => Chain.CheckAsync(
            new ChainCheckRequest
            {
                Server = Server,
                Database = _database,
                Kind = kind,
                Candidates = [.. candidates.Select(c => new ChainCandidate(c.Artifact, c.Stored)).OrderByDescending(c => c.Artifact.StartedUtc)],
            },
            Token);

    private async Task<int[]> RestoreAsync(string name, DateTimeOffset? stopAt, params ChainArtifact[] steps)
    {
        _restored.Add(name);
        await Chain.RestoreChainAsync(
            new ChainRestoreRequest
            {
                Server = Server,
                Staging = fixture.StagingMap(Server),
                Steps = [.. steps.Select(s => new ChainRestoreStep(Path.Combine(fixture.AgentStagingDirectory, s.ArtifactId), s))],
                NewDatabaseName = name,
                StopAtUtc = stopAt,
            },
            cancellationToken: Token);
        var ids = (string?)await fixture.ScalarAsync("SELECT STRING_AGG(CAST(Id AS nvarchar(10)), ',') WITHIN GROUP (ORDER BY Id) FROM dbo.Items;", name, Token) ?? "";
        return [.. ids.Split(',', StringSplitOptions.RemoveEmptyEntries).Select(int.Parse)];
    }

    [Fact]
    public async Task AFullADifferentialAndLogsRestoreToTheLatestPointAndToAPointInTime()
    {
        await InsertAsync(1);
        var full = await BackupAsync(BackupKind.Full);
        await InsertAsync(2);
        var differential = await BackupAsync(BackupKind.Differential);
        await InsertAsync(3);
        var log1 = await BackupAsync(BackupKind.Log);
        await InsertAsync(4);
        await Task.Delay(1500, Token);
        var pointInTime = await ServerUtcNowAsync();
        await Task.Delay(1500, Token);
        await InsertAsync(5);
        var log2 = await BackupAsync(BackupKind.Log);

        Assert.True(Chain.IsDifferentialBase(full, differential));
        Assert.Equal(LogFit.Continues, Chain.FitLog(differential, log1));
        Assert.Equal(LogFit.Continues, Chain.FitLog(full, log1));
        Assert.Equal(LogFit.Continues, Chain.FitLog(log1, log2));
        Assert.Equal(LogFit.Gap, Chain.FitLog(full, log2));
        Assert.Equal(LogFit.Before, Chain.FitLog(log2, log1));
        Assert.Contains(SqlServerChainMetadata.FirstLsn, log2.Metadata.Keys);
        Assert.Equal("FULL", log2.Metadata[SqlServerChainMetadata.RecoveryModel]);

        var latest = await RestoreAsync(_database + "_latest", null, full, differential, log1, log2);
        var point = await RestoreAsync(_database + "_point", pointInTime, full, differential, log1, log2);
        var logsOnly = await RestoreAsync(_database + "_logs", null, full, log1, log2);
        Assert.Equal(_allRows, latest);
        Assert.Equal(_rowsAtThePoint, point);
        Assert.Equal(_allRows, logsOnly);
    }

    [Fact]
    public async Task TheLiveChainKnowsTheBaseThePreviousLogAndBackupsTakenElsewhere()
    {
        Assert.Equal(SqlServerChainCodes.LogChainNotStarted, (await CheckAsync(BackupKind.Log)).BreakCode);
        Assert.Equal(ChainCodes.NoBase, (await CheckAsync(BackupKind.Differential)).BreakCode);

        var full = await BackupAsync(BackupKind.Full);
        var firstLog = await CheckAsync(BackupKind.Log, (full, true));
        Assert.True(firstLog.Intact);
        Assert.Equal(full.ArtifactId, firstLog.ParentArtifactId);
        Assert.Equal(ChainCodes.BaseFailed, (await CheckAsync(BackupKind.Differential, (full, false))).BreakCode);
        Assert.Equal(full.ArtifactId, (await CheckAsync(BackupKind.Differential, (full, true))).ParentArtifactId);

        var log = await BackupAsync(BackupKind.Log);
        var next = await CheckAsync(BackupKind.Log, (full, true), (log, true));
        Assert.Equal(log.ArtifactId, next.ParentArtifactId);

        var copyOnly = await BackupAsync(BackupKind.Full, copyOnly: true);
        Assert.Equal(full.ArtifactId, (await CheckAsync(BackupKind.Differential, (full, true), (copyOnly, true))).ParentArtifactId);

        var outsideLog = Path.Combine(fixture.AgentStagingDirectory, _database + "_outside.trn");
        _files.Add(outsideLog);
        await fixture.ExecuteAsync($"BACKUP LOG {SqlStatements.QuoteIdentifier(_database)} TO DISK = N'{SqlServerFixture.SqlServerStagingDirectory}/{_database}_outside.trn' WITH INIT;", cancellationToken: Token);
        Assert.Equal(ChainCodes.ForeignBackup, (await CheckAsync(BackupKind.Log, (full, true), (log, true))).BreakCode);

        var outsideFull = Path.Combine(fixture.AgentStagingDirectory, _database + "_outside.bak");
        _files.Add(outsideFull);
        await fixture.ExecuteAsync($"BACKUP DATABASE {SqlStatements.QuoteIdentifier(_database)} TO DISK = N'{SqlServerFixture.SqlServerStagingDirectory}/{_database}_outside.bak' WITH INIT;", cancellationToken: Token);
        Assert.Equal(ChainCodes.ForeignBackup, (await CheckAsync(BackupKind.Differential, (full, true))).BreakCode);

        var repaired = await BackupAsync(BackupKind.Full);
        Assert.Equal(repaired.ArtifactId, (await CheckAsync(BackupKind.Log, (full, true), (log, true), (repaired, true))).ParentArtifactId);
    }

    [Fact]
    public async Task ChangingTheRecoveryModelBreaksTheLogChainAndSimpleDatabasesCannotTakeLogs()
    {
        var full = await BackupAsync(BackupKind.Full);
        var log = await BackupAsync(BackupKind.Log);
        var quoted = SqlStatements.QuoteIdentifier(_database);

        await fixture.ExecuteAsync($"ALTER DATABASE {quoted} SET RECOVERY SIMPLE;", cancellationToken: Token);
        Assert.Equal(SqlServerChainCodes.RecoveryModelSimple, (await CheckAsync(BackupKind.Log, (full, true), (log, true))).BreakCode);
        await fixture.ExecuteAsync($"ALTER DATABASE {quoted} SET RECOVERY FULL;", cancellationToken: Token);
        Assert.Equal(SqlServerChainCodes.RecoveryModelChanged, (await CheckAsync(BackupKind.Log, (full, true), (log, true))).BreakCode);

        var databases = await fixture.Catalog().ListDatabasesAsync(fixture.AdminProfile(), cancellationToken: Token);
        Assert.Equal(SqlServerChainCodes.RecoveryModelSimple, databases.Single(d => d.Name == SqlServerFixture.SmallDatabase).IneligibleReason(BackupKind.Log));
        Assert.Null(databases.Single(d => d.Name == _database).IneligibleReason(BackupKind.Log));
        Assert.Equal(SqlServerChainCodes.MasterFullOnly, databases.Single(d => d.Name == "master").IneligibleReason(BackupKind.Differential));
    }
}
