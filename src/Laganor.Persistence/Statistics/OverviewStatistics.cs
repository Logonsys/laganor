using Laganor.Core.Backup;
using Laganor.Core.Catalog;
using Laganor.Core.Engines;
using Laganor.Persistence.Catalog;
using Laganor.Persistence.History;
using Laganor.Persistence.Restores;
using Laganor.Persistence.Storage;
using Microsoft.EntityFrameworkCore;

namespace Laganor.Persistence.Statistics;

public sealed record RunDay(DateOnly Day, int Runs, int Failed);

public sealed record KindDuration(string Kind, int Runs, double AverageSeconds);

public sealed record FailureCause(string Phase, int Count);

public sealed record SourceRunRate(string SourceId, int Runs, int Succeeded);

public sealed record TargetActivity(string TargetId, long AddedBytes, long RemovedBytes, int LockedCopies, DateTimeOffset? LockedUntilUtc);

public sealed record MeasuredRestore(string SourceId, string SourceName, string DatabaseName, double Seconds, long? DatabaseBytes, DateTimeOffset FinishedUtc);

public sealed record SourceRestoreReadiness(
    string SourceId,
    DateTimeOffset? LastRestoreUtc,
    string? LastOutcome,
    bool LastWasDrill,
    double? LastSeconds,
    MeasuredRestore? Longest);

public sealed record OverviewStatisticsResult
{
    public required DateTimeOffset GeneratedUtc { get; init; }

    public required IReadOnlyList<RunDay> Days { get; init; }

    public required int Runs { get; init; }

    public required int SucceededRuns { get; init; }

    public required IReadOnlyList<SourceRunRate> Sources { get; init; }

    public required IReadOnlyList<KindDuration> Durations { get; init; }

    public required IReadOnlyList<FailureCause> Failures { get; init; }

    public required long BackedUpBytes { get; init; }

    public required long BackupMilliseconds { get; init; }

    public required long ProtectedBytes { get; init; }

    public required int ProtectedUnits { get; init; }

    public required long? GrowthBytesPerDay { get; init; }

    public required int GrowthUnits { get; init; }

    public required long StoredBytes { get; init; }

    public required int Artifacts { get; init; }

    public required int EncryptedArtifacts { get; init; }

    public required int Drills { get; init; }

    public required int SucceededDrills { get; init; }

    public required DateTimeOffset? LastDrillUtc { get; init; }

    public required MeasuredRestore? LongestRestore { get; init; }

    public required IReadOnlyList<SourceRestoreReadiness> Readiness { get; init; }

    public required IReadOnlyList<TargetActivity> Targets { get; init; }
}

public static class OverviewWindows
{
    public const int ChartDays = 14;
    public const int RecentDays = 7;
    public const int DrillDays = 30;
    public const int GrowthDays = 30;
    public const string BeforeAnyUnit = "before-any-unit";
}

public interface IOverviewStatistics
{
    Task<OverviewStatisticsResult> ReadAsync(CancellationToken cancellationToken = default);
}

public sealed class OverviewStatistics : IOverviewStatistics
{
    private readonly IDbContextFactory<LaganorDbContext> _contexts;
    private readonly TimeProvider _time;

    public OverviewStatistics(IDbContextFactory<LaganorDbContext> contexts, TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(contexts);
        ArgumentNullException.ThrowIfNull(time);
        _contexts = contexts;
        _time = time;
    }

    public Task<OverviewStatisticsResult> ReadAsync(CancellationToken cancellationToken = default)
    {
        var now = _time.GetUtcNow();
        var today = DateOnly.FromDateTime(now.UtcDateTime);
        var chartStart = new DateTimeOffset(today.AddDays(1 - OverviewWindows.ChartDays).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
        var recentStart = now.AddDays(-OverviewWindows.RecentDays);
        var drillStart = now.AddDays(-OverviewWindows.DrillDays);
        var growthStart = now.AddDays(-OverviewWindows.GrowthDays);
        var committed = CatalogMapping.Name(CopyState.Committed);
        var deleted = CatalogMapping.Name(CopyState.Deleted);
        var succeeded = RunHistoryMapping.Name(RunOutcome.Succeeded);
        var failed = RunHistoryMapping.Name(RunOutcome.Failed);
        var withErrors = RunHistoryMapping.Name(RunOutcome.CompletedWithErrors);
        var unitSucceeded = RunHistoryMapping.Name(BackupStatus.Success);
        var full = RunHistoryMapping.Name(BackupKind.Full);

        return DbErrors.Guard(async () =>
        {
            var db = await _contexts.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
            await using (db.ConfigureAwait(false))
            {
                var runs = await db.BackupRuns.AsNoTracking()
                    .Where(r => r.StartedUtc >= chartStart && r.FinishedUtc != null)
                    .Select(r => new { r.ServerId, r.Outcome, r.StartedUtc, r.FinishedUtc, r.JobKind, r.FailedCount })
                    .ToListAsync(cancellationToken)
                    .ConfigureAwait(false);

                var days = Enumerable.Range(0, OverviewWindows.ChartDays)
                    .Select(i => today.AddDays(i + 1 - OverviewWindows.ChartDays))
                    .Select(day =>
                    {
                        var ofDay = runs.Where(r => DateOnly.FromDateTime(r.StartedUtc.UtcDateTime) == day).ToList();
                        return new RunDay(day, ofDay.Count, ofDay.Count(r => r.Outcome == failed || r.Outcome == withErrors));
                    })
                    .ToList();

                var recent = runs.Where(r => r.StartedUtc >= recentStart).ToList();
                var sources = recent.GroupBy(r => r.ServerId, StringComparer.Ordinal)
                    .OrderBy(g => g.Key, StringComparer.Ordinal)
                    .Select(g => new SourceRunRate(g.Key, g.Count(), g.Count(r => r.Outcome == succeeded)))
                    .ToList();
                var durations = recent.Where(r => r.Outcome == succeeded && r.JobKind != null)
                    .GroupBy(r => r.JobKind!, StringComparer.Ordinal)
                    .OrderBy(g => g.Key, StringComparer.Ordinal)
                    .Select(g => new KindDuration(g.Key, g.Count(), g.Average(r => (r.FinishedUtc!.Value - r.StartedUtc).TotalSeconds)))
                    .ToList();

                var units = await db.BackupRunDatabases.AsNoTracking()
                    .Where(d => db.BackupRuns.Any(r => r.Id == d.RunId && r.StartedUtc >= recentStart && r.FinishedUtc != null))
                    .Select(d => new { d.Status, d.FailedPhase, d.SizeBytes, d.DurationMs })
                    .ToListAsync(cancellationToken)
                    .ConfigureAwait(false);
                var failures = units.Where(u => u.Status != unitSucceeded)
                    .GroupBy(u => u.FailedPhase ?? "", StringComparer.Ordinal)
                    .OrderByDescending(g => g.Count())
                    .ThenBy(g => g.Key, StringComparer.Ordinal)
                    .Select(g => new FailureCause(g.Key, g.Count()))
                    .ToList();
                var withoutUnit = recent.Count(r => r.Outcome == failed && r.FailedCount == 0);
                if (withoutUnit > 0)
                {
                    failures.Add(new FailureCause(OverviewWindows.BeforeAnyUnit, withoutUnit));
                }

                var measured = units.Where(u => u.Status == unitSucceeded && u.DurationMs > 0).ToList();

                var artifacts = await db.CatalogArtifacts.AsNoTracking()
                    .Where(a => a.Copies.Any(c => c.State == committed))
                    .Select(a => new { a.SourceId, a.Unit, a.BackupKind, a.StartedUtc, a.PlaintextSize, a.Encrypted })
                    .ToListAsync(cancellationToken)
                    .ConfigureAwait(false);
                var fulls = artifacts.Where(a => a.BackupKind == full)
                    .GroupBy(a => (a.SourceId, a.Unit))
                    .Select(g => g.OrderBy(a => a.StartedUtc).ToList())
                    .ToList();
                long growth = 0;
                var growthUnits = 0;
                foreach (var series in fulls)
                {
                    var window = series.Where(a => a.StartedUtc >= growthStart).ToList();
                    if (window.Count < 2)
                    {
                        continue;
                    }

                    var span = (window[^1].StartedUtc - window[0].StartedUtc).TotalDays;
                    if (span < 1)
                    {
                        continue;
                    }

                    growth += (long)((window[^1].PlaintextSize - window[0].PlaintextSize) / span);
                    growthUnits++;
                }

                var copies = await db.CatalogCopies.AsNoTracking()
                    .Where(c => c.State == committed || (c.State == deleted && c.StateChangedUtc >= recentStart))
                    .Select(c => new { c.TargetId, c.State, c.CiphertextSize, c.CommittedUtc, c.RetainUntilUtc })
                    .ToListAsync(cancellationToken)
                    .ConfigureAwait(false);
                var targets = copies.GroupBy(c => c.TargetId, StringComparer.Ordinal)
                    .OrderBy(g => g.Key, StringComparer.Ordinal)
                    .Select(g =>
                    {
                        var locked = g.Where(c => c.State == committed && c.RetainUntilUtc > now).ToList();
                        return new TargetActivity(
                            g.Key,
                            g.Where(c => c.State == committed && c.CommittedUtc >= recentStart).Sum(c => c.CiphertextSize),
                            g.Where(c => c.State == deleted).Sum(c => c.CiphertextSize),
                            locked.Count,
                            locked.Count == 0 ? null : locked.Max(c => c.RetainUntilUtc));
                    })
                    .ToList();

                var restores = await db.RestoreRuns.AsNoTracking()
                    .Where(r => r.FinishedUtc != null)
                    .OrderByDescending(r => r.Id)
                    .Take(2000)
                    .Select(r => new { r.SourceId, r.SourceName, r.DatabaseName, r.Drill, r.Outcome, r.StartedUtc, r.FinishedUtc, r.DatabaseBytes })
                    .ToListAsync(cancellationToken)
                    .ConfigureAwait(false);
                var good = restores.Where(r => r.Outcome == RestoreRunOutcomes.Succeeded)
                    .Select(r => new MeasuredRestore(r.SourceId, r.SourceName, r.DatabaseName, (r.FinishedUtc!.Value - r.StartedUtc).TotalSeconds, r.DatabaseBytes, r.FinishedUtc.Value))
                    .ToList();
                var drills = restores.Where(r => r.Drill && r.FinishedUtc >= drillStart).ToList();
                var readiness = restores.GroupBy(r => r.SourceId, StringComparer.Ordinal)
                    .OrderBy(g => g.Key, StringComparer.Ordinal)
                    .Select(g =>
                    {
                        var last = g.First();
                        return new SourceRestoreReadiness(
                            g.Key,
                            last.FinishedUtc,
                            last.Outcome,
                            last.Drill,
                            last.Outcome == RestoreRunOutcomes.Succeeded ? (last.FinishedUtc!.Value - last.StartedUtc).TotalSeconds : null,
                            good.Where(m => m.SourceId == g.Key).MaxBy(m => m.Seconds));
                    })
                    .ToList();

                return new OverviewStatisticsResult
                {
                    GeneratedUtc = now,
                    Days = days,
                    Runs = recent.Count,
                    SucceededRuns = recent.Count(r => r.Outcome == succeeded),
                    Sources = sources,
                    Durations = durations,
                    Failures = failures,
                    BackedUpBytes = measured.Sum(u => u.SizeBytes),
                    BackupMilliseconds = measured.Sum(u => u.DurationMs),
                    ProtectedBytes = fulls.Sum(series => series[^1].PlaintextSize),
                    ProtectedUnits = fulls.Count,
                    GrowthBytesPerDay = growthUnits == 0 ? null : growth,
                    GrowthUnits = growthUnits,
                    StoredBytes = copies.Where(c => c.State == committed).Sum(c => c.CiphertextSize),
                    Artifacts = artifacts.Count,
                    EncryptedArtifacts = artifacts.Count(a => a.Encrypted),
                    Drills = drills.Count,
                    SucceededDrills = drills.Count(r => r.Outcome == RestoreRunOutcomes.Succeeded),
                    LastDrillUtc = restores.FirstOrDefault(r => r.Drill)?.FinishedUtc,
                    LongestRestore = good.MaxBy(m => m.Seconds),
                    Readiness = readiness,
                    Targets = targets,
                };
            }
        });
    }
}
