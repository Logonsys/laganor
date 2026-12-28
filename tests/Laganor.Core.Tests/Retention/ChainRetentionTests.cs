using Laganor.Core.Catalog;
using Laganor.Core.Chains;
using Laganor.Core.Engines;
using Laganor.Core.Retention;
using Laganor.Core.Storage;
using Laganor.Core.Tests.Fakes;
using Xunit;

namespace Laganor.Core.Tests.Retention;

public sealed class ChainRetentionTests
{
    private static readonly DateTimeOffset _now = new(2026, 12, 2, 12, 0, 0, TimeSpan.Zero);
    private static readonly StorageRetentionPolicy _fourteenDays = new() { Days = 14, KeepLastPerUnit = 1 };

    private static CatalogEntry Entry(double daysAgo, BackupKind kind = BackupKind.Full, CatalogEntry? parent = null, CopyState state = CopyState.Committed, string? jobId = null, (long First, long Last)? log = null)
    {
        var started = _now.AddDays(-daysAgo);
        var id = ArtifactKeys.NewArtifactId(started);
        return new CatalogEntry(
            new CatalogArtifact
            {
                ArtifactId = id,
                SourceId = "erp",
                EngineId = FakeChain.EngineId,
                Unit = "Sales",
                BackupKind = ArtifactNames.KindName(kind),
                StartedUtc = started,
                ParentArtifactId = parent?.Artifact.ArtifactId,
                JobId = jobId,
                EngineMetadata = log is { } range ? $$"""{"{{FakeChain.FirstKey}}":"{{range.First}}","{{FakeChain.LastKey}}":"{{range.Last}}"}""" : "{}",
            },
            new CatalogCopy { ArtifactId = id, TargetId = "t", State = state });
    }

    private static IReadOnlyList<string> Ids(IEnumerable<CatalogEntry> entries) => [.. entries.Select(e => e.Artifact.ArtifactId)];

    [Fact]
    public void AnOldFullBackupStaysAsLongAsTheFreshLogsThatNeedIt()
    {
        var full = Entry(20);
        var oldLog = Entry(19, BackupKind.Log, full);
        var freshLog = Entry(1, BackupKind.Log, oldLog);
        CatalogEntry[] all = [Entry(0.5), full, oldLog, freshLog];

        var reasons = RetentionPlanner.Explain(all, _fourteenDays, _now, TimeZoneInfo.Utc);

        Assert.Empty(RetentionPlanner.SelectExpiredCopies(all, _fourteenDays, _now));
        var until = freshLog.Artifact.StartedUtc.AddDays(14);
        Assert.Equal([new RetentionReason(RetentionRule.Chain, until)], reasons[full.Artifact.ArtifactId]);
        Assert.Equal([new RetentionReason(RetentionRule.Chain, until)], reasons[oldLog.Artifact.ArtifactId]);
        Assert.Equal([freshLog, oldLog, full], RetentionPlanner.SelectExpiredCopies(all, _fourteenDays, until.AddMinutes(1)));
    }

    [Fact]
    public void ALogAfterANewerFullBelongsToThatFullAndNoLongerHoldsTheOldOne()
    {
        var chain = new FakeChain();
        var oldFull = Entry(20, log: (100, 110));
        var oldLog = Entry(19, BackupKind.Log, oldFull, log: (100, 200));
        var newFull = Entry(2, log: (290, 300));
        var spanning = Entry(1.9, BackupKind.Log, oldLog, log: (200, 310));
        var next = Entry(1.8, BackupKind.Log, spanning, log: (310, 320));
        CatalogEntry[] all = [oldFull, oldLog, newFull, spanning, next];

        var chains = BackupChains.Of(all, _ => chain);

        Assert.Equal([oldFull, oldFull, newFull, newFull, newFull], all.Select(e => all.Single(o => o.Artifact.ArtifactId == chains.BaseOf(e.Artifact.ArtifactId))));
        var expired = RetentionPlanner.SelectExpiredChains(all, _ => _fourteenDays, _now, TimeZoneInfo.Utc, chains);
        Assert.Equal([oldLog, oldFull], Assert.Single(expired));
        Assert.Equal(Ids([newFull, spanning, next]).Order(StringComparer.Ordinal), chains.NeedsOf(next.Artifact.ArtifactId).Order(StringComparer.Ordinal));
    }

    [Fact]
    public void ALogThatIsMissingOnTheTargetDoesNotCutTheChainInTwo()
    {
        var full = Entry(20);
        var missing = Entry(19, BackupKind.Log, full, CopyState.Failed);
        var fresh = Entry(1, BackupKind.Log, missing);
        CatalogEntry[] all = [Entry(0.5), full, missing, fresh];

        Assert.Empty(RetentionPlanner.SelectExpiredChains(all, _ => _fourteenDays, _now, TimeZoneInfo.Utc, BackupChains.Of(all)));
    }

    [Fact]
    public void EachBackupFollowsTheRuleOfItsJobButTheChainFollowsTheLongest()
    {
        var full = Entry(10, jobId: "nightly");
        var log = Entry(9, BackupKind.Log, full, jobId: "logs");
        var otherFull = Entry(8, jobId: "nightly");
        var shortRule = new StorageRetentionPolicy { Days = 3, KeepLastPerUnit = 0 };
        CatalogEntry[] all = [full, log, otherFull];

        var expired = RetentionPlanner.SelectExpiredChains(all, a => a.JobId == "logs" ? _fourteenDays : shortRule, _now, TimeZoneInfo.Utc);

        Assert.Equal([otherFull], Assert.Single(expired));
    }

    [Fact]
    public void KeepLastCountsChainsAndNotTheirBackups()
    {
        var older = Entry(60);
        var newer = Entry(50);
        var log = Entry(49, BackupKind.Log, newer);
        var last = Entry(48, BackupKind.Log, log);

        Assert.Equal([older], RetentionPlanner.SelectExpiredCopies([older, newer, log, last], _fourteenDays, _now));
        Assert.Empty(RetentionPlanner.SelectExpiredCopies([older, newer, log, last], new StorageRetentionPolicy { Days = 14, KeepLastPerUnit = 2 }, _now));
    }

    [Fact]
    public void DependentsAreFoundThroughTheWholeChain()
    {
        var full = Entry(5);
        var differential = Entry(4, BackupKind.Differential, full);
        var log = Entry(3, BackupKind.Log, full);
        var nextLog = Entry(2, BackupKind.Log, log);
        var chains = BackupChains.Of([full, differential, log, nextLog, Entry(1)]);

        Assert.Equal(3, chains.DependentsOf(full.Artifact.ArtifactId).Count);
        Assert.Equal([nextLog.Artifact.ArtifactId], chains.DependentsOf(log.Artifact.ArtifactId).Select(a => a.ArtifactId));
        Assert.Empty(chains.DependentsOf(differential.Artifact.ArtifactId));
    }

    public static TheoryData<int> Seeds => [.. Enumerable.Range(1, 40)];

    [Theory]
    [MemberData(nameof(Seeds))]
    public void WhatTheExplanationKeepsIsNeverDeletedAndEveryKeptBackupStaysRestorable(int seed)
    {
        var random = new Random(seed);
        var all = new List<CatalogEntry>();
        CatalogEntry? full = null;
        CatalogEntry? previous = null;
        for (var hour = 24 * 60; hour > 0; hour -= random.Next(3, 30))
        {
            var kind = full is null || random.Next(12) == 0 ? BackupKind.Full : random.Next(5) == 0 ? BackupKind.Differential : BackupKind.Log;
            var entry = Entry(hour / 24d, kind, kind switch { BackupKind.Full => null, BackupKind.Differential => full, _ => previous }, jobId: kind.ToString());
            if (random.Next(40) == 0)
            {
                entry = entry with { Artifact = entry.Artifact with { HeldUtc = _now } };
            }

            all.Add(entry);
            full = kind == BackupKind.Full ? entry : full;
            previous = kind == BackupKind.Differential ? previous : entry;
        }

        StorageRetentionPolicy[] policies =
        [
            new() { Days = random.Next(1, 40), KeepLastPerUnit = random.Next(0, 3) },
            StorageRetentionPolicy.Tiered(random.Next(1, 10), random.Next(0, 5), random.Next(0, 3), 0, random.Next(1, 4)),
            new() { Days = random.Next(1, 40), KeepLastPerUnit = random.Next(0, 3) },
        ];
        var mixed = random.Next(2) == 0;
        StorageRetentionPolicy PolicyOf(CatalogArtifact artifact) => policies[mixed ? (int)ArtifactNames.KindOf(artifact.BackupKind) % policies.Length : seed % policies.Length];

        var chains = BackupChains.Of(all);
        var kept = RetentionPlanner.Explain(all, PolicyOf, _now, TimeZoneInfo.Utc, chains).Keys.ToHashSet(StringComparer.Ordinal);
        var deleted = RetentionPlanner.SelectExpiredChains(all, PolicyOf, _now, TimeZoneInfo.Utc, chains).SelectMany(c => c).Select(e => e.Artifact.ArtifactId).ToList();

        Assert.NotEmpty(kept);
        Assert.Empty(kept.Intersect(deleted));
        Assert.Equal(all.Count, kept.Count + deleted.Count);
        Assert.All(kept, id => Assert.Subset(kept, chains.NeedsOf(id).ToHashSet(StringComparer.Ordinal)));
    }
}
