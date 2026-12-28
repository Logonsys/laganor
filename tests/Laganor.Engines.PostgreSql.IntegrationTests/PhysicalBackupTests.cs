using System.Globalization;
using System.Net;
using System.Net.Sockets;
using Laganor.Core;
using Laganor.Core.Backup;
using Laganor.Core.Catalog;
using Laganor.Core.Chains;
using Laganor.Core.Configuration;
using Laganor.Core.Engines;
using Laganor.Core.Jobs;
using Laganor.Core.Platform;
using Laganor.Core.Restore;
using Laganor.Core.Staging;
using Laganor.Engines.PostgreSql.Physical;
using Laganor.Engines.PostgreSql.Tools;
using Laganor.Platform;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Xunit;

namespace Laganor.Engines.PostgreSql.IntegrationTests;

public sealed record ClusterAccess(
    Func<Action<PostgreSqlSettings>, ServerProfile> Profile,
    PostgreSqlConnectionFactory Connections,
    IDataDirectoryHardening Hardening,
    string StagingDirectory)
{
    public async Task ExecuteAsync(string sql, string database = "postgres")
    {
        var connection = await Connections.OpenAsync(Profile(_ => { }), database: database).ConfigureAwait(false);
        await using (connection.ConfigureAwait(false))
        {
            var command = new NpgsqlCommand(sql, connection);
            await using (command.ConfigureAwait(false))
            {
                await command.ExecuteNonQueryAsync().ConfigureAwait(false);
            }
        }
    }

    public async Task<object?> ScalarAsync(string sql, string database = "postgres")
    {
        var connection = await Connections.OpenAsync(Profile(_ => { }), database: database).ConfigureAwait(false);
        await using (connection.ConfigureAwait(false))
        {
            var command = new NpgsqlCommand(sql, connection);
            await using (command.ConfigureAwait(false))
            {
                return await command.ExecuteScalarAsync().ConfigureAwait(false);
            }
        }
    }

    public async Task<List<(int Id, string Note)>> RowsAsync(string database)
    {
        var rows = new List<(int, string)>();
        var connection = await Connections.OpenAsync(Profile(_ => { }), database: database).ConfigureAwait(false);
        await using (connection.ConfigureAwait(false))
        {
            var command = new NpgsqlCommand("SELECT id, note FROM t ORDER BY id", connection);
            await using (command.ConfigureAwait(false))
            {
                var reader = await command.ExecuteReaderAsync().ConfigureAwait(false);
                await using (reader.ConfigureAwait(false))
                {
                    while (await reader.ReadAsync().ConfigureAwait(false))
                    {
                        rows.Add((reader.GetInt32(0), reader.GetString(1)));
                    }
                }
            }
        }

        return rows;
    }
}

public static class PhysicalScenario
{
    private static int _sequence;

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public static async Task BackUpTheClusterAndRestoreOneDatabaseToTheChosenMomentAsync(ClusterAccess access, Action<PostgreSqlSettings> configure)
    {
        ArgumentNullException.ThrowIfNull(access);
        var suffix = Guid.NewGuid().ToString("N")[..8];
        var database = "pitr_" + suffix;
        var other = "pitr_other_" + suffix;
        var restored = new[] { database + "_point", database + "_latest", database + "_base" };
        var server = access.Profile(configure);
        server.Jobs =
        [
            new BackupJob { Id = "cluster", Name = "Cluster", Kind = BackupKind.Full, Unit = BackupUnit.Instance },
            new BackupJob { Id = "wal", Name = "WAL", Kind = BackupKind.Log, Unit = BackupUnit.Instance },
        ];
        var runner = new ToolProcessRunner();
        var locator = new ClientToolLocator(runner, new ProcessEnvironmentVariables());
        var service = new PostgreSqlBackupService(access.Connections, locator, runner, access.Hardening, TimeProvider.System, NullLogger<PostgreSqlBackupService>.Instance);
        var slot = PhysicalNames.SlotFor(server.Id);
        try
        {
            await access.ExecuteAsync($"CREATE DATABASE {database}");
            await access.ExecuteAsync("CREATE TABLE t (id int PRIMARY KEY, note text NOT NULL); INSERT INTO t VALUES (1, 'first'), (2, 'second');", database);
            await access.ExecuteAsync($"CREATE DATABASE {other}");
            await access.ExecuteAsync("CREATE TABLE t (id int PRIMARY KEY, note text NOT NULL); INSERT INTO t VALUES (1, 'other');", other);

            var full = await BackupAsync(service, server, access, BackupKind.Full, null);
            Assert.Equal(PhysicalNames.PhysicalFormat, full.Metadata[PhysicalNames.Format]);
            Assert.Contains(database, PostgreSqlBackupService.DatabasesOf(full.Metadata));
            Assert.NotNull(await service.ReadSlotAsync(server, slot, Token));

            await access.ExecuteAsync("INSERT INTO t VALUES (3, 'before the moment')", database);
            var point = new DateTimeOffset((DateTime)(await access.ScalarAsync("SELECT clock_timestamp()"))!, TimeSpan.Zero);
            await access.ExecuteAsync("INSERT INTO t VALUES (4, 'after the moment'); UPDATE t SET note = 'first, edited' WHERE id = 1;", database);
            await access.ExecuteAsync("INSERT INTO t VALUES (2, 'other, later')", other);
            var log1 = await BackupAsync(service, server, access, BackupKind.Log, full);
            await access.ExecuteAsync("INSERT INTO t VALUES (5, 'later')", database);
            var log2 = await BackupAsync(service, server, access, BackupKind.Log, log1);

            foreach (var artifact in new[] { full, log1, log2 })
            {
                await service.VerifyAsync(new StagedArtifact(server, new StagingPathMap(access.StagingDirectory), artifact.Path) { Metadata = artifact.Metadata }, Token);
            }

            var chain = new PostgreSqlChain(service);
            Assert.Equal(LogFit.Continues, chain.FitLog(full.Chain, log1.Chain));
            Assert.Equal(LogFit.Continues, chain.FitLog(log1.Chain, log2.Chain));
            var check = await chain.CheckAsync(
                new ChainCheckRequest { Server = server, Database = ArtifactNames.InstanceUnitName, Kind = BackupKind.Log, Candidates = [new(log2.Chain, true), new(log1.Chain, true), new(full.Chain, true)] },
                Token);
            Assert.True(check.Intact, check.BreakCode);
            Assert.Equal(log2.Chain.ArtifactId, check.ParentArtifactId);

            var restore = new PostgreSqlEngineRestore(
                access.Connections,
                service,
                NullLogger<PostgreSqlEngineRestore>.Instance,
                new PhysicalRecovery(locator, runner, access.Hardening, TimeProvider.System, NullLogger<PhysicalRecovery>.Instance));
            var steps = new[] { full.Step, log1.Step, log2.Step };
            await RestoreAsync(restore, server, access, steps, restored[0], database, point);
            await RestoreAsync(restore, server, access, steps, restored[1], database, null);
            await RestoreAsync(restore, server, access, [full.Step], restored[2], database, null);

            Assert.Equal([(1, "first"), (2, "second"), (3, "before the moment")], await access.RowsAsync(restored[0]));
            Assert.Equal([(1, "first, edited"), (2, "second"), (3, "before the moment"), (4, "after the moment"), (5, "later")], await access.RowsAsync(restored[1]));
            Assert.Equal([(1, "first"), (2, "second")], await access.RowsAsync(restored[2]));
            Assert.Equal([(1, "other"), (2, "other, later")], await access.RowsAsync(other));
            Assert.Empty(Directory.EnumerateDirectories(access.StagingDirectory, "pgr-*", SearchOption.AllDirectories));
        }
        finally
        {
            DeleteTaken(access);
            foreach (var name in restored.Append(database).Append(other))
            {
                await access.ExecuteAsync($"DROP DATABASE IF EXISTS {name} WITH (FORCE)");
            }

            await access.ExecuteAsync($"SELECT pg_drop_replication_slot(slot_name) FROM pg_replication_slots WHERE slot_name = '{slot}'");
        }
    }

    public static async Task AWalBackupHoldsEverySegmentSinceThePreviousOneAsync(ClusterAccess access, Action<PostgreSqlSettings> configure)
    {
        ArgumentNullException.ThrowIfNull(access);
        var server = WithWalJob(access, configure);
        var service = Service(access, new ToolProcessRunner());
        try
        {
            var full = await BackupAsync(service, server, access, BackupKind.Full, null);
            await WriteSegmentsAsync(access, 4);

            var log = await BackupAsync(service, server, access, BackupKind.Log, full);

            await AssertHoldsEverySegmentAsync(log);
        }
        finally
        {
            await CleanAsync(access, server);
        }
    }

    public static async Task AnInterruptedWalBackupGoesOnWhereItStoppedAsync(ClusterAccess access, Action<PostgreSqlSettings> configure)
    {
        ArgumentNullException.ThrowIfNull(access);
        var server = WithWalJob(access, configure);
        var runner = new ToolProcessRunner();
        var service = Service(access, runner);
        var chain = new PostgreSqlChain(service);
        var database = "wal_" + Guid.NewGuid().ToString("N")[..8];
        var restored = database + "_latest";
        ChainCheckRequest Check(Taken parent, StagingPathMap? staging)
            => new() { Server = server, Database = ArtifactNames.InstanceUnitName, Kind = BackupKind.Log, Staging = staging, Candidates = [new(parent.Chain, true)] };
        try
        {
            await access.ExecuteAsync($"CREATE DATABASE {database}");
            await access.ExecuteAsync("CREATE TABLE t (id int PRIMARY KEY, note text NOT NULL); INSERT INTO t VALUES (1, 'in the full');", database);
            var full = await BackupAsync(service, server, access, BackupKind.Full, null);
            await access.ExecuteAsync("INSERT INTO t VALUES (2, 'received before the interruption')", database);
            await WriteSegmentsAsync(access, 5);
            await access.ExecuteAsync("INSERT INTO t VALUES (3, 'after the interruption')", database);

            var halfway = new StopsHalfway(runner);
            await Assert.ThrowsAsync<EngineOperationException>(() => BackupAsync(Service(access, halfway), server, access, BackupKind.Log, full));
            await access.ExecuteAsync($"SELECT pg_replication_slot_advance('{PhysicalNames.SlotFor(server.Id)}', '{halfway.Stopped}')");
            await access.ExecuteAsync("CHECKPOINT");

            var restart = (await service.ReadSlotAsync(server, PhysicalNames.SlotFor(server.Id), Token))!.RestartLsn!.Value;
            Assert.True(restart > PostgreSqlBackupService.EndOf(full.Chain)!.Value);
            Assert.Empty(Directory.EnumerateFiles(access.StagingDirectory, ArtifactNames.InstanceUnitName + "_*" + PhysicalNames.WalExtension));
            var folder = Assert.Single(Directory.EnumerateDirectories(access.StagingDirectory, WalFolder.Prefix + "*"));
            var staging = new StagingPathMap(access.StagingDirectory);
            Assert.Equal(PostgreSqlErrorCodes.WalLost, (await chain.CheckAsync(Check(full, null), Token)).BreakCode);
            var check = await chain.CheckAsync(Check(full, staging), Token);
            Assert.True(check.Intact, check.BreakCode);

            var log = await BackupAsync(service, server, access, BackupKind.Log, full);

            Assert.Equal(full.Metadata[PhysicalNames.EndLsn], log.Metadata[PhysicalNames.StartLsn]);
            Assert.Equal(LogFit.Continues, chain.FitLog(full.Chain, log.Chain));
            await AssertHoldsEverySegmentAsync(log);
            Assert.False(Directory.Exists(folder));
            Assert.True((await chain.CheckAsync(Check(log, staging), Token)).Intact);

            var restore = new PostgreSqlEngineRestore(
                access.Connections,
                service,
                NullLogger<PostgreSqlEngineRestore>.Instance,
                new PhysicalRecovery(new ClientToolLocator(runner, new ProcessEnvironmentVariables()), runner, access.Hardening, TimeProvider.System, NullLogger<PhysicalRecovery>.Instance));
            await RestoreAsync(restore, server, access, [full.Step, log.Step], restored, database, null);
            Assert.Equal([(1, "in the full"), (2, "received before the interruption"), (3, "after the interruption")], await access.RowsAsync(restored));
        }
        finally
        {
            await access.ExecuteAsync($"DROP DATABASE IF EXISTS {restored} WITH (FORCE)");
            await access.ExecuteAsync($"DROP DATABASE IF EXISTS {database} WITH (FORCE)");
            await CleanAsync(access, server);
        }
    }

    private static ServerProfile WithWalJob(ClusterAccess access, Action<PostgreSqlSettings> configure)
    {
        var server = access.Profile(configure);
        server.Jobs =
        [
            new BackupJob { Id = "cluster", Name = "Cluster", Kind = BackupKind.Full, Unit = BackupUnit.Instance },
            new BackupJob { Id = "wal", Name = "WAL", Kind = BackupKind.Log, Unit = BackupUnit.Instance },
        ];
        return server;
    }

    private static PostgreSqlBackupService Service(ClusterAccess access, IToolProcessRunner runner)
        => new(access.Connections, new ClientToolLocator(runner, new ProcessEnvironmentVariables()), runner, access.Hardening, TimeProvider.System, NullLogger<PostgreSqlBackupService>.Instance);

    private static async Task WriteSegmentsAsync(ClusterAccess access, int count)
    {
        for (var i = 0; i < count; i++)
        {
            await access.ExecuteAsync("SELECT pg_logical_emit_message(false, 'laganor-test', repeat('x', 1000)); SELECT pg_switch_wal();");
        }
    }

    private static async Task CleanAsync(ClusterAccess access, ServerProfile server)
    {
        DeleteTaken(access);
        foreach (var folder in Directory.EnumerateDirectories(access.StagingDirectory, "laganor-*"))
        {
            Directory.Delete(folder, recursive: true);
        }

        await access.ExecuteAsync($"SELECT pg_drop_replication_slot(slot_name) FROM pg_replication_slots WHERE slot_name = '{PhysicalNames.SlotFor(server.Id)}'");
    }

    private static async Task AssertHoldsEverySegmentAsync(Taken log)
    {
        var size = ulong.Parse(log.Metadata[PhysicalNames.WalSegmentSize], CultureInfo.InvariantCulture);
        var end = Lsn.Parse(log.Metadata[PhysicalNames.EndLsn]).Value;
        var expected = new List<ulong>();
        for (var segment = Lsn.Parse(log.Metadata[PhysicalNames.StartLsn]).Value / size; segment <= (end - 1) / size; segment++)
        {
            expected.Add(segment);
        }

        var held = new List<ulong>();
        await using var stream = File.OpenRead(log.Path);
        await using var reader = new System.Formats.Tar.TarReader(stream);
        while (await reader.GetNextEntryAsync(cancellationToken: Token) is { } entry)
        {
            held.Add((ulong.Parse(entry.Name.AsSpan(8, 8), NumberStyles.HexNumber, CultureInfo.InvariantCulture) * (0x100000000 / size)) + ulong.Parse(entry.Name.AsSpan(16, 8), NumberStyles.HexNumber, CultureInfo.InvariantCulture));
        }

        Assert.True(expected.Count >= 4);
        Assert.Equal(expected, held.Order().Where(s => s <= (end - 1) / size));
    }

    private sealed class StopsHalfway(IToolProcessRunner inner) : IToolProcessRunner
    {
        private const string EndPosition = "--endpos=";
        private const ulong Missing = 5 * 8 * 1024 * 1024;

        public Lsn Stopped { get; private set; }

        public async Task<ToolResult> RunAsync(ToolInvocation invocation, CancellationToken cancellationToken = default)
        {
            if (invocation.Arguments.FirstOrDefault(a => a.StartsWith(EndPosition, StringComparison.Ordinal)) is not { } end)
            {
                return await inner.RunAsync(invocation, cancellationToken);
            }

            Stopped = new Lsn(Lsn.Parse(end[EndPosition.Length..]).Value - Missing);
            var earlier = EndPosition + Stopped;
            var result = await inner.RunAsync(invocation with { Arguments = [.. invocation.Arguments.Select(a => a == end ? earlier : a)] }, cancellationToken);
            Assert.True(result.Succeeded, result.ErrorText);
            return new ToolResult(-1, ["stopped"], TimedOut: true);
        }
    }

    public static async Task AWalBackupWithoutTheSlotBreaksTheChainAsync(ClusterAccess access, Action<PostgreSqlSettings> configure)
    {
        ArgumentNullException.ThrowIfNull(access);
        var server = access.Profile(configure);
        server.Id = "it-noslot";
        server.Jobs =
        [
            new BackupJob { Id = "cluster", Name = "Cluster", Kind = BackupKind.Full, Unit = BackupUnit.Instance },
            new BackupJob { Id = "wal", Name = "WAL", Kind = BackupKind.Log, Unit = BackupUnit.Instance },
        ];
        var runner = new ToolProcessRunner();
        var service = new PostgreSqlBackupService(access.Connections, new ClientToolLocator(runner, new ProcessEnvironmentVariables()), runner, access.Hardening, TimeProvider.System, NullLogger<PostgreSqlBackupService>.Instance);
        var slot = PhysicalNames.SlotFor(server.Id);
        try
        {
            var full = await BackupAsync(service, server, access, BackupKind.Full, null);
            await access.ExecuteAsync($"SELECT pg_drop_replication_slot('{slot}')");

            var check = await new PostgreSqlChain(service).CheckAsync(
                new ChainCheckRequest { Server = server, Database = ArtifactNames.InstanceUnitName, Kind = BackupKind.Log, Candidates = [new(full.Chain, true)] },
                Token);
            Assert.False(check.Intact);
            Assert.Equal(PostgreSqlErrorCodes.WalSlotMissing, check.BreakCode);
            var failure = await Assert.ThrowsAsync<EngineOperationException>(() => BackupAsync(service, server, access, BackupKind.Log, full));
            Assert.Equal(PostgreSqlErrorCodes.WalSlotMissing, failure.Code);
        }
        finally
        {
            DeleteTaken(access);
            await access.ExecuteAsync($"SELECT pg_drop_replication_slot(slot_name) FROM pg_replication_slots WHERE slot_name = '{slot}'");
        }
    }

    private static void DeleteTaken(ClusterAccess access)
    {
        foreach (var file in Directory.EnumerateFiles(access.StagingDirectory, ArtifactNames.InstanceUnitName + "_*"))
        {
            File.Delete(file);
        }
    }

    private static async Task RestoreAsync(PostgreSqlEngineRestore restore, ServerProfile server, ClusterAccess access, IReadOnlyList<ChainRestoreStep> steps, string database, string source, DateTimeOffset? point)
        => await restore.RestoreAsync(
            new EngineRestoreRequest
            {
                Server = server,
                Staging = new StagingPathMap(access.StagingDirectory),
                Steps = steps,
                Database = database,
                SourceDatabase = source,
                Mode = RestoreMode.NewDatabase,
                StopAtUtc = point,
            },
            cancellationToken: Token);

    private static async Task<Taken> BackupAsync(PostgreSqlBackupService service, ServerProfile server, ClusterAccess access, BackupKind kind, Taken? parent)
    {
        var method = PostgreSqlEngine.PostgreSqlCapabilities.FindMethod(kind, BackupUnit.Instance)!;
        var started = DateTimeOffset.UtcNow;
        var artifact = await service.BackupAsync(
            new BackupRequest
            {
                Server = server,
                Database = ArtifactNames.InstanceUnitName,
                Method = method,
                Staging = new StagingPathMap(access.StagingDirectory),
                FileName = BackupFileName.Create(ArtifactNames.InstanceUnitName, started.AddSeconds(Interlocked.Increment(ref _sequence)), method.ArtifactExtension),
                Compression = true,
                Parent = parent?.Chain,
            },
            cancellationToken: Token);
        var chain = new ChainArtifact(Guid.NewGuid().ToString("N"), kind, false, started, DateTimeOffset.UtcNow, artifact.Metadata);
        return new Taken(artifact.Path, artifact.Metadata, chain);
    }

    private sealed record Taken(string Path, IReadOnlyDictionary<string, string> Metadata, ChainArtifact Chain)
    {
        public ChainRestoreStep Step => new(Path, Chain);
    }
}

[Collection(Postgres13Group.Name)]
[Trait("Category", "Integration")]
public sealed class Postgres13PhysicalTests(Postgres13Fixture fixture) : IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await PhysicalFixtures.AllowReplicationAsync(fixture);

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    [Fact]
    public async Task TheClusterIsRestoredToTheChosenMomentInAContainer()
    {
        fixture.RequireTools();
        await PhysicalScenario.BackUpTheClusterAndRestoreOneDatabaseToTheChosenMomentAsync(PhysicalFixtures.Access(fixture, "it-physical-13"), PhysicalFixtures.Container(fixture));
    }

    [Fact]
    public async Task AWalBackupHoldsEverySegmentSinceThePreviousOne()
    {
        fixture.RequireTools();
        await PhysicalScenario.AWalBackupHoldsEverySegmentSinceThePreviousOneAsync(PhysicalFixtures.Access(fixture, "it-segments-13"), PhysicalFixtures.Container(fixture));
    }

    [Fact]
    public async Task AnInterruptedWalBackupGoesOnWhereItStopped()
    {
        fixture.RequireTools();
        await PhysicalScenario.AnInterruptedWalBackupGoesOnWhereItStoppedAsync(PhysicalFixtures.Access(fixture, "it-interrupted-13"), PhysicalFixtures.Container(fixture));
    }

    [Fact]
    public async Task AWalBackupWithoutTheSlotBreaksTheChain()
    {
        fixture.RequireTools();
        await PhysicalScenario.AWalBackupWithoutTheSlotBreaksTheChainAsync(PhysicalFixtures.Access(fixture, "it-noslot"), PhysicalFixtures.Container(fixture));
    }
}

[Collection(Postgres19Group.Name)]
[Trait("Category", "Integration")]
public sealed class Postgres19PhysicalTests(Postgres19Fixture fixture) : IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await PhysicalFixtures.AllowReplicationAsync(fixture);

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    [Fact]
    public async Task TheClusterIsRestoredToTheChosenMomentInAContainer()
    {
        fixture.RequireTools();
        await PhysicalScenario.BackUpTheClusterAndRestoreOneDatabaseToTheChosenMomentAsync(PhysicalFixtures.Access(fixture, "it-physical-19"), PhysicalFixtures.Container(fixture));
    }

    [Fact]
    public async Task AWalBackupHoldsEverySegmentSinceThePreviousOne()
    {
        fixture.RequireTools();
        await PhysicalScenario.AWalBackupHoldsEverySegmentSinceThePreviousOneAsync(PhysicalFixtures.Access(fixture, "it-segments-19"), PhysicalFixtures.Container(fixture));
    }

    [Fact]
    public async Task AnInterruptedWalBackupGoesOnWhereItStopped()
    {
        fixture.RequireTools();
        await PhysicalScenario.AnInterruptedWalBackupGoesOnWhereItStoppedAsync(PhysicalFixtures.Access(fixture, "it-interrupted-19"), PhysicalFixtures.Container(fixture));
    }
}

public static class PhysicalFixtures
{
    public const string AllowReplicationScript = "grep -q '^host replication all all' \"$PGDATA/pg_hba.conf\" || echo 'host replication all all md5' >> \"$PGDATA/pg_hba.conf\"";

    public static async Task AllowReplicationAsync(PostgreSqlFixture fixture)
    {
        ArgumentNullException.ThrowIfNull(fixture);
        var result = await fixture.Container.ExecAsync(["sh", "-c", AllowReplicationScript], TestContext.Current.CancellationToken);
        Assert.Equal(0, result.ExitCode);
        await fixture.ExecuteAsync("SELECT pg_reload_conf()");
    }

    public static ClusterAccess Access(PostgreSqlFixture fixture, string id)
    {
        ArgumentNullException.ThrowIfNull(fixture);
        return new ClusterAccess(
            configure => fixture.Profile(id, PostgreSqlFixture.AdminUser, PostgreSqlFixture.AdminSecretName, configure),
            fixture.Connections,
            fixture.Hardening,
            fixture.StagingDirectory);
    }

    public static Action<PostgreSqlSettings> Container(PostgreSqlFixture fixture)
    {
        ArgumentNullException.ThrowIfNull(fixture);
        return settings =>
        {
            settings.RecoveryRuntime = RecoveryRuntime.Container;
            settings.RecoveryContainerImage = fixture.Image;
        };
    }
}

public sealed class LocalClusterFixture : IAsyncLifetime
{
    public const string SecretName = "pg-local-admin";
    public const string AdminUser = "postgres";

    private readonly string _root = Path.Combine(Path.GetTempPath(), "lg-pgl-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly ToolProcessRunner _runner = new();
    private ServiceProvider? _platform;
    private ClientToolSet? _tools;

    public string? SkipReason { get; private set; }

    public string StagingDirectory => Path.Combine(_root, "st");

    public MemorySecrets Secrets { get; } = new();

    public int Port { get; private set; }

    public string Password { get; } = "Lp-" + Guid.NewGuid().ToString("N")[..12] + "-Aa1!";

    public IDataDirectoryHardening Hardening => _platform!.GetRequiredService<IDataDirectoryHardening>();

    public PostgreSqlConnectionFactory Connections => new(Secrets);

    private string Data => Path.Combine(_root, "d");

    public async ValueTask InitializeAsync()
    {
        var paths = Environment.GetEnvironmentVariable(PostgreSqlFixture.ToolsVariable) is { Length: > 0 } value
            ? value.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            : [];
        var installed = await new ClientToolLocator(_runner, new ProcessEnvironmentVariables()).DiscoverAsync(paths).ConfigureAwait(false);
        var candidates = installed
            .Where(t => t.HasAll(ClientToolSet.ServerTools) && t.HasAll(ClientToolSet.PhysicalBackupTools) && InitDb(t) is not null)
            .OrderByDescending(t => t.Version.Rank)
            .ToList();
        if (candidates.Count == 0)
        {
            SkipReason = $"No PostgreSQL server programs (initdb, pg_ctl, postgres) were found for a local cluster; install them or set {PostgreSqlFixture.ToolsVariable}.";
            return;
        }

        Directory.CreateDirectory(_root);
        Directory.CreateDirectory(StagingDirectory);
        _platform = new ServiceCollection().AddSingleton(new AppPaths(Path.Combine(_root, "h"))).AddLaganorCore().AddLaganorPlatform().BuildServiceProvider();
        Secrets.SetString(SecretName, Password);
        var passwordFile = Path.Combine(_root, "pw");
        await File.WriteAllTextAsync(passwordFile, Password).ConfigureAwait(false);
        var failures = new List<string>();
        foreach (var candidate in candidates)
        {
            PostgreSqlBackupService.TryDeleteDirectory(Data);
            var init = await _runner.RunAsync(new ToolInvocation(InitDb(candidate)!, ["--pgdata=" + Data, "--username=" + AdminUser, "--pwfile=" + passwordFile, "--auth=scram-sha-256", "--encoding=UTF8", "--locale=C"]) { Timeout = TimeSpan.FromMinutes(5) }).ConfigureAwait(false);
            if (init.Succeeded)
            {
                _tools = candidate;
                break;
            }

            failures.Add($"{candidate.Version} in {candidate.Directory}: {init.ErrorText}");
        }

        File.Delete(passwordFile);
        if (_tools is null)
        {
            SkipReason = "initdb could not create a local cluster with any installed server programs: " + string.Join(" | ", failures);
            return;
        }

        Port = FreePort();
        await File.AppendAllTextAsync(
            Path.Combine(Data, "postgresql.conf"),
            string.Create(CultureInfo.InvariantCulture, $"\nport = {Port}\nlisten_addresses = '127.0.0.1'\nunix_socket_directories = ''\nwal_level = replica\nmax_wal_senders = 10\nmax_slot_wal_keep_size = '1GB'\n")).ConfigureAwait(false);
        await File.WriteAllTextAsync(
            Path.Combine(Data, "pg_hba.conf"),
            "host all all 127.0.0.1/32 scram-sha-256\nhost replication all 127.0.0.1/32 scram-sha-256\n").ConfigureAwait(false);
        var start = await _runner.RunAsync(new ToolInvocation(_tools.PathOf(ClientTool.PgCtl), ["start", "--pgdata=" + Data, "--log=" + Path.Combine(_root, "server.log"), "--wait"]) { Timeout = TimeSpan.FromMinutes(2), OutputDrain = TimeSpan.FromSeconds(2) }).ConfigureAwait(false);
        if (!start.Succeeded)
        {
            SkipReason = "The local cluster did not start: " + start.ErrorText;
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_tools is not null && Directory.Exists(Data))
        {
            await _runner.RunAsync(new ToolInvocation(_tools.PathOf(ClientTool.PgCtl), ["stop", "--pgdata=" + Data, "--mode=immediate", "--wait"]) { Timeout = TimeSpan.FromMinutes(2), OutputDrain = TimeSpan.FromSeconds(2) }).ConfigureAwait(false);
        }

        if (_platform is not null)
        {
            await _platform.DisposeAsync().ConfigureAwait(false);
        }

        NpgsqlConnection.ClearAllPools();
        PostgreSqlBackupService.TryDeleteDirectory(_root);
    }

    public ClusterAccess Access(string id)
        => new(
            configure =>
            {
                var profile = new ServerProfile
                {
                    Id = id,
                    Name = id,
                    StagingDirectory = StagingDirectory,
                    Connection = new ConnectionOptions { Host = "127.0.0.1", Port = Port, UserName = AdminUser, PasswordSecretName = SecretName, ConnectTimeoutSeconds = 30 },
                };
                var settings = new PostgreSqlSettings { SslMode = PostgreSqlSslMode.Disable, ClientToolsPaths = [_tools!.Directory], RecoveryRuntime = RecoveryRuntime.Local };
                configure(settings);
                settings.ApplyTo(profile);
                return profile;
            },
            Connections,
            Hardening,
            StagingDirectory);

    private static readonly string[] _initDbNames = ["initdb.exe", "initdb"];

    private static string? InitDb(ClientToolSet tools)
        => _initDbNames.Select(n => Path.Combine(tools.Directory, n)).FirstOrDefault(File.Exists);

    private static int FreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }
}

[CollectionDefinition(Name)]
public sealed class LocalClusterGroup : ICollectionFixture<LocalClusterFixture>
{
    public const string Name = "PostgreSqlLocalCluster";
}

[Collection(LocalClusterGroup.Name)]
[Trait("Category", "Integration")]
public sealed class LocalClusterPhysicalTests(LocalClusterFixture fixture)
{
    [Fact]
    public async Task TheClusterIsRestoredToTheChosenMomentWithTheLocalServerPrograms()
    {
        Assert.SkipWhen(fixture.SkipReason is not null, fixture.SkipReason ?? "");
        await PhysicalScenario.BackUpTheClusterAndRestoreOneDatabaseToTheChosenMomentAsync(fixture.Access("it-local"), _ => { });
    }
}
