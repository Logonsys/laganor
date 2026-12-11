using Laganor.Core.Catalog;
using Laganor.Persistence.Audit;
using Laganor.Persistence.Catalog;
using Laganor.Persistence.Keys;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Laganor.Persistence.Tests;

public sealed class CatalogReaderAndEscrowTests
{
    private const string KeyA = "0123-4567-89ab-cdef-0123-4567-89ab-cdef";
    private const string KeyB = "ffff-4567-89ab-cdef-0123-4567-89ab-cdef";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static CatalogArtifact Artifact(string unit, DateTimeOffset started, string source = "erp", string key = KeyA, string unitKind = ArtifactNames.DatabaseUnit) => new()
    {
        ArtifactId = ArtifactKeys.NewArtifactId(started),
        SourceId = source,
        EngineId = "sqlserver",
        Unit = unit,
        UnitKind = unitKind,
        StartedUtc = started,
        FinishedUtc = started.AddMinutes(1),
        PlaintextSize = 1000,
        Encrypted = true,
        KeyId = key,
    };

    private static CatalogCopy Copy(CatalogArtifact artifact, string target, CopyState state = CopyState.Committed) => new()
    {
        ArtifactId = artifact.ArtifactId,
        TargetId = target,
        State = state,
        ManifestKey = $"erp/{artifact.ArtifactId}/manifest",
        CiphertextSize = 100,
        CreatedUtc = artifact.FinishedUtc,
        StateChangedUtc = artifact.FinishedUtc,
    };

    private static async Task<List<CatalogArtifact>> SeedAsync(TestDatabase database)
    {
        var start = TestDatabase.Start;
        var artifacts = new List<CatalogArtifact>
        {
            Artifact("sales", start),
            Artifact("sales", start.AddHours(1), key: KeyB),
            Artifact("hr", start.AddHours(2), source: "crm"),
            Artifact("@globals", start.AddHours(3), unitKind: ArtifactNames.GlobalsUnit),
        };
        foreach (var artifact in artifacts)
        {
            await database.Catalog.UpsertArtifactAsync(artifact, Ct);
            await database.Catalog.UpsertCopyAsync(Copy(artifact, "nas"), Ct);
        }

        await database.Catalog.UpsertCopyAsync(Copy(artifacts[0], "cloud", CopyState.Failed), Ct);
        await database.Catalog.UpsertCopyAsync(Copy(artifacts[1], "cloud", CopyState.Deleted), Ct);
        return artifacts;
    }

    [Fact]
    public async Task ArtifactsAreFilteredPagedAndOrderedNewestFirst()
    {
        await using var database = await TestDatabase.CreateAsync();
        var artifacts = await SeedAsync(database);
        var reader = database.Provider.GetRequiredService<ICatalogReader>();

        var all = await reader.QueryAsync(new ArtifactQuery(), Ct);
        var page = await reader.QueryAsync(new ArtifactQuery { Offset = 1, Limit = 2 }, Ct);
        var failedOnCloud = await reader.QueryAsync(new ArtifactQuery { TargetId = "cloud", CopyState = CopyState.Failed }, Ct);
        var byKey = await reader.QueryAsync(new ArtifactQuery { KeyId = KeyB }, Ct);
        var globals = await reader.QueryAsync(new ArtifactQuery { UnitKind = ArtifactNames.GlobalsUnit }, Ct);
        var window = await reader.QueryAsync(new ArtifactQuery { SourceId = "erp", Unit = "sales", FromUtc = TestDatabase.Start.AddMinutes(30), ToUtc = TestDatabase.Start.AddHours(5) }, Ct);

        Assert.Equal(4, all.TotalCount);
        Assert.Equal(artifacts.Select(a => a.ArtifactId).Reverse(), all.Items.Select(i => i.Artifact.ArtifactId));
        Assert.Equal(["cloud", "nas"], all.Items[^1].Copies.Select(c => c.TargetId));
        Assert.Equal(4, page.TotalCount);
        Assert.Equal([artifacts[2].ArtifactId, artifacts[1].ArtifactId], page.Items.Select(i => i.Artifact.ArtifactId));
        Assert.Equal([artifacts[0].ArtifactId], failedOnCloud.Items.Select(i => i.Artifact.ArtifactId));
        Assert.Equal([artifacts[1].ArtifactId], byKey.Items.Select(i => i.Artifact.ArtifactId));
        Assert.Equal([artifacts[3].ArtifactId], globals.Items.Select(i => i.Artifact.ArtifactId));
        Assert.Equal([artifacts[1].ArtifactId], window.Items.Select(i => i.Artifact.ArtifactId));
    }

    [Fact]
    public async Task CountsAndMarkingSupportTheOverviewKeysAndTargetDeletion()
    {
        await using var database = await TestDatabase.CreateAsync();
        await SeedAsync(database);
        var reader = database.Provider.GetRequiredService<ICatalogReader>();

        var byKey = await reader.CountArtifactsByKeyAsync(Ct);
        var perTarget = await reader.CountCopiesPerTargetAsync(Ct);
        var sources = await reader.SourceStatsAsync(Ct);
        var liveOnCloud = await reader.CountLiveCopiesOnTargetAsync("cloud", Ct);
        database.Time.Advance(TimeSpan.FromMinutes(5));
        var marked = await reader.MarkCopiesOfTargetAsync("cloud", "storage.target-deleted", Ct);
        var afterMark = await reader.QueryAsync(new ArtifactQuery { TargetId = "cloud", CopyState = CopyState.Missing }, Ct);

        Assert.Equal(3, byKey[KeyA]);
        Assert.Equal(1, byKey[KeyB]);
        Assert.Equal(new TargetCopyCounts("cloud", 0, 1, 0, 0, 0), perTarget[0]);
        Assert.Equal(new TargetCopyCounts("nas", 4, 0, 0, 0, 400), perTarget[1]);
        Assert.Equal(["crm", "erp"], sources.Select(s => s.SourceId));
        Assert.Equal(3, sources[1].Artifacts);
        Assert.Equal(3000, sources[1].CommittedPlaintextBytes);
        Assert.Equal(1, liveOnCloud);
        Assert.Equal(1, marked);
        var copy = Assert.Single(afterMark.Items).Copies.Single(c => c.TargetId == "cloud");
        Assert.Equal("storage.target-deleted", copy.ErrorCode);
        Assert.Equal(database.Time.GetUtcNow(), copy.StateChangedUtc);
    }

    [Fact]
    public async Task EscrowExportsAndConfirmationsAreRecordedPerKey()
    {
        await using var database = await TestDatabase.CreateAsync();
        var escrows = database.Provider.GetRequiredService<IKeyEscrowStore>();

        var exported = await escrows.RecordExportAsync(KeyA, "alice", Ct);
        database.Time.Advance(TimeSpan.FromMinutes(1));
        var confirmed = await escrows.RecordConfirmationAsync(KeyA, "bob", Ct);
        var list = await escrows.ListAsync(Ct);

        Assert.False(exported.Confirmed);
        Assert.Equal(1, exported.Version);
        Assert.True(confirmed.Confirmed);
        Assert.Equal(2, confirmed.Version);
        var status = Assert.Single(list);
        Assert.Equal(("alice", TestDatabase.Start), (status.ExportedBy, status.ExportedUtc!.Value));
        Assert.Equal(("bob", TestDatabase.Start.AddMinutes(1)), (status.ConfirmedBy, status.ConfirmedUtc!.Value));
        await Assert.ThrowsAsync<PersistenceValidationException>(() => escrows.RecordExportAsync(new string('a', 65), "alice", Ct));
    }

    [Fact]
    public async Task AuditRecordsCanBeFilteredByTarget()
    {
        await using var database = await TestDatabase.CreateAsync();
        var log = database.Provider.GetRequiredService<IAuditLog>();
        await log.AppendAsync(new AuditEntry { Action = "source.created", TargetType = "source", TargetId = "erp" }, Ct);
        await log.AppendAsync(new AuditEntry { Action = "source.created", TargetType = "source", TargetId = "crm" }, Ct);
        await log.AppendAsync(new AuditEntry { Action = "storage-target.created", TargetType = "storage-target", TargetId = "erp" }, Ct);

        var bySource = await log.QueryAsync(new AuditQuery { TargetType = "source", TargetId = "erp" }, Ct);
        var byType = await log.QueryAsync(new AuditQuery { TargetType = "source" }, Ct);

        Assert.Equal(1, bySource.TotalCount);
        Assert.Equal(2, byType.TotalCount);
    }
}
