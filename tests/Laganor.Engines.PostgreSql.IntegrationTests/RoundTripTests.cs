using System.Collections.Concurrent;
using Laganor.Core.Catalog;
using Laganor.Core.Engines;
using Laganor.Core.Restore;
using Xunit;

namespace Laganor.Engines.PostgreSql.IntegrationTests;

public abstract class RoundTripTests(SeededPostgreSqlFixture fixture)
{
    protected static CancellationToken Token => TestContext.Current.CancellationToken;

    protected SeededPostgreSqlFixture Fixture => fixture;

    [Fact]
    public async Task ADatabaseIsDumpedVerifiedAndRestoredWithAllItsObjectsAndData()
    {
        fixture.RequireTools();
        var server = fixture.AdminProfile();
        var percents = new ConcurrentQueue<int>();
        var bytes = new ConcurrentQueue<long>();
        var restored = "Geri \u00e7 " + Guid.NewGuid().ToString("N")[..6];

        var artifact = await fixture.BackupAsync(
            server, SeededPostgreSqlFixture.WeirdDatabase, percent: new SyncProgress<int>(percents.Enqueue), bytes: new SyncProgress<long>(bytes.Enqueue),
            cancellationToken: Token);
        try
        {
            Assert.True(File.Exists(artifact.Path));
            Assert.EndsWith(PostgreSqlEngine.DumpExtension, artifact.Path, StringComparison.Ordinal);
            Assert.Equal([artifact.Path], fixture.StagingFiles());
            Assert.Equal(PostgreSqlMetadataKeys.CustomFormat, artifact.Metadata[PostgreSqlMetadataKeys.Format]);
            Assert.True(int.Parse(artifact.Metadata[PostgreSqlMetadataKeys.TocEntries], System.Globalization.CultureInfo.InvariantCulture) > 10);
            Assert.Contains("citext", artifact.Metadata[PostgreSqlMetadataKeys.Extensions], StringComparison.Ordinal);
            Assert.Equal("1", artifact.Metadata[PostgreSqlMetadataKeys.LargeObjects]);
            Assert.Equal("UTF8", artifact.Metadata[PostgreSqlMetadataKeys.Encoding]);
            Assert.Equal(fixture.Tools.Selected!.Version.Text, artifact.Metadata[PostgreSqlMetadataKeys.DumpVersion]);
            Assert.StartsWith(fixture.ServerMajor.ToString(System.Globalization.CultureInfo.InvariantCulture), artifact.Metadata[PostgreSqlMetadataKeys.ServerVersion], StringComparison.Ordinal);
            Assert.Equal(100, percents.Last());
            Assert.Equal(new FileInfo(artifact.Path).Length, bytes.Last());

            var staged = fixture.Staged(server, artifact.Path);
            await fixture.BackupService().VerifyAsync(staged, Token);
            var result = await fixture.BackupService().RestoreDatabaseAsync(staged, restored, new PostgreSqlRestoreOptions(), cancellationToken: Token);

            Assert.True(result.Succeeded, string.Join(" | ", result.Errors));
            Assert.Equal(SeededPostgreSqlFixture.OwnerRole, result.Owner);
            Assert.Equal(await fixture.SnapshotAsync(SeededPostgreSqlFixture.WeirdDatabase), await fixture.SnapshotAsync(restored));
            Assert.Equal("m\u00fc\u015fteri-7|\u011f\u00fc\u015f\u011f\u00fc\u015f", await fixture.ScalarAsync<string>(SeededPostgreSqlFixture.SnapshotQueries[1], restored));
            Assert.Equal("LAG", await fixture.ScalarAsync<string>(SeededPostgreSqlFixture.SnapshotQueries[5], restored));
            Assert.Equal(SeededPostgreSqlFixture.OwnerRole, await fixture.ScalarAsync<string>(
                $"SELECT pg_get_userbyid(datdba)::text FROM pg_database WHERE datname = '{restored}'"));
            Assert.Equal(SeededPostgreSqlFixture.Rows + 1, await fixture.ScalarAsync<int>(
                $"INSERT INTO {SeededPostgreSqlFixture.QualifiedTable} (ad) VALUES ('new') RETURNING id", restored));
        }
        finally
        {
            File.Delete(artifact.Path);
            await fixture.DropDatabaseIfExistsAsync(restored);
        }
    }

    [Fact]
    public async Task AParallelRestoreWithoutOwnersOrPrivilegesBelongsToTheRestoringRole()
    {
        fixture.RequireTools();
        var server = fixture.AdminProfile();
        var restored = "laganor_noowner_" + Guid.NewGuid().ToString("N")[..6];
        var artifact = await fixture.BackupAsync(server, SeededPostgreSqlFixture.AppDatabase, cancellationToken: Token);
        try
        {
            var result = await fixture.BackupService().RestoreDatabaseAsync(
                fixture.Staged(server, artifact.Path), restored, new PostgreSqlRestoreOptions { Jobs = 2, NoOwner = true, NoPrivileges = true }, cancellationToken: Token);

            Assert.True(result.Succeeded, string.Join(" | ", result.Errors));
            Assert.Null(result.Owner);
            Assert.Equal(PostgreSqlFixture.AdminUser, await fixture.ScalarAsync<string>(
                $"SELECT tableowner::text FROM pg_tables WHERE tablename = '{SeededPostgreSqlFixture.Table}'", restored));
            Assert.Equal("1000:500500", await fixture.ScalarAsync<string>(SeededPostgreSqlFixture.SnapshotQueries[0], restored));
        }
        finally
        {
            File.Delete(artifact.Path);
            await fixture.DropDatabaseIfExistsAsync(restored);
        }
    }

    [Fact]
    public async Task TheEngineRestoreCreatesANewDatabaseAndReplacesAnExistingOneOnlyWhenTheCopyIsComplete()
    {
        fixture.RequireTools();
        var server = fixture.AdminProfile();
        var restore = new PostgreSqlEngineRestore(fixture.Connections, fixture.BackupService(), Microsoft.Extensions.Logging.Abstractions.NullLogger<PostgreSqlEngineRestore>.Instance);
        var copy = "laganor_restore_" + Guid.NewGuid().ToString("N")[..6];
        var replaced = "laganor_replace_" + Guid.NewGuid().ToString("N")[..6];
        var artifact = await fixture.BackupAsync(server, SeededPostgreSqlFixture.AppDatabase, cancellationToken: Token);
        try
        {
            var step = new Laganor.Core.Chains.ChainRestoreStep(artifact.Path, new Laganor.Core.Chains.ChainArtifact("a", BackupKind.Full, false, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, artifact.Metadata));
            var facts = await restore.InspectAsync(new RestoreTargetQuery { Server = server, Database = copy }, Token);
            Assert.True(facts is { Reachable: true, DatabaseExists: false, CanRestore: true });

            await restore.RestoreAsync(new EngineRestoreRequest { Server = server, Staging = fixture.Staging, Steps = [step], Database = copy }, cancellationToken: Token);
            Assert.Equal("1000:500500", await fixture.ScalarAsync<string>(SeededPostgreSqlFixture.SnapshotQueries[0], copy));

            await fixture.ExecuteAsync($"CREATE DATABASE {replaced}");
            await fixture.ExecuteAsync("CREATE TABLE marker (id int)", replaced);
            var missing = await Assert.ThrowsAsync<RestoreException>(() => restore.RestoreAsync(
                new EngineRestoreRequest { Server = server, Staging = fixture.Staging, Steps = [step], Database = "laganor_absent", Mode = RestoreMode.Replace }, cancellationToken: Token));
            Assert.Equal(RestoreTargetCondition.ExistingUnchanged, missing.Condition);

            await restore.RestoreAsync(new EngineRestoreRequest { Server = server, Staging = fixture.Staging, Steps = [step], Database = replaced, Mode = RestoreMode.Replace }, cancellationToken: Token);
            Assert.Equal("1000:500500", await fixture.ScalarAsync<string>(SeededPostgreSqlFixture.SnapshotQueries[0], replaced));
            Assert.Equal(0, await fixture.ScalarAsync<long>("SELECT count(*) FROM pg_tables WHERE tablename = 'marker'", replaced));
            Assert.Equal(0, await fixture.ScalarAsync<long>($"SELECT count(*) FROM pg_database WHERE datname LIKE '%{PostgreSqlEngineRestore.ReplaceSuffix}%'"));
            Assert.Equal(PostgreSqlErrorCodes.RestoreNameReserved, restore.ValidateName("template1"));

            await restore.DropAsync(server, copy, Token);
            Assert.False(await restore.ExistsAsync(server, copy, Token));
        }
        finally
        {
            File.Delete(artifact.Path);
            await fixture.DropDatabaseIfExistsAsync(copy);
            await fixture.DropDatabaseIfExistsAsync(replaced);
        }
    }

    [Fact]
    public async Task RestoringOntoAnExistingDatabaseIsRefused()
    {
        fixture.RequireTools();
        var server = fixture.AdminProfile();
        var artifact = await fixture.BackupAsync(server, SeededPostgreSqlFixture.AppDatabase, cancellationToken: Token);
        try
        {
            var ex = await Assert.ThrowsAsync<RestoreException>(() =>
                fixture.BackupService().RestoreAsNewDatabaseAsync(fixture.Staged(server, artifact.Path), SeededPostgreSqlFixture.AppDatabase, cancellationToken: Token));

            Assert.Equal(RestoreFailures.TargetDatabaseExists, ex.Failure);
        }
        finally
        {
            File.Delete(artifact.Path);
        }
    }

    [Fact]
    public async Task GlobalsAreBackedUpSeparatelyAndRestoredOnlyOnRequest()
    {
        fixture.RequireTools();
        var server = fixture.AdminProfile();
        var suffix = Guid.NewGuid().ToString("N")[..6];
        var reader = "g_reader_" + suffix;
        var group = "g_group_" + suffix;
        await fixture.ExecuteAsync($"CREATE ROLE {group} NOLOGIN; CREATE ROLE {reader} LOGIN PASSWORD 'Rd-{suffix}-1'; GRANT {group} TO {reader};");

        var artifact = await fixture.BackupAsync(server, ArtifactNames.GlobalsUnitName, cancellationToken: Token);
        try
        {
            Assert.EndsWith(PostgreSqlEngine.GlobalsExtension, artifact.Path, StringComparison.Ordinal);
            Assert.Equal(PostgreSqlMetadataKeys.GlobalsFormat, artifact.Metadata[PostgreSqlMetadataKeys.Format]);
            Assert.Equal(PostgreSqlMetadataKeys.RolePasswordsIncluded, artifact.Metadata[PostgreSqlMetadataKeys.RolePasswords]);
            var script = await File.ReadAllTextAsync(artifact.Path, Token);
            Assert.Contains($"CREATE ROLE {reader};", script, StringComparison.Ordinal);
            Assert.Contains($"ALTER ROLE {reader} WITH NOSUPERUSER INHERIT NOCREATEROLE NOCREATEDB LOGIN NOREPLICATION NOBYPASSRLS PASSWORD '", script, StringComparison.Ordinal);
            var staged = fixture.Staged(server, artifact.Path);
            await fixture.BackupService().VerifyAsync(staged, Token);
            await Assert.ThrowsAsync<RestoreException>(() => fixture.BackupService().RestoreAsNewDatabaseAsync(staged, "nope", cancellationToken: Token));

            await fixture.ExecuteAsync($"DROP ROLE {reader}; DROP ROLE {group};");
            var result = await fixture.BackupService().RestoreGlobalsAsync(staged, cancellationToken: Token);

            Assert.True(result.AlreadyExisted > 0);
            Assert.Equal(result.ErrorCount, result.AlreadyExisted);
            Assert.Equal(1L, await fixture.ScalarAsync<long>(
                $"SELECT count(*) FROM pg_auth_members m JOIN pg_roles r ON r.oid = m.roleid JOIN pg_roles u ON u.oid = m.member WHERE r.rolname = '{group}' AND u.rolname = '{reader}'"));
            fixture.Secrets.SetString("pw-reader", $"Rd-{suffix}-1");
            var login = await fixture.Catalog().TestConnectionAsync(fixture.Profile("it-reader", reader, "pw-reader"), cancellationToken: Token);
            Assert.True(login.Success, login.ErrorDetail);
        }
        finally
        {
            File.Delete(artifact.Path);
            await fixture.ExecuteAsync($"DROP ROLE IF EXISTS {reader}; DROP ROLE IF EXISTS {group};");
        }
    }

    [Fact]
    public async Task TheCatalogListsDatabasesWithTheirPropertiesAndNeverTemplate0()
    {
        var databases = await fixture.Catalog().ListPostgreSqlDatabasesAsync(fixture.AdminProfile(), cancellationToken: Token);
        var infos = await fixture.Catalog().ListDatabasesAsync(fixture.AdminProfile(), cancellationToken: Token);

        Assert.DoesNotContain(databases, d => d.Name == PostgreSqlCatalog.Template0);
        var weird = Assert.Single(databases, d => d.Name == SeededPostgreSqlFixture.WeirdDatabase);
        Assert.Equal(SeededPostgreSqlFixture.OwnerRole, weird.Owner);
        Assert.Equal("UTF8", weird.Encoding);
        Assert.False(string.IsNullOrEmpty(weird.Collation));
        Assert.True(weird.SizeBytes > 0);
        Assert.True(weird.AllowsConnections);
        Assert.False(weird.IsTemplate);
        Assert.True(Assert.Single(databases, d => d.Name == "template1").IsTemplate);
        Assert.True(Assert.Single(infos, d => d.Name == "template1").IsSystem);
        Assert.True(Assert.Single(infos, d => d.Name == "postgres").IsSystem);
        Assert.False(Assert.Single(infos, d => d.Name == SeededPostgreSqlFixture.AppDatabase).IsSystem);
        Assert.True(infos.TakeWhile(d => !d.IsSystem).Count() >= 2);
    }

    [Fact]
    public async Task TheCatalogListsTheGlobalsUnitUnlessItIsTurnedOff()
    {
        var on = await fixture.Catalog().ListDatabasesAsync(fixture.AdminProfile(), cancellationToken: Token);
        var offProfile = fixture.AdminProfile();
        offProfile.EngineSettings[PostgreSqlSettings.BackupGlobalsKey] = "false";
        var off = await fixture.Catalog().ListDatabasesAsync(offProfile, cancellationToken: Token);

        var globals = Assert.Single(on, d => d.Unit == BackupUnit.Globals);
        Assert.Equal(ArtifactNames.GlobalsUnitName, globals.Name);
        Assert.DoesNotContain(off, d => d.Unit == BackupUnit.Globals);
    }

    [Fact]
    public async Task TheConnectionTestReportsVersionStandbyAndRoleAttributes()
    {
        var result = await fixture.Catalog().TestConnectionAsync(fixture.AdminProfile(), cancellationToken: Token);
        var environment = await fixture.Catalog().GetEnvironmentAsync(fixture.AdminProfile(), cancellationToken: Token);

        Assert.True(result.Success, result.ErrorDetail);
        Assert.StartsWith(fixture.ServerMajor.ToString(System.Globalization.CultureInfo.InvariantCulture), result.ProductVersion, StringComparison.Ordinal);
        Assert.Equal("primary", result.Edition);
        Assert.True(environment.IsAdministrator);
        Assert.Contains("superuser", environment.Details[PostgreSqlEnvironmentDetails.RoleAttributes], StringComparison.Ordinal);
        Assert.Equal("false", environment.Details[PostgreSqlEnvironmentDetails.IsStandby]);
        Assert.Equal("none", environment.Details[PostgreSqlEnvironmentDetails.ManagedService]);
    }
}

public sealed class SyncProgress<T>(Action<T> report) : IProgress<T>
{
    public void Report(T value) => report(value);
}

[Collection(Postgres13Group.Name)]
[Trait("Category", "Integration")]
public sealed class Postgres13RoundTripTests(Postgres13Fixture fixture) : RoundTripTests(fixture);

[Collection(Postgres19Group.Name)]
[Trait("Category", "Integration")]
public sealed class Postgres19RoundTripTests(Postgres19Fixture fixture) : RoundTripTests(fixture);
