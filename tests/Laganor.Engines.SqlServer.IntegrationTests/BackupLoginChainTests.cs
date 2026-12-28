using Laganor.Core.Backup;
using Laganor.Core.Chains;
using Laganor.Core.Configuration;
using Laganor.Core.Engines;
using Laganor.Core.Restore;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Laganor.Engines.SqlServer.IntegrationTests;

[Collection(SqlServerTestGroup.Name)]
[Trait("Category", "Integration")]
public sealed class BackupLoginChainTests(SqlServerFixture fixture) : IAsyncLifetime
{
    private readonly string _database = "LaganorLogin_" + Guid.NewGuid().ToString("N")[..8];
    private readonly List<string> _files = [];

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        var quoted = SqlStatements.QuoteIdentifier(_database);
        await fixture.ExecuteAsync($"CREATE DATABASE {quoted}; ALTER DATABASE {quoted} SET RECOVERY FULL;");
        var result = await fixture.Provisioner().EnsureBackupLoginAsync(
            fixture.AdminProfile(),
            fixture.AdminCredential,
            new BackupLoginRequest(SqlServerFixture.BackupLogin, IsIntegratedAccount: false, fixture.BackupLoginPassword),
            [_database],
            Token);
        Assert.True(result.Success, string.Join("; ", result.Failed.Select(f => f.ErrorDetail)));
    }

    public async ValueTask DisposeAsync()
    {
        await fixture.DropDatabaseIfExistsAsync(_database + "_copy");
        await fixture.DropDatabaseIfExistsAsync(_database);
        foreach (var file in _files)
        {
            File.Delete(file);
        }
    }

    private async Task<BackupArtifact> BackupAsync(BackupKind kind)
    {
        var server = fixture.BackupLoginProfile(_database);
        var extension = kind == BackupKind.Log ? SqlServerEngine.LogBackupExtension : SqlServerEngine.BackupExtension;
        var artifact = await fixture.BackupService().BackupAsync(
            new BackupRequest
            {
                Server = server,
                Database = _database,
                Method = new BackupMethod(kind, BackupUnit.Database, extension),
                Staging = fixture.StagingMap(server),
                FileName = $"{_database}_{kind}{extension}",
                CopyOnly = false,
            },
            cancellationToken: Token);
        _files.Add(artifact.Path);
        return artifact;
    }

    private async Task<(RestoreTargetFacts Facts, ConsistencyCheckResult Check, SqlServerRestore Restore, ServerProfile Server)> RestoreCopyAsync()
    {
        var full = await BackupAsync(BackupKind.Full);
        var server = fixture.BackupLoginProfile(_database);
        var restore = new SqlServerRestore(fixture.Connections, NullLogger<SqlServerRestore>.Instance);
        var query = new RestoreTargetQuery { Server = server, Database = _database + "_copy", OriginalDatabase = _database, OriginalOnTarget = true };
        var facts = await restore.InspectAsync(query, Token);
        var elsewhere = await restore.InspectAsync(query with { OriginalOnTarget = false }, Token);
        Assert.Null(elsewhere.CanCheckCopy);
        Assert.Null(elsewhere.CanRemoveCopy);
        await restore.RestoreAsync(
            new EngineRestoreRequest
            {
                Server = server,
                Staging = fixture.StagingMap(server),
                Steps = [new ChainRestoreStep(full.Path, new ChainArtifact("full", BackupKind.Full, false, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, full.Metadata))],
                Database = _database + "_copy",
            },
            cancellationToken: Token);
        return (facts, await restore.CheckAsync(server, _database + "_copy", Token), restore, server);
    }

    [Fact]
    public async Task AProvisionedBackupLoginRestoresACopyButMayNeitherCheckNorRemoveItAndIsToldBefore()
    {
        var (facts, check, restore, server) = await RestoreCopyAsync();

        Assert.True(facts.CanRestore);
        Assert.False(facts.CanCheckCopy);
        Assert.False(facts.CanRemoveCopy);
        Assert.Equal(RestoreCodes.CheckNotPermitted, check.NotRunCode);
        var refused = await Assert.ThrowsAsync<EngineOperationException>(() => restore.DropAsync(server, _database + "_copy", Token));
        Assert.Equal(RestoreCodes.RemovalNotPermitted, refused.Code);
        Assert.True(await restore.ExistsAsync(server, _database + "_copy", Token));

        var administrator = await restore.InspectAsync(
            new RestoreTargetQuery { Server = fixture.AdminProfile(_database), Database = _database + "_other", OriginalDatabase = _database, OriginalOnTarget = true },
            Token);
        Assert.True(administrator.CanCheckCopy);
        Assert.True(administrator.CanRemoveCopy);
    }

    [Fact]
    public async Task ABackupLoginThatOwnsTheDatabaseChecksAndRemovesTheCopy()
    {
        await fixture.ExecuteAsync($"ALTER ROLE db_owner ADD MEMBER {SqlStatements.QuoteIdentifier(SqlServerFixture.BackupLogin)};", _database, Token);

        var (facts, check, restore, server) = await RestoreCopyAsync();

        Assert.True(facts.CanCheckCopy);
        Assert.True(facts.CanRemoveCopy);
        Assert.True(check.Passed, check.Detail);
        await restore.DropAsync(server, _database + "_copy", Token);
        Assert.False(await restore.ExistsAsync(server, _database + "_copy", Token));
    }

    [Fact]
    public async Task AProvisionedBackupLoginTakesChainedBackupsAndReadsTheLiveChain()
    {
        var full = await BackupAsync(BackupKind.Full);
        var log = await BackupAsync(BackupKind.Log);
        var differential = await BackupAsync(BackupKind.Differential);

        Assert.Contains(SqlServerChainMetadata.LastLsn, full.Metadata.Keys);
        Assert.Contains(SqlServerChainMetadata.FirstLsn, log.Metadata.Keys);
        Assert.Contains(SqlServerChainMetadata.DifferentialBaseGuid, differential.Metadata.Keys);
        var fullArtifact = new ChainArtifact("full", BackupKind.Full, false, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, full.Metadata);
        var logArtifact = new ChainArtifact("log", BackupKind.Log, false, DateTimeOffset.UnixEpoch.AddMinutes(1), DateTimeOffset.UnixEpoch.AddMinutes(1), log.Metadata);
        var chain = new SqlServerChain(fixture.Connections, NullLogger<SqlServerChain>.Instance);
        Assert.Equal(LogFit.Continues, chain.FitLog(fullArtifact, logArtifact));

        var check = await chain.CheckAsync(
            new ChainCheckRequest
            {
                Server = fixture.BackupLoginProfile(_database),
                Database = _database,
                Kind = BackupKind.Log,
                Candidates = [new ChainCandidate(logArtifact, true), new ChainCandidate(fullArtifact, true)],
            },
            Token);
        Assert.True(check.Intact, check.BreakCode);
        Assert.Equal("log", check.ParentArtifactId);
    }
}
