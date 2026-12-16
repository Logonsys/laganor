using Laganor.Core.Backup;
using Laganor.Core.Preflight;
using Laganor.Core.Engines;
using Xunit;

namespace Laganor.Engines.SqlServer.IntegrationTests;

[Collection(SqlServerTestGroup.Name)]
[Trait("Category", "Integration")]
public sealed class ProvisionerAndPreflightTests(SqlServerFixture fixture)
{
    private static readonly string[] _unreachablePathErrors = ["2", "3", "5"];

    private static readonly string[] _unreachablePathFindings =
        [PreflightFindings.ServerWritePathNotFound, PreflightFindings.ServerWriteAccessDenied];

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static PreflightCheck Single(PreflightReport report, string kind)
        => Assert.Single(report.Checks, c => c.Kind == kind);

    [Fact]
    public async Task ProvisionedLowPrivilegeLoginCanBackUpOnlyGrantedDatabases()
    {
        var first = await fixture.EnsureBackupLoginAsync(Token);
        var second = await fixture.EnsureBackupLoginAsync(Token);

        Assert.True(first.Success, string.Join("; ", first.Failed.Select(f => f.ErrorDetail)));
        Assert.Equal(3, first.Granted.Count);
        Assert.False(second.LoginCreated);
        Assert.True(second.Success);

        var server = fixture.BackupLoginProfile();
        var catalog = fixture.Catalog();
        var environment = await catalog.GetSqlServerEnvironmentAsync(server, cancellationToken: Token);
        Assert.Equal(SqlServerFixture.BackupLogin, environment.LoginName);
        Assert.False(environment.IsSysAdmin);
        Assert.True(environment.MayVerifyBackups);

        var access = await catalog.GetBackupAccessAsync(
            server, [SqlServerFixture.SmallDatabase, SqlServerFixture.WeirdDatabase, SqlServerFixture.OtherDatabase, "missing"], Token);
        Assert.Equal([true, true, false, false], access.Select(a => a.CanBackup));

        var listed = await catalog.ListDatabasesAsync(server, cancellationToken: Token);
        Assert.Contains(listed, d => d.Name == SqlServerFixture.WeirdDatabase && d.SizeBytes > 0);

        var path = await fixture.BackupAsync(
            server, SqlServerFixture.WeirdDatabase, FileName(SqlServerFixture.WeirdDatabase), cancellationToken: Token);
        Assert.True(File.Exists(path));
        await fixture.VerifyAsync(server, path, Token);
        File.Delete(path);

        await Assert.ThrowsAnyAsync<Exception>(() => fixture.BackupAsync(
            server, SqlServerFixture.OtherDatabase, FileName(SqlServerFixture.OtherDatabase), cancellationToken: Token));
    }

    [Fact]
    public async Task ALoginCreatedAgainTakesOverItsOrphanedDatabaseUser()
    {
        const string login = "laganor_orphan_it";
        var request = new BackupLoginRequest(login, IsIntegratedAccount: false, "Pw-Orphan-123!aZ");
        var first = await fixture.Provisioner().EnsureBackupLoginAsync(fixture.AdminProfile(), fixture.AdminCredential, request, [SqlServerFixture.SmallDatabase], Token);
        await fixture.ExecuteAsync($"DROP LOGIN [{login}];", cancellationToken: Token);

        var again = await fixture.Provisioner().EnsureBackupLoginAsync(fixture.AdminProfile(), fixture.AdminCredential, request, [SqlServerFixture.SmallDatabase], Token);

        Assert.True(first.Success);
        Assert.True(again.LoginCreated);
        Assert.True(again.Success, string.Join("; ", again.Failed.Select(f => f.ErrorDetail)));
        Assert.Equal(1, await fixture.ScalarAsync($"SELECT COUNT(*) FROM sys.database_principals WHERE name = N'{login}' AND sid = SUSER_SID(N'{login}');", SqlServerFixture.SmallDatabase, Token));
        await fixture.ExecuteAsync($"USE [{SqlServerFixture.SmallDatabase}]; DROP USER [{login}]; USE master; DROP LOGIN [{login}];", cancellationToken: Token);
    }

    [Fact]
    public async Task ProvisionerRequiresASysAdmin()
    {
        await fixture.EnsureBackupLoginAsync(Token);

        var ex = await Assert.ThrowsAsync<EngineOperationException>(() => fixture.Provisioner().EnsureBackupLoginAsync(
            fixture.AdminProfile(),
            TransientCredential.WithPassword(SqlServerFixture.BackupLogin, fixture.BackupLoginPassword),
            new BackupLoginRequest("someone_else", IsIntegratedAccount: false, "Pw-Someone-123!"),
            [SqlServerFixture.SmallDatabase],
            Token));

        Assert.Equal(SqlServerErrorCodes.AdminNotSysAdmin, ex.Code);
    }

    [Fact]
    public async Task PreflightHappyPathIsReady()
    {
        var progress = new List<PreflightCheck>();

        var report = await fixture.Preflight().RunAsync(
            fixture.AdminProfile(SqlServerFixture.SmallDatabase), new SynchronousProgress<PreflightCheck>(progress.Add), Token);

        Assert.True(report.Ready, Describe(report));
        Assert.Equal(report.Checks, progress);
        Assert.Equal(PreflightFindings.Connected, Single(report, PreflightCheckKinds.Connection).Finding);
        Assert.Equal(PreflightFindings.ServerLocationUnknown, Single(report, PreflightCheckKinds.ServerLocation).Finding);
        Assert.Equal(PreflightFindings.ScopeOk, Single(report, PreflightCheckKinds.Scope).Finding);
        Assert.Equal(SqlServerPreflightFindings.BackupPermissionGrantedSysAdmin, Single(report, PreflightCheckKinds.BackupPermission).Finding);
        Assert.Equal(PreflightFindings.StagingWritable, Single(report, PreflightCheckKinds.Staging).Finding);

        var write = Single(report, PreflightCheckKinds.ServerWriteAccess);
        Assert.Equal(PreflightFindings.ServerWriteOk, write.Finding);
        Assert.StartsWith(SqlServerFixture.SqlServerStagingDirectory + "/" + SqlServerPreflight.ProbeFilePrefix,
            write.Arguments![PreflightArguments.ServerPath], StringComparison.Ordinal);
        Assert.Equal(CheckStatus.Ok, Single(report, PreflightCheckKinds.DiskSpace).Status);
        Assert.Empty(Directory.GetFiles(fixture.AgentStagingDirectory, SqlServerPreflight.ProbeFilePrefix + "*"));
        Assert.NotNull(report.Environment);
    }

    [Fact]
    public async Task PreflightReportsAnUnreachableSqlServerPath()
    {
        var server = fixture.AdminProfile(SqlServerFixture.SmallDatabase);
        server.ServerStagingDirectory = "/laganor/does-not-exist";

        var report = await fixture.Preflight().RunAsync(server, cancellationToken: Token);

        var write = Single(report, PreflightCheckKinds.ServerWriteAccess);
        Assert.Equal(CheckStatus.Error, write.Status);
        Assert.Contains(write.Finding, _unreachablePathFindings);
        Assert.Contains(write.Arguments![PreflightArguments.OperatingSystemError], _unreachablePathErrors);
        Assert.Equal("3201", write.Arguments[SqlServerPreflightArguments.ErrorNumber]);
        Assert.NotNull(write.Detail);
        Assert.False(report.Ready);
    }

    [Fact]
    public async Task PreflightReportsASqlServerPathThatIsNotTheAgentFolder()
    {
        var server = fixture.AdminProfile(SqlServerFixture.SmallDatabase);
        server.ServerStagingDirectory = "/tmp";

        var report = await fixture.Preflight().RunAsync(server, cancellationToken: Token);

        Assert.Equal(PreflightFindings.ServerWriteOk, Single(report, PreflightCheckKinds.ServerWriteAccess).Finding);
        Assert.Equal(PreflightFindings.ServerWriteFileNotVisible, Single(report, PreflightCheckKinds.ServerFileReadable).Finding);
        Assert.False(report.Ready);
    }

    [Fact]
    public async Task PreflightReportsALoginWithoutBackupPermission()
    {
        await fixture.EnsureBackupLoginAsync(Token);
        var server = fixture.BackupLoginProfile(SqlServerFixture.SmallDatabase, SqlServerFixture.OtherDatabase);

        var report = await fixture.Preflight().RunAsync(server, cancellationToken: Token);

        var permission = Single(report, PreflightCheckKinds.BackupPermission);
        Assert.Equal(CheckStatus.Error, permission.Status);
        Assert.Equal(SqlServerPreflightFindings.BackupPermissionDenied, permission.Finding);
        Assert.Equal(SqlServerFixture.OtherDatabase, permission.Arguments![PreflightArguments.Databases]);
        Assert.Equal(SqlServerFixture.BackupLogin, permission.Arguments[PreflightArguments.LoginName]);
        Assert.Equal(PreflightFindings.ServerWriteOk, Single(report, PreflightCheckKinds.ServerWriteAccess).Finding);
        Assert.False(report.Ready);
    }

    [Fact]
    public async Task PreflightWarnsWhenTheLoginMayBackUpButNotVerify()
    {
        await fixture.EnsureBackupLoginAsync(Token);
        var login = SqlStatements.QuoteIdentifier(SqlServerFixture.BackupLogin);
        await fixture.ExecuteAsync($"REVOKE CREATE ANY DATABASE FROM {login};", cancellationToken: Token);
        try
        {
            var server = fixture.BackupLoginProfile(SqlServerFixture.SmallDatabase);

            var report = await fixture.Preflight().RunAsync(server, cancellationToken: Token);

            var verify = Single(report, SqlServerPreflightChecks.VerifyPermission);
            Assert.Equal(CheckStatus.Warning, verify.Status);
            Assert.Equal(SqlServerPreflightFindings.VerifyPermissionMissing, verify.Finding);
            Assert.Equal(CheckStatus.Ok, Single(report, PreflightCheckKinds.BackupPermission).Status);
            var path = await fixture.BackupAsync(
                server, SqlServerFixture.SmallDatabase, FileName(SqlServerFixture.SmallDatabase), cancellationToken: Token);
            await Assert.ThrowsAnyAsync<Exception>(() => fixture.VerifyAsync(server, path, Token));
            File.Delete(path);
        }
        finally
        {
            await fixture.ExecuteAsync($"GRANT CREATE ANY DATABASE TO {login};", cancellationToken: Token);
        }
    }

    [Fact]
    public async Task PreflightReportsAFailedConnection()
    {
        var server = fixture.Profile("it-wrong", "sa", "missing-secret");

        var report = await fixture.Preflight().RunAsync(server, cancellationToken: Token);

        Assert.Equal(PreflightFindings.ConnectionFailed, Assert.Single(report.Checks).Finding);
    }

    private static string FileName(string database)
        => BackupFileName.Create(database, DateTimeOffset.UnixEpoch, SqlServerEngine.BackupExtension);

    private static string Describe(PreflightReport report)
        => string.Join(Environment.NewLine, report.Checks.Select(c => $"{c.Kind} {c.Status} {c.Finding} {c.Detail}"));

    private sealed class SynchronousProgress<T>(Action<T> report) : IProgress<T>
    {
        public void Report(T value) => report(value);
    }
}
