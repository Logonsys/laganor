using System.Text.Json;
using Laganor.Core.Chains;
using Laganor.Core.Engines;
using Laganor.Core.Jobs;
using Laganor.Core.Preflight;
using Laganor.Engines.PostgreSql.Physical;
using Laganor.Engines.PostgreSql.Tools;
using Xunit;

namespace Laganor.Engines.PostgreSql.Tests;

public sealed class PhysicalBackupTests
{
    private const string System = "7312345678901234567";
    private static readonly string[] _databases = ["shop", "crm"];

    [Theory]
    [InlineData("psql: error: connection to server on socket \"/tmp/s/.s.PGSQL.5432\" failed: FATAL:  the database system is starting up", true)]
    [InlineData("psql: error: FATAL:  the database system is not yet accepting connections", true)]
    [InlineData("psql: error: FATAL:  the database system is not accepting connections", true)]
    [InlineData("psql: error: FATAL:  password authentication failed for user \"postgres\"", false)]
    [InlineData("psql: error: FATAL:  role \"backup\" does not exist", false)]
    public void ASignInIsRetriedOnlyWhileTheTemporaryInstanceIsStillStarting(string error, bool retried)
    {
        Assert.Equal(retried, PhysicalRecovery.IsStillStarting(["psql: warning: ignored", error]));
    }

    [Fact]
    public void ASignInWithoutAnyErrorIsNotRetried()
    {
        Assert.False(PhysicalRecovery.IsStillStarting([]));
    }

    private static ChainArtifact Artifact(string id, BackupKind kind, string start, string end, int minute, string system = System, string timeline = "1", string format = PhysicalNames.PhysicalFormat)
        => new(
            id,
            kind,
            false,
            new DateTimeOffset(2026, 12, 10, 10, minute, 0, TimeSpan.Zero),
            new DateTimeOffset(2026, 12, 10, 10, minute, 30, TimeSpan.Zero),
            new Dictionary<string, string>
            {
                [PhysicalNames.Format] = kind == BackupKind.Log ? PhysicalNames.WalFormat : format,
                [PhysicalNames.StartLsn] = start,
                [PhysicalNames.EndLsn] = end,
                [PhysicalNames.SystemId] = system,
                [PhysicalNames.Timeline] = timeline,
                [PhysicalNames.Databases] = JsonSerializer.Serialize(_databases),
            });

    [Fact]
    public void WalLocationsParseCompareAndPrintLikePostgreSql()
    {
        var low = Lsn.Parse("0/16B3748");
        var high = Lsn.Parse("1/0");

        Assert.Equal(0x16B3748UL, low.Value);
        Assert.Equal(0x1_0000_0000UL, high.Value);
        Assert.True(low < high);
        Assert.Equal("0/16B3748", low.ToString());
        Assert.Equal("1/0", high.ToString());
        Assert.Equal(high, Lsn.Max(low, high));
        Assert.False(Lsn.TryParse("16B3748", out _));
        Assert.False(Lsn.TryParse("0/", out _));
        Assert.False(Lsn.TryParse("x/1", out _));
    }

    [Fact]
    public void TheManifestGivesTheWalRangeAndTheFileSizes()
    {
        const string manifest = """
            { "PostgreSQL-Backup-Manifest-Version": 1,
              "Files": [ { "Path": "global/pg_control", "Size": 8192 }, { "Path": "PG_VERSION", "Size": 3 } ],
              "WAL-Ranges": [ { "Timeline": 1, "Start-LSN": "0/2000028", "End-LSN": "0/2000100" } ] }
            """;

        var range = Assert.Single(BaseBackupManifest.WalRanges(manifest));
        Assert.Equal(new WalRange(1, Lsn.Parse("0/2000028"), Lsn.Parse("0/2000100")), range);
        Assert.Equal(8192, BaseBackupManifest.FileSizes(manifest)["global/pg_control"]);
        Assert.Throws<InvalidDataException>(() => BaseBackupManifest.WalRanges("""{ "WAL-Ranges": [] }"""));
    }

    [Fact]
    public void AFullSegmentWinsOverAPartialOneAndTheLaterBackupWinsAmongEquals()
    {
        var files = new[]
        {
            WalSegmentFile.From("a/000000010000000000000003.partial", 0)!,
            WalSegmentFile.From("b/000000010000000000000003.gz", 1)!,
            WalSegmentFile.From("b/000000010000000000000004.gz.partial", 1)!,
            WalSegmentFile.From("c/000000010000000000000004.partial", 2)!,
            WalSegmentFile.From("a/000000010000000000000002", 0)!,
        };

        var chosen = WalSelection.Choose(files);

        Assert.Equal(["a/000000010000000000000002", "b/000000010000000000000003.gz", "c/000000010000000000000004.partial"], chosen.Select(f => f.Path));
        Assert.True(chosen[1].Compressed);
        Assert.True(chosen[2].Partial);
        Assert.Null(WalSegmentFile.From("000000010000000000000004.history", 0));
        Assert.False(WalSegmentFile.IsSegmentName("../000000010000000000000004"));
    }

    [Fact]
    public void TheRecoveryConfigurationIsolatesTheInstanceAndStopsAtTheChosenMoment()
    {
        var text = RecoveryConfiguration.Render(new RecoverySettings
        {
            SocketDirectory = @"C:\stage\it's\s",
            HbaFile = "/data/laganor_hba.conf",
            IdentFile = "/data/laganor_ident.conf",
            Target = RecoveryTargetKind.Time,
            TargetTimeUtc = new DateTimeOffset(2026, 12, 10, 13, 59, 43, TimeSpan.Zero),
        });

        Assert.Contains("listen_addresses = ''\n", text, StringComparison.Ordinal);
        Assert.Contains("unix_socket_directories = 'C:/stage/it''s/s'\n", text, StringComparison.Ordinal);
        Assert.Contains("archive_mode = off\n", text, StringComparison.Ordinal);
        Assert.Contains("hot_standby = off\n", text, StringComparison.Ordinal);
        Assert.Contains("shared_preload_libraries = ''\n", text, StringComparison.Ordinal);
        Assert.Contains("restore_command = 'exit 1'\n", text, StringComparison.Ordinal);
        Assert.Contains("recovery_target_time = '2026-12-10 13:59:43.000000+00'\n", text, StringComparison.Ordinal);
        Assert.Contains("recovery_target_action = 'promote'\n", text, StringComparison.Ordinal);
        Assert.DoesNotContain("recovery_target = ", text, StringComparison.Ordinal);
        Assert.Contains("recovery_target = 'immediate'", RecoveryConfiguration.Render(new RecoverySettings { SocketDirectory = "/s", HbaFile = "/h", IdentFile = "/i", Target = RecoveryTargetKind.Immediate }), StringComparison.Ordinal);
        Assert.DoesNotContain("recovery_target", RecoveryConfiguration.Render(new RecoverySettings { SocketDirectory = "/s", HbaFile = "/h", IdentFile = "/i", Target = RecoveryTargetKind.Latest }).Replace("recovery_target_timeline", "", StringComparison.Ordinal).Replace("recovery_target_action", "", StringComparison.Ordinal), StringComparison.Ordinal);
        Assert.Throws<ArgumentException>(() => RecoveryConfiguration.Quote("a\nb"));
        Assert.Equal("local all all trust\n", RecoveryConfiguration.HbaContent);
    }

    [Fact]
    public void TheTargetFollowsThePointAndTheLogs()
    {
        Assert.Equal(RecoveryTargetKind.Immediate, PhysicalRecovery.TargetFor(null, 0));
        Assert.Equal(RecoveryTargetKind.Latest, PhysicalRecovery.TargetFor(null, 2));
        Assert.Equal(RecoveryTargetKind.Time, PhysicalRecovery.TargetFor(DateTimeOffset.UnixEpoch, 2));
    }

    [Fact]
    public void TablespacesAreMappedToTheirUnpackedFolders()
    {
        Assert.Equal("16400 /x/ts/16400\n16401 C:/w/ts/16401\n", RecoveryConfiguration.TablespaceMap([("16400", "/x/ts/16400"), ("16401", @"C:\w\ts\16401")]));
        Assert.Throws<InvalidDataException>(() => RecoveryConfiguration.TablespaceMap([("x", "/a")]));
        Assert.Equal(["16400", "16401"], RecoveryConfiguration.TablespaceOids("16400 /old/a b\n16401 /old/c\n"));
    }

    [Fact]
    public void AWalBackupContinuesWhenItStartsAtOrBeforeTheEndOfThePreviousLink()
    {
        var full = Artifact("full", BackupKind.Full, "0/2000028", "0/3000000", 0);

        Assert.Equal(LogFit.Continues, PostgreSqlChain.Fit(full, Artifact("l1", BackupKind.Log, "0/3000000", "0/5000000", 5)));
        Assert.Equal(LogFit.Continues, PostgreSqlChain.Fit(full, Artifact("l1", BackupKind.Log, "0/2800000", "0/5000000", 5)));
        Assert.Equal(LogFit.Gap, PostgreSqlChain.Fit(full, Artifact("l1", BackupKind.Log, "0/3000001", "0/5000000", 5)));
        Assert.Equal(LogFit.Before, PostgreSqlChain.Fit(full, Artifact("l1", BackupKind.Log, "0/1000000", "0/3000000", 5)));
        Assert.Equal(LogFit.Gap, PostgreSqlChain.Fit(full, Artifact("l1", BackupKind.Log, "0/3000000", "0/5000000", 5, system: "1")));
        Assert.Equal(LogFit.Gap, PostgreSqlChain.Fit(full, Artifact("l1", BackupKind.Log, "0/3000000", "0/5000000", 5, timeline: "2")));
        var dump = new ChainArtifact("dump", BackupKind.Full, false, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, new Dictionary<string, string>());
        Assert.Equal(LogFit.Gap, PostgreSqlChain.Fit(dump, Artifact("l1", BackupKind.Log, "0/3000000", "0/5000000", 5)));
    }

    [Fact]
    public void TheChainContinuesFromTheNewestStoredLinkAndOnlyAClusterBackupCanStartIt()
    {
        var full = Artifact("full", BackupKind.Full, "0/2000028", "0/3000000", 0);
        var newer = Artifact("newer", BackupKind.Full, "0/7000028", "0/8000000", 20);
        var log = Artifact("l1", BackupKind.Log, "0/3000000", "0/5000000", 10);
        var dump = new ChainArtifact("dump", BackupKind.Full, false, DateTimeOffset.UnixEpoch.AddYears(60), DateTimeOffset.UnixEpoch.AddYears(60), new Dictionary<string, string>());

        Assert.Equal("l1", PostgreSqlChain.Choose([new(log, true), new(full, true)]).ParentArtifactId);
        Assert.Equal("full", PostgreSqlChain.Choose([new(dump, true), new(full, true)]).ParentArtifactId);
        Assert.Equal(ChainCodes.BaseFailed, PostgreSqlChain.Choose([new(log, false), new(full, true)]).BreakCode);
        Assert.Equal("newer", PostgreSqlChain.Choose([new(newer, true), new(log, false), new(full, true)]).ParentArtifactId);
        Assert.Equal(ChainCodes.NoBase, PostgreSqlChain.Choose([new(dump, true)]).BreakCode);
        Assert.Equal(["shop", "crm"], new PostgreSqlChain(new StubBackup()).DatabasesIn(full));
        Assert.Null(new PostgreSqlChain(new StubBackup()).DatabasesIn(dump));
    }

    [Fact]
    public void AWalBackupThatMissesSegmentsIsAGapAndANewFullIsTaken()
    {
        ChainArtifact Log(string id, string start, string end, int minutes, string files)
            => Artifact(id, BackupKind.Log, start, end, minutes) is var log
                ? log with { Metadata = new Dictionary<string, string>(log.Metadata) { [PhysicalNames.WalSegmentSize] = "16777216", [PhysicalNames.WalFiles] = files } }
                : throw new InvalidOperationException();
        var full = Artifact("full", BackupKind.Full, "0/2000028", "0/3000000", 0);
        var newer = Artifact("newer", BackupKind.Full, "0/9000028", "0/A000000", 30);
        var hollow = Log("l1", "0/2F00000", "0/6000000", 10, "0");
        var after = Log("l2", "0/6000000", "0/7000100", 20, "2");

        Assert.Equal(LogFit.Gap, PostgreSqlChain.Fit(full, hollow));
        Assert.Equal(LogFit.Gap, PostgreSqlChain.Fit(full, Log("l1", "0/2F00000", "0/6000000", 10, "3")));
        Assert.Equal(LogFit.Continues, PostgreSqlChain.Fit(full, Log("l1", "0/2F00000", "0/6000000", 10, "4")));
        Assert.Equal(LogFit.Continues, PostgreSqlChain.Fit(full, Log("l1", "0/2F00000", "0/6000001", 10, "5")));
        Assert.Equal(LogFit.Before, PostgreSqlChain.Fit(full, Log("l1", "0/3000000", "0/3000000", 10, "0")));
        Assert.Equal(ChainCodes.LogGap, PostgreSqlChain.Choose([new(hollow, true), new(full, true)]).BreakCode);
        Assert.Equal(ChainCodes.LogGap, PostgreSqlChain.Choose([new(after, true), new(hollow, true), new(full, true)]).BreakCode);
        Assert.Equal("newer", PostgreSqlChain.Choose([new(newer, true), new(hollow, true), new(full, true)]).ParentArtifactId);
        Assert.Equal("l3", PostgreSqlChain.Choose([new(Log("l3", "0/A000000", "0/A000100", 40, "1"), true), new(newer, true), new(hollow, true), new(full, true)]).ParentArtifactId);
    }

    [Fact]
    public void TheServerMustStillHoldTheWalWhereTheChainContinues()
    {
        var parent = Artifact("l1", BackupKind.Log, "0/3000000", "0/5000000", 10);
        var identity = new ServerIdentity(System, 1, Lsn.Parse("0/9000000"));
        var held = new ReplicationSlotState(Lsn.Parse("0/5000000"), false, "reserved", 1024);

        Assert.Null(PostgreSqlChain.CheckServer(parent, identity, held));
        Assert.Null(PostgreSqlChain.CheckServer(parent, identity, held with { RestartLsn = Lsn.Parse("0/4000000") }));
        Assert.Equal(PostgreSqlErrorCodes.WalLost, PostgreSqlChain.CheckServer(parent, identity, held with { RestartLsn = Lsn.Parse("0/5000001") }));
        Assert.Equal(PostgreSqlErrorCodes.WalLost, PostgreSqlChain.CheckServer(parent, identity, held with { WalStatus = "lost" }));
        Assert.Equal(PostgreSqlErrorCodes.WalSlotMissing, PostgreSqlChain.CheckServer(parent, identity, null));
        Assert.Equal(PostgreSqlErrorCodes.WalServerChanged, PostgreSqlChain.CheckServer(parent, identity with { SystemId = "1" }, held));
        Assert.Equal(PostgreSqlErrorCodes.WalTimelineChanged, PostgreSqlChain.CheckServer(parent, identity with { Timeline = 2 }, held));
    }

    [Fact]
    public void WalThatAnInterruptedBackupReceivedKeepsTheChainTogether()
    {
        const long Segment = 1024 * 1024;
        var root = Directory.CreateTempSubdirectory("laganor-wal-test-").FullName;
        try
        {
            var folder = WalFolder.For(root, "laganor_erp", System, 1);
            var metadata = new Dictionary<string, string> { [PhysicalNames.EndLsn] = "1/00480000", [PhysicalNames.WalSegmentSize] = "1048576", [PhysicalNames.SystemId] = System, [PhysicalNames.Timeline] = "1" };
            var parent = new ChainArtifact("l1", BackupKind.Log, false, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, metadata);
            string? Code(string restart) => PostgreSqlChain.CheckServer(parent, new ServerIdentity(System, 1, Lsn.Parse("1/00900000")), new ReplicationSlotState(Lsn.Parse(restart), false, "reserved", 1), folder);
            void Write(ulong number, string suffix = "", int length = (int)Segment)
            {
                var content = new byte[length];
                content[0] = 0x16;
                File.WriteAllBytes(Path.Combine(folder, WalFolder.NameOf(number, 1, Segment) + suffix), content);
            }

            var end = Lsn.Parse("1/00480000");
            Assert.Equal("000000010000000100000004", WalFolder.NameOf(WalFolder.SegmentOf(end, Segment), 1, Segment));
            Assert.Equal(WalFolder.SegmentOf(end, Segment), WalFolder.NumberOf("000000010000000100000004", Segment));
            var first = WalFolder.SegmentOf(end, Segment);

            Assert.Null(Code("1/004F0000"));
            Assert.Equal(PostgreSqlErrorCodes.WalLost, Code("1/00500000"));

            Assert.Equal(WalFolder.StartOf(first, Segment), WalFolder.Prepare(folder, 1, end, end, Segment));
            var placeholder = Assert.Single(Directory.GetFiles(folder));
            Assert.Equal((WalFolder.NameOf(first - 1, 1, Segment), Segment), (Path.GetFileName(placeholder), new FileInfo(placeholder).Length));
            Assert.Empty(WalFolder.Received(folder));
            Assert.Empty(WalFolder.Complete(folder, Segment));

            Write(first);
            Write(first + 1, ".gz", 10);
            Write(first + 2, ".partial");
            Assert.Null(Code("1/00680000"));
            Assert.Equal(PostgreSqlErrorCodes.WalLost, Code("1/00700000"));
            Assert.Equal(WalFolder.StartOf(first + 2, Segment), WalFolder.Prepare(folder, 1, end, Lsn.Parse("1/00680000"), Segment));
            Assert.Equal([WalFolder.NameOf(first, 1, Segment), WalFolder.NameOf(first + 1, 1, Segment) + ".gz"], WalFolder.Received(folder).Select(Path.GetFileName));

            Write(first + 3);
            Assert.Equal(PostgreSqlErrorCodes.WalLost, Code("1/00680000"));
            File.Delete(Path.Combine(folder, WalFolder.NameOf(first + 3, 1, Segment)));
            Assert.Equal(WalFolder.StartOf(first + 2, Segment), WalFolder.Prepare(folder, 1, Lsn.Parse("1/00580000"), Lsn.Parse("1/00580000"), Segment));
            Assert.Equal(WalFolder.NameOf(first + 1, 1, Segment) + ".gz", Path.GetFileName(Assert.Single(WalFolder.Received(folder))));
            Assert.Equal(WalFolder.StartOf(first + 4, Segment), WalFolder.Prepare(folder, 1, Lsn.Parse("1/00880000"), Lsn.Parse("1/00880000"), Segment));
            Assert.Empty(WalFolder.Received(folder));

            var other = WalFolder.For(root, "laganor_erp", System, 2);
            Directory.CreateDirectory(other);
            Directory.CreateDirectory(WalFolder.For(root, "laganor_erp2", System, 1));
            Assert.Equal([other], WalFolder.Others(root, "laganor_erp", folder));
            Assert.Equal(2, WalFolder.Others(root, "laganor_erp", null).Count);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void TheSlotFindingWarnsWhenTheServerKeepsWalWithoutLimit()
    {
        var bounded = new PhysicalSettings("replica", 10, "10240");
        var slot = new ReplicationSlotState(Lsn.Parse("0/5000000"), false, "reserved", 1024);

        Assert.Equal((CheckStatus.Ok, PostgreSqlPreflightFindings.PhysicalReady), PostgreSqlPreflight.SlotFinding(bounded, slot));
        Assert.Equal((CheckStatus.Warning, PostgreSqlPreflightFindings.SlotUnbounded), PostgreSqlPreflight.SlotFinding(bounded with { MaxSlotWalKeepSize = "-1" }, slot));
        Assert.Equal((CheckStatus.Warning, PostgreSqlPreflightFindings.SlotNotYetCreated), PostgreSqlPreflight.SlotFinding(bounded, null));
        Assert.Equal((CheckStatus.Error, PostgreSqlErrorCodes.WalLost), PostgreSqlPreflight.SlotFinding(bounded, slot with { WalStatus = "lost" }));
    }

    [Fact]
    public void OnlyAnEnabledLogJobForTheWholeServerAsksForASlot()
    {
        var server = Profiles.Server();
        Assert.False(PostgreSqlBackupService.WantsSlot(server));
        server.Jobs = [new BackupJob { Id = "logs", Kind = BackupKind.Log, Unit = BackupUnit.Instance, Enabled = false }];
        Assert.False(PostgreSqlBackupService.WantsSlot(server));
        Assert.True(PostgreSqlPreflight.HasClusterJobs(new Core.Configuration.ServerProfile { Id = "x", Jobs = [new BackupJob { Id = "f", Unit = BackupUnit.Instance }] }));
        server.Jobs[0].Enabled = true;
        Assert.True(PostgreSqlBackupService.WantsSlot(server));
        Assert.Equal("laganor_pg_main", PhysicalNames.SlotFor("pg-main"));
        Assert.Equal(PhysicalNames.MaxSlotNameLength, PhysicalNames.SlotFor(new string('a', 100)).Length);
    }

    [Fact]
    public void TheToolArgumentsAskForAStreamedTarBackupAndStopAtTheChosenWalLocation()
    {
        Assert.Equal(
            ["--pgdata=/s/p", "--format=tar", "--wal-method=stream", "--checkpoint=fast", "--no-password", "--label=laganor", "--progress", "--gzip", "--slot=laganor_pg", "--create-slot"],
            PostgreSqlBackupService.BaseBackupArguments("/s/p", compress: true, "laganor_pg", createSlot: true));
        Assert.DoesNotContain("--create-slot", PostgreSqlBackupService.BaseBackupArguments("/s/p", compress: false, "laganor_pg", createSlot: false));
        Assert.DoesNotContain(PostgreSqlBackupService.BaseBackupArguments("/s/p", compress: false, null, createSlot: false), a => a.StartsWith("--slot", StringComparison.Ordinal));
        Assert.Equal(
            ["--directory=/s/w", "--slot=laganor_pg", "--endpos=0/5000000", "--no-loop", "--no-password", "--compress=5"],
            PostgreSqlBackupService.ReceiveWalArguments("/s/w", "laganor_pg", Lsn.Parse("0/5000000"), compress: true));
        Assert.Equal(42, PostgreSqlBackupService.ProgressPercent("12345/29393 kB (42%), 0/1 tablespace"));
        Assert.Equal(99, PostgreSqlBackupService.ProgressPercent("29393/29393 kB (100%), 1/1 tablespace"));
        Assert.Null(PostgreSqlBackupService.ProgressPercent("waiting for checkpoint"));
    }

    [Theory]
    [InlineData("FATAL:  no pg_hba.conf entry for replication connection from host \"172.17.0.1\"", PostgreSqlErrorCodes.ReplicationNotAllowed)]
    [InlineData("FATAL:  must be superuser or replication role to start walsender", PostgreSqlErrorCodes.ReplicationPrivilegeMissing)]
    [InlineData("FATAL:  number of requested standby connections exceeds max_wal_senders (currently 1)", PostgreSqlErrorCodes.WalSendersExhausted)]
    [InlineData("ERROR:  replication slot \"laganor_pg\" does not exist", PostgreSqlErrorCodes.WalSlotMissing)]
    [InlineData("ERROR:  requested WAL segment 000000010000000000000003 has already been removed", PostgreSqlErrorCodes.WalLost)]
    public void ToolFailuresOfReplicationAreNamed(string line, string code)
        => Assert.Equal(code, PostgreSqlBackupService.PhysicalToolFailure("pg_basebackup", new ToolResult(1, ["pg_basebackup: error: " + line], false)).Code);

    [Fact]
    public void ARecoveryThatEndsBeforeTheTargetIsNamed()
    {
        Assert.Equal(PostgreSqlErrorCodes.RecoveryTargetNotReached, PhysicalRecovery.StartFailure("2026-12-10 FATAL:  recovery ended before configured recovery target was reached", "").Failure);
        var other = PhysicalRecovery.StartFailure("LOG:  starting\n2026-12-10 FATAL:  could not access file \"timescaledb\"", "pg_ctl: could not start server");
        Assert.Equal(PostgreSqlErrorCodes.RecoveryFailed, other.Failure);
        Assert.Contains("timescaledb", other.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void TheContainerImageNamesTheMajorVersionAndTheSettingsRoundTrip()
    {
        var settings = PostgreSqlSettings.From(Profiles.Server(s =>
        {
            s.RecoveryRuntime = RecoveryRuntime.Container;
            s.RecoveryContainerCommand = "podman";
            s.RecoveryContainerImage = "registry.example/postgres:{major}-alpine";
        }));

        Assert.Equal(RecoveryRuntime.Container, settings.RecoveryRuntime);
        Assert.Equal("podman", settings.RecoveryContainerCommand);
        Assert.Equal("registry.example/postgres:17-alpine", settings.ContainerImageFor(17));
        Assert.Equal("postgres:13", new PostgreSqlSettings().ContainerImageFor(13));
        Assert.Equal(RecoveryRuntime.Local, new PostgreSqlSettings().RecoveryRuntime);
    }

    [Fact]
    public void TheWorkFolderGetsTheIsolatingConfigurationAndKeepsTheSourceFilesAside()
    {
        var data = Path.Combine(Path.GetTempPath(), "lg-recovery-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(data);
        try
        {
            File.WriteAllText(Path.Combine(data, "postgresql.conf"), "shared_preload_libraries = 'timescaledb'\n");
            File.WriteAllText(Path.Combine(data, "postgresql.auto.conf"), "archive_command = 'cp %p /mnt'\n");
            File.WriteAllText(Path.Combine(data, "standby.signal"), "");
            PhysicalRecovery.WriteConfiguration(
                data,
                new RecoverySettings { SocketDirectory = "/s", HbaFile = "/h", IdentFile = "/i", Target = RecoveryTargetKind.Immediate },
                [("16400", "/w/ts/16400")]);

            Assert.Contains("shared_preload_libraries = ''", File.ReadAllText(Path.Combine(data, "postgresql.conf")), StringComparison.Ordinal);
            Assert.Equal("", File.ReadAllText(Path.Combine(data, "postgresql.auto.conf")));
            Assert.True(File.Exists(Path.Combine(data, "postgresql.conf.source")));
            Assert.True(File.Exists(Path.Combine(data, "postgresql.auto.conf.source")));
            Assert.True(File.Exists(Path.Combine(data, "recovery.signal")));
            Assert.False(File.Exists(Path.Combine(data, "standby.signal")));
            Assert.Equal("16400 /w/ts/16400\n", File.ReadAllText(Path.Combine(data, "tablespace_map")));
            Assert.Equal("local all all trust\n", File.ReadAllText(Path.Combine(data, RecoveryConfiguration.HbaFileName)));
        }
        finally
        {
            Directory.Delete(data, recursive: true);
        }
    }

    [Fact]
    public void ARestoreFromTheWholeServerNeedsRoomForItsDataAndWalTwiceInAContainer()
    {
        const long Segment = 16 * 1024 * 1024;
        var full = Artifact("full", BackupKind.Full, "0/2000028", "0/3000000", 0);
        full = full with { Metadata = new Dictionary<string, string>(full.Metadata) { [PhysicalNames.DataBytes] = "100000000", [PhysicalNames.WalSegmentSize] = "16777216" } };
        var log = Artifact("l1", BackupKind.Log, "0/3000000", "0/5000000", 5);
        log = log with { Metadata = new Dictionary<string, string>(log.Metadata) { [PhysicalNames.WalFiles] = "3", [PhysicalNames.WalSegmentSize] = "16777216" } };
        var restore = new PostgreSqlEngineRestore(new PostgreSqlConnectionFactory(), new StubBackup(), Microsoft.Extensions.Logging.Abstractions.NullLogger<PostgreSqlEngineRestore>.Instance);

        Assert.Equal(100_000_000 + (4 * Segment), restore.WorkBytes(Profiles.Server(), [full, log]));
        Assert.Equal(2 * (100_000_000 + (4 * Segment)), restore.WorkBytes(Profiles.Server(s => s.RecoveryRuntime = RecoveryRuntime.Container), [full, log]));
        var dump = new ChainArtifact("dump", BackupKind.Full, false, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, new Dictionary<string, string>());
        Assert.Null(restore.WorkBytes(Profiles.Server(), [dump]));
    }

    private sealed class StubBackup : IPostgreSqlBackup
    {
        public Task<ServerIdentity> IdentifyAsync(Core.Configuration.ServerProfile server, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<ReplicationSlotState?> ReadSlotAsync(Core.Configuration.ServerProfile server, string slot, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<PhysicalSettings> ReadPhysicalSettingsAsync(Core.Configuration.ServerProfile server, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<PostgreSqlRestoreResult> RestoreDatabaseAsync(Core.Engines.StagedArtifact artifact, string newDatabaseName, PostgreSqlRestoreOptions options, IProgress<int>? percent = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<GlobalsRestoreResult> RestoreGlobalsAsync(Core.Engines.StagedArtifact artifact, bool stopOnError = false, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<Archive.ArchiveToc> ReadArchiveAsync(string path, IReadOnlyList<string> clientToolsPaths, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<BackupArtifact> BackupAsync(BackupRequest request, IProgress<int>? percent = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task VerifyAsync(Core.Engines.StagedArtifact artifact, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task RestoreAsNewDatabaseAsync(Core.Engines.StagedArtifact artifact, string newDatabaseName, IProgress<int>? percent = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }
}
