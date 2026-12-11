using Laganor.Core.Backup;
using Laganor.Core.Catalog;
using Laganor.Persistence.History;
using Xunit;

namespace Laganor.Persistence.Tests;

public sealed class BackupCatalogTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static CatalogArtifact Artifact(string unit, DateTimeOffset started, string source = "erp") => new()
    {
        ArtifactId = ArtifactKeys.NewArtifactId(started),
        SourceId = source,
        EngineId = "sqlserver",
        Unit = unit,
        StartedUtc = started,
        FinishedUtc = started.AddMinutes(3),
        PlaintextSize = 1000,
        PlaintextSha256 = new string('A', 64),
        Encrypted = true,
        KeyId = "0123-4567-89ab-cdef-0123-4567-89ab-cdef",
        ChunkSize = 4 * 1024 * 1024,
        ProductVersion = "0.1.0-alpha",
        EngineMetadata = "{\"sqlserver.compressed\":\"true\"}",
        Parts = [new ArtifactPart($"{unit}.bak", 1000, new string('A', 64))],
    };

    private static CatalogCopy Copy(CatalogArtifact artifact, string target, CopyState state = CopyState.Committed) => new()
    {
        ArtifactId = artifact.ArtifactId,
        TargetId = target,
        State = state,
        ManifestKey = $"erp/{artifact.Unit}/{artifact.ArtifactId}/manifest.json.enc",
        DataObjectKey = $"erp/{artifact.Unit}/{artifact.ArtifactId}/{artifact.Unit}.bak.enc",
        CiphertextSize = 1129,
        CiphertextSha256 = new string('B', 64),
        Parts = [new CopyPart($"{artifact.Unit}.bak", $"erp/{artifact.Unit}/{artifact.ArtifactId}/{artifact.Unit}.bak.enc", 1129, new string('B', 64))],
        CreatedUtc = artifact.FinishedUtc,
        CommittedUtc = artifact.FinishedUtc.AddSeconds(1),
        StateChangedUtc = artifact.FinishedUtc.AddSeconds(1),
        RetainUntilUtc = state == CopyState.Committed ? artifact.FinishedUtc.AddDays(30) : null,
    };

    [Fact]
    public async Task ArtifactsAndCopiesRoundTrip()
    {
        await using var database = await TestDatabase.CreateAsync();
        var artifact = Artifact("Sales", TestDatabase.Start.AddTicks(1234));
        var expected = artifact with { StartedUtc = TestDatabase.Start, FinishedUtc = TestDatabase.Start.AddMinutes(3) };

        await database.Catalog.UpsertArtifactAsync(artifact, Ct);
        await database.Catalog.UpsertCopyAsync(Copy(expected, "nas"), Ct);
        var loaded = await database.Catalog.GetArtifactAsync(artifact.ArtifactId, Ct);
        var copy = Assert.Single(await database.Catalog.GetCopiesAsync(artifact.ArtifactId, Ct));

        Assert.NotNull(loaded);
        Assert.True(expected.Equivalent(loaded));
        Assert.True(Copy(expected, "nas").Equivalent(copy));
        Assert.Equal("committed", database.ScalarText("SELECT state FROM catalog_copies"));
    }

    [Fact]
    public async Task UpsertsReplaceTheExistingRows()
    {
        await using var database = await TestDatabase.CreateAsync();
        var artifact = Artifact("Sales", TestDatabase.Start);
        await database.Catalog.UpsertArtifactAsync(artifact, Ct);
        await database.Catalog.UpsertCopyAsync(Copy(artifact, "nas", CopyState.Uploading), Ct);

        await database.Catalog.UpsertArtifactAsync(artifact with { PlaintextSize = 5 }, Ct);
        await database.Catalog.UpsertCopyAsync(Copy(artifact, "nas") with { State = CopyState.Missing, ErrorCode = "storage.not-found" }, Ct);

        Assert.Equal(5, (await database.Catalog.GetArtifactAsync(artifact.ArtifactId, Ct))!.PlaintextSize);
        var copy = Assert.Single(await database.Catalog.GetCopiesAsync(artifact.ArtifactId, Ct));
        Assert.Equal(CopyState.Missing, copy.State);
        Assert.Equal("storage.not-found", copy.ErrorCode);
        Assert.Equal(1, database.Scalar("SELECT COUNT(*) FROM catalog_copies"));
    }

    [Fact]
    public async Task ACopyNeedsItsArtifactAndAnArtifactNeedsAValidId()
    {
        await using var database = await TestDatabase.CreateAsync();
        var artifact = Artifact("Sales", TestDatabase.Start);

        var orphan = await Assert.ThrowsAsync<PersistenceException>(() => database.Catalog.UpsertCopyAsync(Copy(artifact, "nas"), Ct));
        var invalid = await Assert.ThrowsAsync<PersistenceValidationException>(() => database.Catalog.UpsertArtifactAsync(artifact with { ArtifactId = "../x" }, Ct));

        Assert.Equal(PersistenceErrors.NotFound, orphan.Code);
        Assert.Contains(invalid.Errors, e => e.Field == "artifactId");
    }

    [Fact]
    public async Task ListingFiltersByTargetSourceUnitAndState()
    {
        await using var database = await TestDatabase.CreateAsync();
        var older = Artifact("Sales", TestDatabase.Start.AddDays(-2));
        var newer = Artifact("Sales", TestDatabase.Start.AddDays(-1));
        var hr = Artifact("Hr", TestDatabase.Start.AddDays(-3));
        var foreign = Artifact("Sales", TestDatabase.Start, source: "crm");
        foreach (var artifact in new[] { older, newer, hr, foreign })
        {
            await database.Catalog.UpsertArtifactAsync(artifact, Ct);
            await database.Catalog.UpsertCopyAsync(Copy(artifact, "nas"), Ct);
        }

        await database.Catalog.UpsertCopyAsync(Copy(newer, "offsite", CopyState.Failed), Ct);

        var erpOnNas = await database.Catalog.ListAsync(new CatalogQuery { TargetId = "nas", SourceId = "erp" }, Ct);
        var committedSales = await database.Catalog.ListAsync(
            new CatalogQuery { SourceId = "erp", Unit = "Sales", States = [CopyState.Committed] }, Ct);
        var failed = await database.Catalog.ListAsync(new CatalogQuery { States = [CopyState.Failed, CopyState.Missing] }, Ct);

        Assert.Equal([hr.ArtifactId, older.ArtifactId, newer.ArtifactId], erpOnNas.Select(e => e.Artifact.ArtifactId));
        Assert.Equal([older.ArtifactId, newer.ArtifactId], committedSales.Select(e => e.Artifact.ArtifactId));
        Assert.Equal(("offsite", newer.ArtifactId), (Assert.Single(failed).Copy.TargetId, failed[0].Artifact.ArtifactId));
    }

    [Fact]
    public async Task ListingCanTellAGlobalsUnitFromADatabaseWithTheSameName()
    {
        await using var database = await TestDatabase.CreateAsync();
        var globals = Artifact(ArtifactNames.GlobalsUnitName, TestDatabase.Start.AddDays(-2)) with { UnitKind = ArtifactNames.GlobalsUnit };
        var named = Artifact(ArtifactNames.GlobalsUnitName, TestDatabase.Start.AddDays(-1));
        foreach (var artifact in new[] { globals, named })
        {
            await database.Catalog.UpsertArtifactAsync(artifact, Ct);
            await database.Catalog.UpsertCopyAsync(Copy(artifact, "nas"), Ct);
        }

        var onlyGlobals = await database.Catalog.ListAsync(new CatalogQuery { Unit = ArtifactNames.GlobalsUnitName, UnitKind = ArtifactNames.GlobalsUnit }, Ct);
        var both = await database.Catalog.ListAsync(new CatalogQuery { Unit = ArtifactNames.GlobalsUnitName }, Ct);

        Assert.Equal(globals.ArtifactId, Assert.Single(onlyGlobals).Artifact.ArtifactId);
        Assert.Equal(2, both.Count);
    }

    [Fact]
    public async Task RunHistoryKeepsTheArtifactIdAndThePerTargetCopies()
    {
        await using var database = await TestDatabase.CreateAsync();
        var result = Samples.Success("Sales") with
        {
            ArtifactId = "20261201T080000000Z-0a1b2c3d",
            Copies =
            [
                new BackupCopyResult("nas", BackupCopyStatus.Committed) { DataObjectKey = "erp/Sales/x.bak.enc", CiphertextSize = 12, Attempts = 2 },
                new BackupCopyResult("offsite", BackupCopyStatus.Failed) { ErrorCode = "storage.unavailable", ErrorDetail = "down" },
            ],
        };

        var id = await database.History.AppendEntryAsync(Samples.Run("erp", TestDatabase.Start, results: result), Ct);
        var loaded = (await database.History.GetAsync(id, Ct))!.Report.Results.Single();

        Assert.Equal(result.ArtifactId, loaded.ArtifactId);
        Assert.Equal(result.Copies, loaded.Copies);
        Assert.Equal(1, database.Scalar("SELECT COUNT(*) FROM backup_run_databases WHERE artifact_id = '20261201T080000000Z-0a1b2c3d'"));
    }

    [Fact]
    public async Task RunsWithoutCopiesStillRoundTrip()
    {
        await using var database = await TestDatabase.CreateAsync();

        var id = await database.History.AppendEntryAsync(Samples.Run("erp", TestDatabase.Start, results: Samples.Failure("Sales")), Ct);
        var loaded = (await database.History.GetAsync(id, Ct))!.Report.Results.Single();

        Assert.Null(loaded.ArtifactId);
        Assert.Empty(loaded.Copies);
        Assert.Equal(RunOutcome.Failed, (await database.History.GetAsync(id, Ct))!.Outcome);
    }
}
