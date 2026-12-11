using Laganor.Core.Backup;
using Laganor.Core.Chains;
using Laganor.Core.Engines;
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
