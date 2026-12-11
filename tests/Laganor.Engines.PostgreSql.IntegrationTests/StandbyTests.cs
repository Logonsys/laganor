using System.Text;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;
using DotNet.Testcontainers.Networks;
using Laganor.Core.Catalog;
using Laganor.Core.Configuration;
using Testcontainers.PostgreSql;
using Xunit;

namespace Laganor.Engines.PostgreSql.IntegrationTests;

public sealed class StandbyFixture : PostgreSqlFixture
{
    public const string Database = "laganor_replicated";
    public const string PrimaryAlias = "primary";
    private const string ReplicationScript = "echo 'host replication all all scram-sha-256' >> \"$PGDATA/pg_hba.conf\"\n";

    private readonly INetwork _network = new NetworkBuilder().WithLabel(ContainerLabel, "postgresql").Build();
    private IContainer? _standby;

    public StandbyFixture()
        : base(Postgres19Fixture.Image19)
    {
    }

    public string StandbyHost { get; private set; } = "";

    public int StandbyPort { get; private set; }

    public ServerProfile StandbyProfile(params string[] explicitDatabases)
    {
        var profile = AdminProfile(explicitDatabases);
        profile.Id = "it-standby";
        profile.Connection.Host = StandbyHost;
        profile.Connection.Port = StandbyPort;
        return profile;
    }

    protected override async Task BeforeStartAsync() => await _network.CreateAsync().ConfigureAwait(false);

    protected override PostgreSqlBuilder Configure(PostgreSqlBuilder builder)
        => builder
            .WithNetwork(_network)
            .WithNetworkAliases(PrimaryAlias)
            .WithResourceMapping(Encoding.UTF8.GetBytes(ReplicationScript), FilePath.Of("/docker-entrypoint-initdb.d/00-replication.sh"));

    protected override async Task SeedAsync()
    {
        await ExecuteAsync($"CREATE DATABASE {Database}").ConfigureAwait(false);
        await ExecuteAsync("CREATE TABLE t (id int PRIMARY KEY, v text); INSERT INTO t SELECT g, 'row ' || g FROM generate_series(1, 200) g;", Database)
            .ConfigureAwait(false);

        var script = string.Join(
            " && ",
            "mkdir -p \"$PGDATA\"",
            "chown -R postgres:postgres \"$(dirname \"$PGDATA\")\"",
            "chmod 700 \"$PGDATA\"",
            $"until gosu postgres pg_basebackup -h {PrimaryAlias} -U {AdminUser} -D \"$PGDATA\" -R -X stream; do find \"$PGDATA\" -mindepth 1 -delete; sleep 1; done",
            "exec gosu postgres postgres");
        _standby = new ContainerBuilder(Image)
            .WithName(ContainerName + "-standby")
            .WithLabel(ContainerLabel, "postgresql")
            .WithNetwork(_network)
            .WithEnvironment("PGPASSWORD", AdminPassword)
            .WithEntrypoint("sh", "-c", script)
            .WithPortBinding(PostgreSqlPort, true)
            .WithWaitStrategy(Wait.ForUnixContainer().UntilCommandIsCompleted("pg_isready", "-h", "localhost", "-U", AdminUser))
            .Build();
        await _standby.StartAsync().ConfigureAwait(false);
        StandbyHost = _standby.Hostname;
        StandbyPort = _standby.GetMappedPublicPort(PostgreSqlPort);

        var standby = StandbyProfile();
        for (var attempt = 0; attempt < 120; attempt++)
        {
            var test = await Catalog().TestConnectionAsync(standby).ConfigureAwait(false);
            if (test.Success && (await Catalog().ListDatabasesAsync(standby).ConfigureAwait(false)).Any(d => d.Name == Database))
            {
                return;
            }

            await Task.Delay(500).ConfigureAwait(false);
        }

        throw new InvalidOperationException("The standby did not catch up with the primary.");
    }

    public override async ValueTask DisposeAsync()
    {
        if (_standby is not null)
        {
            await _standby.DisposeAsync().ConfigureAwait(false);
        }

        await base.DisposeAsync().ConfigureAwait(false);
        await _network.DisposeAsync().ConfigureAwait(false);
    }
}

[CollectionDefinition(Name)]
public sealed class StandbyGroup : ICollectionFixture<StandbyFixture>
{
    public const string Name = "PostgreSqlStandby";
}

[Collection(StandbyGroup.Name)]
[Trait("Category", "Integration")]
public sealed class StandbyTests(StandbyFixture fixture)
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task AStandbyIsRecognisedAndThePreflightWarnsAboutReplayConflicts()
    {
        var server = fixture.StandbyProfile(StandbyFixture.Database);

        var test = await fixture.Catalog().TestConnectionAsync(server, cancellationToken: Token);
        var info = await fixture.Catalog().GetServerInfoAsync(server, cancellationToken: Token);
        var report = await fixture.Preflight().RunAsync(server, cancellationToken: Token);

        Assert.Equal("standby", test.Edition);
        Assert.True(info.IsStandby);
        var standby = report.Checks.First(c => c.Kind == PostgreSqlPreflightChecks.Standby);
        Assert.Equal(PostgreSqlPreflightFindings.StandbyConflictsPossible, standby.Finding);
        Assert.Equal("off", standby.Arguments![PostgreSqlPreflightArguments.HotStandbyFeedback]);
    }

    [Fact]
    public async Task ADumpTakenFromTheStandbyRestoresOnThePrimary()
    {
        fixture.RequireTools();
        var standby = fixture.StandbyProfile();
        const string restored = "laganor_from_standby";

        var artifact = await fixture.BackupAsync(standby, StandbyFixture.Database, cancellationToken: Token);
        var globals = await fixture.BackupAsync(standby, ArtifactNames.GlobalsUnitName, cancellationToken: Token);
        try
        {
            var result = await fixture.BackupService().RestoreDatabaseAsync(
                fixture.Staged(fixture.AdminProfile(), artifact.Path), restored, new PostgreSqlRestoreOptions(), cancellationToken: Token);

            Assert.Equal("true", artifact.Metadata[PostgreSqlMetadataKeys.FromStandby]);
            Assert.True(result.Succeeded);
            Assert.Equal(200L, await fixture.ScalarAsync<long>("SELECT count(*) FROM t", restored));
            Assert.Equal(PostgreSqlMetadataKeys.RolePasswordsIncluded, globals.Metadata[PostgreSqlMetadataKeys.RolePasswords]);
        }
        finally
        {
            File.Delete(artifact.Path);
            File.Delete(globals.Path);
            await fixture.DropDatabaseIfExistsAsync(restored);
        }
    }
}
