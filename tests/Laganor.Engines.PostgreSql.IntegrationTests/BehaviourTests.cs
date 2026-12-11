using System.Diagnostics;
using Laganor.Core.Catalog;
using Laganor.Core.Engines;
using Laganor.Core.Preflight;
using Laganor.Core.Restore;
using Laganor.Engines.PostgreSql.Tools;
using Npgsql;
using Xunit;

namespace Laganor.Engines.PostgreSql.IntegrationTests;

[Collection(Postgres19Group.Name)]
[Trait("Category", "Integration")]
public sealed class BehaviourTests(Postgres19Fixture fixture)
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task ThePreflightOfASuperuserIsReady()
    {
        fixture.RequireTools();

        var report = await fixture.Preflight().RunAsync(fixture.AdminProfile(SeededPostgreSqlFixture.AppDatabase), cancellationToken: Token);

        Assert.True(report.Ready, string.Join("; ", report.Checks.Where(c => c.Status == CheckStatus.Error).Select(c => $"{c.Finding} {c.Detail}")));
        Assert.Equal(PostgreSqlPreflightFindings.BackupPermissionSuperuser, Find(report, PreflightCheckKinds.BackupPermission).Finding);
        Assert.Equal(PostgreSqlPreflightFindings.LargeObjectsReadable, Find(report, PostgreSqlPreflightChecks.LargeObjects).Finding);
        Assert.Equal(PostgreSqlPreflightFindings.ClientToolsOk, Find(report, PostgreSqlPreflightChecks.ClientTools).Finding);
        Assert.Equal(PostgreSqlPreflightFindings.Primary, Find(report, PostgreSqlPreflightChecks.Standby).Finding);
        Assert.Equal(PostgreSqlPreflightFindings.ServerVersionSupported, Find(report, PostgreSqlPreflightChecks.ServerVersion).Finding);
    }

    [Fact]
    public async Task ARoleWithoutReadAccessIsCaughtByThePreflightAndTheDumpFailsWithItsCode()
    {
        fixture.RequireTools();
        var secret = await fixture.CreateLoginAsync("laganor_limited", "Lim-1-pass");
        var server = fixture.Profile("it-limited", "laganor_limited", secret, SeededPostgreSqlFixture.AppDatabase);

        var report = await fixture.Preflight().RunAsync(server, cancellationToken: Token);
        var dump = await Assert.ThrowsAsync<EngineOperationException>(() => fixture.BackupAsync(server, SeededPostgreSqlFixture.AppDatabase, cancellationToken: Token));
        var globals = await fixture.BackupAsync(server, ArtifactNames.GlobalsUnitName, cancellationToken: Token);
        File.Delete(globals.Path);

        var permission = Find(report, PreflightCheckKinds.BackupPermission);
        Assert.Equal(PostgreSqlPreflightFindings.TablesNotReadable, permission.Finding);
        Assert.Contains(SeededPostgreSqlFixture.Table, permission.Arguments![PostgreSqlPreflightArguments.Tables], StringComparison.Ordinal);
        Assert.Equal(PostgreSqlPreflightFindings.LargeObjectsNotReadable, Find(report, PostgreSqlPreflightChecks.LargeObjects).Finding);
        Assert.Equal(PostgreSqlPreflightFindings.GlobalsWithoutRolePasswords, Find(report, PostgreSqlPreflightChecks.Globals).Finding);
        Assert.False(report.Ready);
        Assert.Equal(PostgreSqlErrorCodes.PermissionDenied, dump.Code);
        Assert.Empty(fixture.StagingFiles());
        Assert.Equal(PostgreSqlMetadataKeys.RolePasswordsOmitted, globals.Metadata[PostgreSqlMetadataKeys.RolePasswords]);
    }

    [Fact]
    public async Task RowLevelSecurityIsDetectedAndBypassRlsLetsTheDumpThrough()
    {
        fixture.RequireTools();
        const string database = "laganor_rls";
        await fixture.ExecuteAsync($"DROP DATABASE IF EXISTS {database}; ");
        await fixture.ExecuteAsync($"CREATE DATABASE {database}");
        await fixture.ExecuteAsync(
            """
            CREATE TABLE public.tenant_rows (tenant text, payload text);
            INSERT INTO public.tenant_rows VALUES ('a', 'one'), ('b', 'two');
            ALTER TABLE public.tenant_rows ENABLE ROW LEVEL SECURITY;
            CREATE POLICY only_a ON public.tenant_rows USING (tenant = 'a');
            """,
            database);
        var secret = await fixture.CreateLoginAsync("laganor_reader", "Rdr-1-pass", "NOBYPASSRLS");
        await fixture.ExecuteAsync("GRANT pg_read_all_data TO laganor_reader");
        var server = fixture.Profile("it-reader", "laganor_reader", secret, database);

        var blocked = await fixture.Preflight().RunAsync(server, cancellationToken: Token);
        var failure = await Assert.ThrowsAsync<EngineOperationException>(() => fixture.BackupAsync(server, database, cancellationToken: Token));
        await fixture.ExecuteAsync("ALTER ROLE laganor_reader BYPASSRLS");
        var bypassed = await fixture.Preflight().RunAsync(server, cancellationToken: Token);
        var artifact = await fixture.BackupAsync(server, database, cancellationToken: Token);
        File.Delete(artifact.Path);

        Assert.Equal(PostgreSqlPreflightFindings.RowLevelSecurityBlocksDump, Find(blocked, PostgreSqlPreflightChecks.RowLevelSecurity).Finding);
        Assert.Contains("tenant_rows", Find(blocked, PostgreSqlPreflightChecks.RowLevelSecurity).Arguments![PostgreSqlPreflightArguments.Tables], StringComparison.Ordinal);
        Assert.Equal(PostgreSqlErrorCodes.RowLevelSecurity, failure.Code);
        Assert.Equal(PostgreSqlPreflightFindings.RowLevelSecurityBypassed, Find(bypassed, PostgreSqlPreflightChecks.RowLevelSecurity).Finding);
        Assert.Equal(PostgreSqlPreflightFindings.BackupPermissionReadAllData, Find(bypassed, PreflightCheckKinds.BackupPermission).Finding);
    }

    [Fact]
    public async Task AWrongPasswordIsReportedEverywhereWithTheAuthenticationCode()
    {
        fixture.Secrets.SetString("pw-wrong", "not-the-password");
        var server = fixture.Profile("it-wrong", PostgreSqlFixture.AdminUser, "pw-wrong");

        var test = await fixture.Catalog().TestConnectionAsync(server, cancellationToken: Token);
        var backup = await Assert.ThrowsAsync<EngineOperationException>(() => fixture.BackupAsync(server, SeededPostgreSqlFixture.AppDatabase, cancellationToken: Token));
        var preflight = await fixture.Preflight().RunAsync(server, cancellationToken: Token);

        Assert.False(test.Success);
        Assert.Contains("password authentication failed", test.ErrorDetail, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(PostgreSqlErrorCodes.AuthenticationFailed, backup.Code);
        Assert.Equal(PreflightFindings.ConnectionFailed, Assert.Single(preflight.Checks).Finding);
        Assert.StartsWith(PostgreSqlErrorCodes.AuthenticationFailed, Assert.Single(preflight.Checks).Detail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ClientToolsOlderThanTheServerAreRefusedBeforeAnythingRuns()
    {
        var older = fixture.Tools.Installed.Where(t => t.Version.Major < fixture.ServerMajor).MaxBy(t => t.Version.Rank);
        Assert.SkipWhen(older is null, $"No PostgreSQL client tools older than {fixture.ServerMajor} are installed.");
        var runner = new RecordingRunner();
        var locator = new ClientToolLocator(runner, new EmptyEnvironment(), new ClientToolSearchRoots());
        var server = fixture.AdminProfile();
        server.EngineSettings[PostgreSqlSettings.ClientToolsPathKey] = older!.Directory;

        var ex = await Assert.ThrowsAsync<EngineOperationException>(() =>
            fixture.BackupAsync(server, SeededPostgreSqlFixture.AppDatabase, fixture.BackupService(runner, locator), cancellationToken: Token));

        Assert.Equal(PostgreSqlErrorCodes.ClientToolsTooOld, ex.Code);
        Assert.Contains(older.Version.Text, ex.Message, StringComparison.Ordinal);
        Assert.All(runner.Invocations, i => Assert.Equal(["--version"], i.Arguments));
        Assert.Empty(fixture.StagingFiles());
    }

    [Fact]
    public async Task CancellingADumpKillsTheToolAndLeavesNoStagingFile()
    {
        fixture.RequireTools();
        var runner = new RecordingRunner();
        await using var locker = await LockAsync(SeededPostgreSqlFixture.AppDatabase);
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Token);

        var backup = fixture.BackupAsync(fixture.AdminProfile(), SeededPostgreSqlFixture.AppDatabase, fixture.BackupService(runner), cancellationToken: cancel.Token);
        await WaitForBlockedDumpAsync();
        await cancel.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => backup);
        Assert.NotEmpty(runner.Started);
        Assert.All(runner.Started, AssertExited);
        Assert.Empty(fixture.StagingFiles());
    }

    [Fact]
    public async Task ADumpThatRunsTooLongIsStoppedWithTheTimeoutCode()
    {
        fixture.RequireTools();
        await using var locker = await LockAsync(SeededPostgreSqlFixture.AppDatabase);
        var server = fixture.Profile("it-timeout", PostgreSqlFixture.AdminUser, PostgreSqlFixture.AdminSecretName, s => s.BackupTimeoutSeconds = 3);

        var ex = await Assert.ThrowsAsync<EngineOperationException>(() => fixture.BackupAsync(server, SeededPostgreSqlFixture.AppDatabase, cancellationToken: Token));

        Assert.Equal(PostgreSqlErrorCodes.ToolTimeout, ex.Code);
        Assert.Empty(fixture.StagingFiles());
    }

    [Fact]
    public async Task ALockWaitTimeoutFailsTheDumpWithTheLockCode()
    {
        fixture.RequireTools();
        await using var locker = await LockAsync(SeededPostgreSqlFixture.AppDatabase);
        var server = fixture.Profile("it-lock", PostgreSqlFixture.AdminUser, PostgreSqlFixture.AdminSecretName, s => s.LockWaitTimeoutSeconds = 1);

        var ex = await Assert.ThrowsAsync<EngineOperationException>(() => fixture.BackupAsync(server, SeededPostgreSqlFixture.AppDatabase, cancellationToken: Token));

        Assert.Equal(PostgreSqlErrorCodes.LockTimeout, ex.Code);
    }

    [Fact]
    public async Task ExtensionsMissingOnTheTargetAreReportedBeforeAnythingIsCreated()
    {
        fixture.RequireTools();
        const string database = "laganor_ext";
        const string restored = "laganor_ext_restored";
        await InstallProbeExtensionAsync();
        await fixture.ExecuteAsync($"DROP DATABASE IF EXISTS {database}");
        await fixture.ExecuteAsync($"CREATE DATABASE {database}");
        await fixture.ExecuteAsync("CREATE EXTENSION laganor_probe; CREATE TABLE t (id int);", database);
        var artifact = await fixture.BackupAsync(fixture.AdminProfile(), database, cancellationToken: Token);
        try
        {
            await RemoveProbeExtensionAsync();

            var ex = await Assert.ThrowsAsync<RestoreException>(() =>
                fixture.BackupService().RestoreAsNewDatabaseAsync(fixture.Staged(fixture.AdminProfile(), artifact.Path), restored, cancellationToken: Token));

            Assert.Equal(PostgreSqlErrorCodes.ExtensionsMissing, ex.Failure);
            Assert.Contains("laganor_probe", ex.Message, StringComparison.Ordinal);
            Assert.Equal(0L, await fixture.ScalarAsync<long>($"SELECT count(*) FROM pg_database WHERE datname = '{restored}'"));
        }
        finally
        {
            File.Delete(artifact.Path);
        }
    }

    [Fact]
    public async Task RestoreErrorsAreCollectedWhenContinuingAndRemoveTheDatabaseWhenStopping()
    {
        fixture.RequireTools();
        const string database = "laganor_orphan";
        await fixture.ExecuteAsync($"DROP DATABASE IF EXISTS {database}");
        await fixture.ExecuteAsync("DROP ROLE IF EXISTS laganor_gone; CREATE ROLE laganor_gone NOLOGIN;");
        await fixture.ExecuteAsync($"CREATE DATABASE {database}");
        await fixture.ExecuteAsync("CREATE TABLE owned (id int); INSERT INTO owned VALUES (1), (2); ALTER TABLE owned OWNER TO laganor_gone;", database);
        var artifact = await fixture.BackupAsync(fixture.AdminProfile(), database, cancellationToken: Token);
        await fixture.ExecuteAsync("REASSIGN OWNED BY laganor_gone TO postgres; DROP OWNED BY laganor_gone;", database);
        await fixture.ExecuteAsync("DROP ROLE laganor_gone");
        var staged = fixture.Staged(fixture.AdminProfile(), artifact.Path);
        try
        {
            var continued = await fixture.BackupService().RestoreDatabaseAsync(
                staged, "laganor_orphan_continue", new PostgreSqlRestoreOptions { ExitOnError = false }, cancellationToken: Token);
            var stopped = await Assert.ThrowsAsync<RestoreException>(() => fixture.BackupService().RestoreDatabaseAsync(
                staged, "laganor_orphan_stop", new PostgreSqlRestoreOptions { ExitOnError = true }, cancellationToken: Token));

            Assert.False(continued.Succeeded);
            Assert.Contains(continued.Errors, e => e.Contains("laganor_gone", StringComparison.Ordinal));
            Assert.Equal(2L, await fixture.ScalarAsync<long>("SELECT count(*) FROM owned", "laganor_orphan_continue"));
            Assert.Contains("laganor_gone", stopped.Message, StringComparison.Ordinal);
            Assert.Equal(0L, await fixture.ScalarAsync<long>("SELECT count(*) FROM pg_database WHERE datname = 'laganor_orphan_stop'"));
        }
        finally
        {
            File.Delete(artifact.Path);
            await fixture.DropDatabaseIfExistsAsync("laganor_orphan_continue");
            await fixture.DropDatabaseIfExistsAsync("laganor_orphan_stop");
        }
    }

    [Fact]
    public async Task TheProvisionedLeastPrivilegeRoleCanLogInPassThePreflightAndBackUp()
    {
        fixture.RequireTools();
        const string role = "laganor_backup_it";
        const string password = "Pr0v-\u00fc:pa\\ss";
        var admin = TransientCredential.WithPassword(PostgreSqlFixture.AdminUser, fixture.AdminPassword);

        var first = await fixture.Provisioner().EnsureBackupLoginAsync(
            fixture.AdminProfile(), admin, new BackupLoginRequest(role, false, password), [SeededPostgreSqlFixture.AppDatabase], Token);
        var second = await fixture.Provisioner().EnsureBackupLoginAsync(
            fixture.AdminProfile(), admin, new BackupLoginRequest(role, false, password), [SeededPostgreSqlFixture.AppDatabase], Token);
        fixture.Secrets.SetString("pw-provisioned", password);
        var server = fixture.Profile("it-provisioned", role, "pw-provisioned", SeededPostgreSqlFixture.AppDatabase);
        var report = await fixture.Preflight().RunAsync(server, cancellationToken: Token);
        var artifact = await fixture.BackupAsync(server, SeededPostgreSqlFixture.AppDatabase, cancellationToken: Token);
        File.Delete(artifact.Path);

        Assert.True(first.Success, string.Join("; ", first.Failed.Select(f => f.ErrorDetail)));
        Assert.True(first.LoginCreated);
        Assert.Contains(PostgreSqlProvisioner.ReadAllDataItem, first.Granted);
        Assert.Contains(PostgreSqlProvisioner.RowLevelSecurityItem, first.Granted);
        Assert.False(second.LoginCreated);
        Assert.True(report.Ready, string.Join("; ", report.Checks.Where(c => c.Status == CheckStatus.Error).Select(c => $"{c.Finding} {c.Detail}")));
        Assert.Equal(PostgreSqlPreflightFindings.BackupPermissionReadAllData, Find(report, PreflightCheckKinds.BackupPermission).Finding);
        Assert.False(await fixture.ScalarAsync<bool>($"SELECT rolsuper FROM pg_roles WHERE rolname = '{role}'"));
    }

    private static PreflightCheck Find(PreflightReport report, string kind) => report.Checks.First(c => c.Kind == kind);

    private async Task<Locker> LockAsync(string database)
    {
        var connection = await fixture.Connections.OpenAsync(fixture.AdminProfile(), database: database, cancellationToken: Token);
        var transaction = await connection.BeginTransactionAsync(Token);
        var command = new NpgsqlCommand($"LOCK TABLE {SeededPostgreSqlFixture.QualifiedTable} IN ACCESS EXCLUSIVE MODE", connection, transaction);
        await using (command)
        {
            await command.ExecuteNonQueryAsync(Token);
        }

        return new Locker(connection, transaction);
    }

    private async Task WaitForBlockedDumpAsync()
    {
        for (var i = 0; i < 200; i++)
        {
            if (await fixture.ScalarAsync<long>("SELECT count(*) FROM pg_locks WHERE NOT granted") > 0)
            {
                return;
            }

            await Task.Delay(100, Token);
        }

        Assert.Fail("pg_dump never waited for the lock.");
    }

    private async Task InstallProbeExtensionAsync()
    {
        var script = "dir=$(pg_config --sharedir)/extension; "
                     + "printf \"default_version = '1.0'\\nrelocatable = true\\n\" > $dir/laganor_probe.control; "
                     + "printf 'CREATE FUNCTION laganor_probe() RETURNS int LANGUAGE sql AS $$ SELECT 1 $$;\\n' > $dir/laganor_probe--1.0.sql";
        var result = await fixture.Container.ExecAsync(["sh", "-c", script], Token);
        Assert.Equal(0, result.ExitCode);
    }

    private async Task RemoveProbeExtensionAsync()
    {
        var result = await fixture.Container.ExecAsync(["sh", "-c", "rm -f $(pg_config --sharedir)/extension/laganor_probe*"], Token);
        Assert.Equal(0, result.ExitCode);
    }

    private static void AssertExited(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            Assert.True(process.WaitForExit(TimeSpan.FromSeconds(10)), $"Process {pid} is still running.");
        }
        catch (ArgumentException)
        {
        }
    }

    private sealed class EmptyEnvironment : Laganor.Core.Platform.IEnvironmentVariables
    {
        public string? GetVariable(string name) => null;
    }

    private sealed class Locker(NpgsqlConnection connection, NpgsqlTransaction transaction) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            await transaction.RollbackAsync();
            await transaction.DisposeAsync();
            await connection.DisposeAsync();
        }
    }
}
