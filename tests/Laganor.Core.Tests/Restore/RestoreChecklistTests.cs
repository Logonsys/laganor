using Laganor.Core.Catalog;
using Laganor.Core.Chains;
using Laganor.Core.Engines;
using Laganor.Core.Restore;
using Xunit;

namespace Laganor.Core.Tests.Restore;

public sealed class RestoreChecklistTests
{
    private static readonly DateTimeOffset _point = new(2026, 12, 1, 9, 15, 0, TimeSpan.Zero);

    private static RestorePlanning Planning(bool encrypted = true, string key = "3c16-b87b")
    {
        var artifact = new CatalogArtifact
        {
            ArtifactId = "a1",
            SourceId = "erp",
            EngineId = "fake",
            Unit = "Billing",
            BackupKind = ArtifactNames.FullBackup,
            PlaintextSize = 1000,
            Encrypted = encrypted,
            KeyId = encrypted ? key : null,
        };
        return new RestorePlanning
        {
            Plan = new RestorePlan([new RestoreStep(artifact, "nas")], _point, StopsAtPoint: true),
            Downloads = [new RestoreDownload("nas", 900, 1)],
        };
    }

    private static RestoreChecklistInput Input(RestorePlanning? planning = null) => new()
    {
        Planning = planning ?? Planning(),
        Database = "Billing",
        TargetDatabase = "Billing_restore",
        TargetServer = "ERP production",
        Facts = new RestoreTargetFacts { Reachable = true, CanRestore = true, LoginName = "svc", DiskFreeBytes = 10_000, DiskPath = "/data/" },
        StagingFreeBytes = 100_000,
        AvailableKeys = new HashSet<string>(StringComparer.Ordinal) { "3c16-b87b" },
        DatabaseBytes = 4000,
        ReportsDiskSpace = true,
    };

    private static RestoreCheck Row(IReadOnlyList<RestoreCheck> rows, string code) => rows.Single(r => r.Code == code);

    [Fact]
    public void AHealthyNewDatabaseRestoreNeedsNoAcknowledgementAndIsNotBlocked()
    {
        var rows = RestoreChecklist.Evaluate(Input());

        Assert.Equal(
            [RestoreCheckCodes.DataLoss, RestoreCheckCodes.Download, RestoreCheckCodes.Staging, RestoreCheckCodes.Key, RestoreCheckCodes.Permissions, RestoreCheckCodes.TargetDisk, RestoreCheckCodes.Duration],
            rows.Select(r => r.Code));
        Assert.DoesNotContain(rows, r => r.Blocks || r.NeedsAcknowledgement);
        Assert.Equal(_point, Row(rows, RestoreCheckCodes.DataLoss).PointUtc);
        Assert.Equal(900, Row(rows, RestoreCheckCodes.Download).NeededBytes);
        Assert.Equal(RestoreCheckVariants.Enough, Row(rows, RestoreCheckCodes.TargetDisk).Variant);
        Assert.Equal(RestoreCheckVariants.NoBasis, Row(rows, RestoreCheckCodes.Duration).Variant);
    }

    [Theory]
    [InlineData(500L, RestoreCheckStatus.Failure, RestoreCheckVariants.TooSmall)]
    [InlineData(1200L, RestoreCheckStatus.Warning, RestoreCheckVariants.Tight)]
    [InlineData(2000L, RestoreCheckStatus.Ok, RestoreCheckVariants.Enough)]
    public void StagingSpaceIsComparedWithWhatTheRestoreDownloads(long free, RestoreCheckStatus status, string variant)
    {
        var row = Row(RestoreChecklist.Evaluate(Input() with { StagingFreeBytes = free }), RestoreCheckCodes.Staging);

        Assert.Equal((status, variant), (row.Status, row.Variant));
    }

    [Fact]
    public void ACompressedPartNeedsRoomForItsDecompressedFileToo()
    {
        var planning = Planning();
        var artifact = planning.Plan!.Steps[0].Artifact with { Parts = [new ArtifactPart("billing.sql.zst", 1000, new string('a', 64)) { DecodedSize = 6000 }] };
        planning = planning with { Plan = planning.Plan with { Steps = [new RestoreStep(artifact, "nas")] } };

        var row = Row(RestoreChecklist.Evaluate(Input(planning) with { StagingFreeBytes = 100_000 }), RestoreCheckCodes.Staging);

        Assert.Equal(7000, row.NeededBytes);
    }

    [Fact]
    public void TheWorkSpaceTheEngineNeedsIsAddedToTheDownload()
    {
        var row = Row(RestoreChecklist.Evaluate(Input() with { StagingFreeBytes = 2000, WorkBytes = 1500 }), RestoreCheckCodes.Staging);

        Assert.Equal(2500, row.NeededBytes);
        Assert.Equal(RestoreCheckStatus.Failure, row.Status);
    }

    [Fact]
    public void BackupsTheDatabaseServerReadsItselfNeedNoStagingSpace()
    {
        var all = RestoreChecklist.Evaluate(Input() with { StagingFreeBytes = null, ServerReadsAll = true, ServerReadBytes = 1000 });
        var some = Row(RestoreChecklist.Evaluate(Input() with { StagingFreeBytes = 2000, ServerReadBytes = 400 }), RestoreCheckCodes.Staging);

        Assert.Equal((RestoreCheckStatus.Ok, RestoreCheckVariants.ServerReads), (Row(all, RestoreCheckCodes.Staging).Status, Row(all, RestoreCheckCodes.Staging).Variant));
        Assert.Equal(RestoreCheckVariants.ServerReads, Row(all, RestoreCheckCodes.Download).Variant);
        Assert.False(Row(all, RestoreCheckCodes.Staging).NeedsAcknowledgement);
        Assert.Equal(600, some.NeededBytes);
    }

    [Fact]
    public void UnknownStagingSpaceIsAWarningToAcknowledge()
    {
        var row = Row(RestoreChecklist.Evaluate(Input() with { StagingFreeBytes = null }), RestoreCheckCodes.Staging);

        Assert.True(row.NeedsAcknowledgement);
        Assert.Equal(RestoreCheckVariants.Unreadable, row.Variant);
    }

    [Fact]
    public void AMissingKeyBlocksAndNamesTheKey()
    {
        var row = Row(RestoreChecklist.Evaluate(Input(Planning(key: "dead-beef"))), RestoreCheckCodes.Key);

        Assert.True(row.Blocks);
        Assert.Equal([new RestoreKeyState("dead-beef", false)], row.Keys);
        Assert.Equal(RestoreCheckVariants.Unencrypted, Row(RestoreChecklist.Evaluate(Input(Planning(encrypted: false))), RestoreCheckCodes.Key).Variant);
    }

    [Fact]
    public void AnUnreachableOrRefusingTargetBlocksAndTheDiskRowIsLeftOut()
    {
        var unreachable = RestoreChecklist.Evaluate(Input() with { Facts = RestoreTargetFacts.Unreachable(RestoreCodes.TargetUnreachable, "timeout") });
        var refused = RestoreChecklist.Evaluate(Input() with { Facts = new RestoreTargetFacts { Reachable = true, CanRestore = false, PermissionCode = "fake.no-create" } });

        Assert.True(Row(unreachable, RestoreCheckCodes.Permissions).Blocks);
        Assert.DoesNotContain(unreachable, r => r.Code == RestoreCheckCodes.TargetDisk);
        Assert.Equal("fake.no-create", Row(refused, RestoreCheckCodes.Permissions).ReasonCode);
        Assert.True(Row(refused, RestoreCheckCodes.Permissions).Blocks);
    }

    [Theory]
    [InlineData(false, true, false, RestoreCheckStatus.Info)]
    [InlineData(false, true, true, RestoreCheckStatus.Failure)]
    [InlineData(true, true, true, null)]
    [InlineData(null, true, true, null)]
    [InlineData(false, false, true, null)]
    public void ACheckTheSignInMayNotRunIsNamedForARestoreAndBlocksADrill(bool? canCheck, bool check, bool drill, RestoreCheckStatus? status)
    {
        var input = Input();
        var rows = RestoreChecklist.Evaluate(input with { Check = check, Drill = drill, Facts = input.Facts with { CanCheckCopy = canCheck, CanRemoveCopy = true } });

        var row = rows.SingleOrDefault(r => r.Code == RestoreCheckCodes.ConsistencyCheck);
        Assert.Equal(status, row?.Status);
        Assert.Equal(status is null ? null : RestoreCodes.CheckNotPermitted, row?.ReasonCode);
        Assert.Equal(status is null ? null : drill ? RestoreCheckVariants.Blocked : RestoreCheckVariants.Denied, row?.Variant);
        Assert.DoesNotContain(rows, r => r.NeedsAcknowledgement);
        Assert.Equal(RestoreCheckStatus.Ok, Row(rows, RestoreCheckCodes.Permissions).Status);
    }

    [Theory]
    [InlineData(false, true, true)]
    [InlineData(false, false, false)]
    [InlineData(null, true, false)]
    [InlineData(true, true, false)]
    public void ADrillIsBlockedOnlyWhenItsCopyWouldStay(bool? canRemove, bool drill, bool blocks)
    {
        var input = Input();
        var row = Row(RestoreChecklist.Evaluate(input with { Drill = drill, Facts = input.Facts with { CanRemoveCopy = canRemove } }), RestoreCheckCodes.Permissions);

        Assert.Equal(blocks, row.Blocks);
        Assert.Equal(blocks ? RestoreCodes.RemovalNotPermitted : null, row.ReasonCode);
    }

    [Theory]
    [InlineData(3000L, RestoreCheckStatus.Failure)]
    [InlineData(4500L, RestoreCheckStatus.Warning)]
    [InlineData(10_000L, RestoreCheckStatus.Ok)]
    public void TheTargetDiskMustHoldTheDatabase(long free, RestoreCheckStatus status)
    {
        var input = Input() with { Facts = Input().Facts with { DiskFreeBytes = free } };

        Assert.Equal(status, Row(RestoreChecklist.Evaluate(input), RestoreCheckCodes.TargetDisk).Status);
    }

    [Fact]
    public void AnEngineThatCannotTellTheDiskSpaceSaysSoWithoutBlocking()
    {
        var row = Row(RestoreChecklist.Evaluate(Input() with { ReportsDiskSpace = false, DiskSpaceReason = "fake.no-disk" }), RestoreCheckCodes.TargetDisk);

        Assert.Equal((RestoreCheckStatus.Info, RestoreCheckVariants.Unknown, "fake.no-disk"), (row.Status, row.Variant, row.ReasonCode));
    }

    [Fact]
    public void ReplacingIsAWarningAndClosingSessionsAndEndingTheChainAreNamed()
    {
        var rows = RestoreChecklist.Evaluate(Input() with
        {
            Mode = RestoreMode.Replace,
            ReplacesBackedUpDatabase = true,
            Facts = Input().Facts with { OtherSessions = 3 },
        });

        Assert.True(Row(rows, RestoreCheckCodes.DataLoss).NeedsAcknowledgement);
        Assert.Equal(3, Row(rows, RestoreCheckCodes.Sessions).Sessions);
        Assert.True(Row(rows, RestoreCheckCodes.LogChain).NeedsAcknowledgement);
        Assert.Equal(RestoreCheckVariants.Replace, Row(rows, RestoreCheckCodes.TargetDisk).Variant);
    }

    [Fact]
    public void TheDurationIsEstimatedOnlyFromAMeasuredBasisAndNamesIt()
    {
        var basis = new RestoreRateBasis(Drill: true, "Billing", _point);
        var full = Row(RestoreChecklist.Evaluate(Input() with { Check = true, Rates = new RestoreRates(90, 100, 400, basis) }), RestoreCheckCodes.Duration);
        var partial = Row(RestoreChecklist.Evaluate(Input() with { Check = true, Rates = new RestoreRates(null, 100, null, basis) }), RestoreCheckCodes.Duration);

        Assert.Equal(RestoreCheckVariants.Estimate, full.Variant);
        Assert.Equal(10 + 10 + 10, full.Seconds);
        Assert.Same(basis, full.Basis);
        Assert.Equal(RestoreCheckVariants.Partial, partial.Variant);
        Assert.Null(partial.Seconds);
        Assert.Equal(10, partial.RestoreSeconds);
    }
}
