using Laganor.Core.Catalog;
using Laganor.Core.Configuration;
using Laganor.Core.Engines;
using Laganor.Core.Jobs;
using Laganor.Core.Retention;
using Laganor.Core.Storage;
using Laganor.Persistence.Jobs;
using Laganor.Server.Api;
using Laganor.Storage.Contract;
using Xunit;

namespace Laganor.Server.Tests;

public sealed class RetentionStandingTests
{
    private static readonly DateTimeOffset _now = new(2026, 12, 2, 12, 0, 0, TimeSpan.Zero);

    private static CatalogEntry Entry(double daysAgo, string jobId, string kind = ArtifactNames.FullBackup, CatalogEntry? parent = null, string unit = "Sales")
    {
        var started = _now.AddDays(-daysAgo);
        var id = ArtifactKeys.NewArtifactId(started);
        return new CatalogEntry(
            new CatalogArtifact { ArtifactId = id, SourceId = "erp", EngineId = "e", Unit = unit, BackupKind = kind, StartedUtc = started, JobId = jobId, ParentArtifactId = parent?.Artifact.ArtifactId },
            new CatalogCopy { ArtifactId = id, TargetId = "nas", State = CopyState.Committed });
    }

    [Fact]
    public void TheConsoleShowsTheRuleOfTheJobAndTheChainThatDeletionFollows()
    {
        var target = InMemoryStorageProvider.Target("nas");
        target.Retention = new StorageRetentionPolicy { Days = 3, KeepLastPerUnit = 0 };
        var logs = new BackupJob { Id = "logs", Targets = [new JobTarget { TargetId = "nas", Retention = new StorageRetentionPolicy { Days = 14, KeepLastPerUnit = 0 } }] };
        var source = new ServerProfile { Id = "erp", Jobs = [new BackupJob { Id = "nightly" }, logs] };
        var full = Entry(10, "nightly");
        var log = Entry(9, "logs", ArtifactNames.LogBackup, full);
        var alone = Entry(8, "nightly");
        var otherCase = Entry(1, "nightly", unit: "SALES");
        CatalogEntry[] all = [full, log, alone, otherCase];

        var standings = new RetentionStandings(all, [target], new DatabaseEngineRegistry([]), source, StorageRetentionPolicy.From(new RetentionOptions()), TimeZoneInfo.Utc, _now);

        RetentionStandingDto Of(CatalogEntry entry) => standings.Standing(entry.Artifact, entry.Copy);
        var until = log.Artifact.StartedUtc.AddDays(14);
        Assert.Equal((RetentionRule.Chain, until), (Assert.Single(Of(full).Rules).Rule, Of(full).ExpiresUtc!.Value));
        Assert.Equal((RetentionRule.Days, until), (Assert.Single(Of(log).Rules).Rule, Of(log).ExpiresUtc!.Value));
        Assert.True(Of(alone).Expired);
        Assert.True(Of(alone).Newest);
        Assert.True(Of(otherCase).Newest);
        var deleted = RetentionPlanner.SelectExpiredChains(all, RetentionPolicies.For(source, "nas", target.Retention), _now, TimeZoneInfo.Utc).SelectMany(c => c);
        Assert.Equal(all.Where(e => Of(e).Expired), deleted);
    }

    [Fact]
    public void ABackupThatOnlyLogsOnAnotherTargetNeedIsShownAsKeptForThem()
    {
        var nas = InMemoryStorageProvider.Target("nas");
        nas.Retention = new StorageRetentionPolicy { Days = 3, KeepLastPerUnit = 0 };
        var offsite = InMemoryStorageProvider.Target("offsite");
        offsite.Retention = new StorageRetentionPolicy { Days = 14, KeepLastPerUnit = 0 };
        var full = Entry(10, "nightly");
        var log = Entry(9, "logs", ArtifactNames.LogBackup, full);
        var late = Entry(8, "logs", ArtifactNames.LogBackup, log);
        var newer = Entry(1, "nightly");
        CatalogEntry On(CatalogEntry entry, string target) => entry with { Copy = entry.Copy with { TargetId = target } };
        RetentionStandings Standings(params CatalogEntry[] entries)
            => new(entries, [nas, offsite], new DatabaseEngineRegistry([]), null, StorageRetentionPolicy.From(new RetentionOptions()), TimeZoneInfo.Utc, _now);

        var alone = Standings(full, On(log, "offsite"), On(late, "offsite"), newer);
        var standing = alone.Standing(full.Artifact, full.Copy);
        Assert.False(standing.Expired);
        Assert.Equal(new RetentionReasonDto(RetentionRule.Chain, late.Artifact.StartedUtc.AddDays(14)), Assert.Single(standing.Rules));
        Assert.Equal(late.Artifact.StartedUtc.AddDays(14), standing.ExpiresUtc);

        var both = Standings(full, On(full, "offsite"), On(log, "offsite"), newer);
        Assert.True(both.Standing(full.Artifact, full.Copy).Expired);
        Assert.False(both.Standing(full.Artifact, On(full, "offsite").Copy).Expired);

        offsite.Enabled = false;
        var untouched = Standings(full, On(log, "offsite"), newer).Standing(full.Artifact, full.Copy);
        Assert.Equal(new RetentionReasonDto(RetentionRule.Chain, null), Assert.Single(untouched.Rules));
        Assert.Null(untouched.ExpiresUtc);
    }

    [Fact]
    public void AJobMayChooseTwoDatabasesThatDifferOnlyInLetterCaseButNotTheSameOneTwice()
    {
        BackupJob Job(params string[] databases) => new() { Id = "nightly", Name = "Nightly", Scope = new JobScope { Mode = JobScopeMode.Chosen, Databases = [.. databases] } };

        Assert.DoesNotContain(BackupJobValidator.Validate(Job("Orders", "orders")), e => e.Field == "scope.databases");
        Assert.Contains(BackupJobValidator.Validate(Job("orders", "orders")), e => e.Field == "scope.databases");
    }
}
