using Laganor.Core.Backup;
using Laganor.Core.Catalog;
using Laganor.Core.Preflight;
using Laganor.Persistence.Catalog;
using Laganor.Persistence.History;
using Laganor.Persistence.Profiles;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Laganor.Persistence.Tests;

public sealed class BackupConsoleStoreTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static CatalogArtifact Artifact(string unit, DateTimeOffset started) => new()
    {
        ArtifactId = ArtifactKeys.NewArtifactId(started),
        SourceId = "erp",
        EngineId = "postgresql",
        Unit = unit,
        StartedUtc = started,
        FinishedUtc = started.AddMinutes(1),
        PlaintextSize = 10,
        PlaintextSha256 = new string('A', 64),
        ProductVersion = "0.1.0",
    };

    private static CatalogCopy Copy(CatalogArtifact artifact, string target, CopyState state) => new()
    {
        ArtifactId = artifact.ArtifactId,
        TargetId = target,
        State = state,
        ManifestKey = $"erp/{artifact.Unit}/{artifact.ArtifactId}/manifest.json",
        CreatedUtc = artifact.FinishedUtc,
        StateChangedUtc = artifact.FinishedUtc,
    };

    [Theory]
    [InlineData(BackupStatus.Partial, BackupStatus.Success, RunOutcome.CompletedWithErrors)]
    [InlineData(BackupStatus.Partial, BackupStatus.Partial, RunOutcome.CompletedWithErrors)]
    [InlineData(BackupStatus.Failed, BackupStatus.Partial, RunOutcome.CompletedWithErrors)]
    [InlineData(BackupStatus.Failed, BackupStatus.Failed, RunOutcome.Failed)]
    public void APartlyStoredDatabaseMakesTheRunCompleteWithErrorsAndOnlyNothingStoredFailsIt(BackupStatus first, BackupStatus second, RunOutcome expected)
    {
        var report = new BackupRunReport(TestDatabase.Start, [Samples.Success("a") with { Status = first }, Samples.Success("b") with { Status = second }]);

        Assert.Equal(expected, DatabaseRunHistory.OutcomeOf(report));
    }

    [Fact]
    public void AnEmptySelectionIsAFailedRun()
    {
        var report = new BackupRunReport(TestDatabase.Start, []) { Failure = BackupRunFailure.NothingSelected };

        Assert.Equal(RunOutcome.Failed, DatabaseRunHistory.OutcomeOf(report));
    }

    [Fact]
    public async Task WhoStartedARunAndTheRetentionErrorRoundTrip()
    {
        await using var database = await TestDatabase.CreateAsync();
        var report = Samples.Run("erp", TestDatabase.Start, RunTrigger.Manual, Samples.Success("Sales") with { Status = BackupStatus.Partial }) with
        {
            StartedBy = "operator-1",
            RetentionErrorCode = BackupErrorCodes.RetentionFailed,
        };

        var id = await database.History.AppendEntryAsync(report, Ct);
        var entry = (await database.History.GetAsync(id, Ct))!;

        Assert.Equal("operator-1", entry.Report.StartedBy);
        Assert.Equal(BackupErrorCodes.RetentionFailed, entry.Report.RetentionErrorCode);
        Assert.Equal(BackupStatus.Partial, Assert.Single(entry.Report.Results).Status);
        Assert.Equal(RunOutcome.CompletedWithErrors, entry.Outcome);
        Assert.Equal(1, database.Scalar($"SELECT COUNT(*) FROM backup_run_databases WHERE run_id = {id} AND status = 'partial'"));
    }

    [Fact]
    public async Task RunKeysListTheRunsOfOneSourceWithTheArtifactsTheyWrote()
    {
        await using var database = await TestDatabase.CreateAsync();
        var first = await database.History.AppendEntryAsync(Samples.Run("erp", TestDatabase.Start, RunTrigger.Manual, Samples.Success("Sales") with { ArtifactId = "a1" }, Samples.Failure("Stock")), Ct);
        var second = await database.History.AppendEntryAsync(Samples.Run("erp", TestDatabase.Start.AddHours(1)), Ct);
        await database.History.AppendEntryAsync(Samples.Run("crm", TestDatabase.Start), Ct);

        var keys = await database.History.ListKeysAsync("erp", Ct);
        var many = await database.History.GetManyAsync([first, second, 99999], Ct);

        Assert.Equal([first, second], keys.Select(k => k.Id).Order());
        Assert.Equal(["a1"], keys.Single(k => k.Id == first).ArtifactIds);
        Assert.Empty(keys.Single(k => k.Id == second).ArtifactIds);
        Assert.Equal([first, second], many.Select(e => e.Id).Order());
        Assert.Equal(2, many.Single(e => e.Id == first).Report.Results.Count);
        Assert.Empty(await database.History.GetManyAsync([], Ct));
    }

    [Fact]
    public async Task ArtifactKeysTellWhetherACopyWasEverStored()
    {
        await using var database = await TestDatabase.CreateAsync();
        var reader = database.Provider.GetRequiredService<ICatalogReader>();
        var stored = Artifact("Sales", TestDatabase.Start);
        var deleted = Artifact("Hr", TestDatabase.Start.AddMinutes(1));
        var neverStored = Artifact("Stock", TestDatabase.Start.AddMinutes(2));
        foreach (var (artifact, state) in new[] { (stored, CopyState.Committed), (deleted, CopyState.Deleted), (neverStored, CopyState.Failed) })
        {
            await database.Catalog.UpsertArtifactAsync(artifact, Ct);
            await database.Catalog.UpsertCopyAsync(Copy(artifact, "nas", state), Ct);
        }

        var keys = await reader.ListArtifactKeysAsync("erp", Ct);
        var many = await reader.GetManyAsync([stored.ArtifactId, neverStored.ArtifactId, "unknown"], Ct);

        Assert.True(keys.Single(k => k.ArtifactId == stored.ArtifactId).EverStored);
        Assert.True(keys.Single(k => k.ArtifactId == deleted.ArtifactId).EverStored);
        Assert.False(keys.Single(k => k.ArtifactId == neverStored.ArtifactId).EverStored);
        Assert.Empty(await reader.ListArtifactKeysAsync("crm", Ct));
        Assert.Equal(2, many.Count);
        Assert.Equal(CopyState.Failed, Assert.Single(many.Single(a => a.Artifact.ArtifactId == neverStored.ArtifactId).Copies).State);
    }

    [Fact]
    public async Task TheLastCheckRunOfASourceIsKeptReplacedAndRemovedWithTheSource()
    {
        await using var database = await TestDatabase.CreateAsync();
        var store = database.Provider.GetRequiredService<ISourceCheckRunStore>();
        var profile = await Samples.SaveProfileAsync(database, "erp");
        PreflightCheck[] first =
        [
            new(PreflightCheckKinds.Connection, CheckStatus.Ok, PreflightFindings.Connected, new Dictionary<string, string> { ["product"] = "PostgreSQL 19" }),
            new(PreflightCheckKinds.DiskSpace, CheckStatus.Warning, PreflightFindings.DiskSpaceLowForRetention),
            new(PreflightCheckKinds.Staging, CheckStatus.Error, PreflightFindings.StagingNotWritable, null, "access denied"),
        ];

        Assert.Null(await store.GetAsync("erp", Ct));
        var saved = await store.SaveAsync("erp", TestDatabase.Start, "admin", first, Ct);
        var read = (await store.GetAsync("erp", Ct))!;
        var replaced = await store.SaveAsync("erp", TestDatabase.Start.AddHours(1), "operator", [first[0]], Ct);

        Assert.Equal(1, saved.Version);
        Assert.Equal(first.Select(c => (c.Kind, c.Status, c.Finding, c.Detail)), read.Checks.Select(c => (c.Kind, c.Status, c.Finding, c.Detail)));
        Assert.Equal("PostgreSQL 19", read.Checks[0].Arguments!["product"]);
        Assert.Equal(1, read.Errors);
        Assert.Equal(1, read.Warnings);
        Assert.Equal("admin", read.StartedBy);
        Assert.Equal(2, replaced.Version);
        Assert.Equal(0, (await store.GetAsync("erp", Ct))!.Errors);
        Assert.Equal(1, database.Scalar("SELECT COUNT(*) FROM source_check_runs"));

        await database.Profiles.DeleteAsync("erp", profile.Version, Ct);

        Assert.Equal(0, database.Scalar("SELECT COUNT(*) FROM source_check_runs"));
    }
}
