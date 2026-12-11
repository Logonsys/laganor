using Laganor.Core.Backup;
using Laganor.Core.History;
using Laganor.Persistence.Configuration;
using Laganor.Persistence.Storage;
using Microsoft.EntityFrameworkCore;

namespace Laganor.Persistence.History;

public enum RunOutcome
{
    Succeeded,
    CompletedWithErrors,
    Failed,
    Cancelled,
}

public sealed record RunHistoryEntry(long Id, RunOutcome Outcome, BackupRunReport Report);

public sealed record RunOfArtifact(long RunId, string? JobId, string? JobName, string Trigger, string? StartedBy, DateTimeOffset StartedUtc);

public sealed record RunKey(long Id, DateTimeOffset StartedUtc, IReadOnlyList<string> ArtifactIds);

public sealed record RunSample(
    long Id,
    string ServerId,
    string? JobId,
    DateTimeOffset StartedUtc,
    DateTimeOffset? FinishedUtc,
    RunOutcome Outcome,
    long UploadedBytes,
    IReadOnlyList<RunSampleDatabase> Databases);

public sealed record RunSampleDatabase(string Database, string BackupKind, string? ChainCode, string Status);

public sealed record RunHistoryQuery
{
    public string? ServerId { get; init; }

    public DateTimeOffset? FromUtc { get; init; }

    public DateTimeOffset? ToUtc { get; init; }

    public IReadOnlyCollection<RunOutcome>? Outcomes { get; init; }

    public RunTrigger? Trigger { get; init; }

    public string? JobId { get; init; }

    public int Offset { get; init; }

    public int Limit { get; init; } = Paging.DefaultLimit;
}

public interface IRunHistoryStore : IRunHistory
{
    Task<long> AppendEntryAsync(BackupRunReport report, CancellationToken cancellationToken = default);

    Task<RunHistoryEntry?> GetAsync(long id, CancellationToken cancellationToken = default);

    Task<Page<RunHistoryEntry>> QueryAsync(RunHistoryQuery query, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<RunKey>> ListKeysAsync(string serverId, CancellationToken cancellationToken = default);

    Task<RunOfArtifact?> FindByArtifactAsync(string artifactId, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<RunHistoryEntry>> GetManyAsync(IReadOnlyCollection<long> ids, CancellationToken cancellationToken = default);

    Task<int> PruneAsync(CancellationToken cancellationToken = default);

    Task<IReadOnlyList<RunSample>> SamplesAsync(string serverId, DateTimeOffset sinceUtc, int latestPerJob, CancellationToken cancellationToken = default);

    Task<int> PruneOlderThanAsync(DateTimeOffset cutoffUtc, CancellationToken cancellationToken = default);
}

public sealed class DatabaseRunHistory : IRunHistoryStore
{
    private readonly IDbContextFactory<LaganorDbContext> _contexts;
    private readonly DatabaseOptionsMonitor _options;
    private readonly TimeProvider _time;

    public DatabaseRunHistory(IDbContextFactory<LaganorDbContext> contexts, DatabaseOptionsMonitor options, TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(contexts);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(time);

        _contexts = contexts;
        _options = options;
        _time = time;
    }

    public static RunOutcome OutcomeOf(BackupRunReport report)
    {
        ArgumentNullException.ThrowIfNull(report);

        if (report.Cancelled)
        {
            return RunOutcome.Cancelled;
        }

        if (report.Failure is not null || report.NothingStored)
        {
            return RunOutcome.Failed;
        }

        return report.FailedCount > 0 || report.PartialCount > 0 ? RunOutcome.CompletedWithErrors : RunOutcome.Succeeded;
    }

    public Task AppendAsync(BackupRunReport report, CancellationToken cancellationToken = default)
        => AppendEntryAsync(report, cancellationToken);

    public Task<long> AppendEntryAsync(BackupRunReport report, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(report);
        return DbErrors.Guard(async () =>
        {
            var db = await _contexts.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
            await using (db.ConfigureAwait(false))
            {
                var entity = RunHistoryMapping.ToEntity(report, OutcomeOf(report));
                db.BackupRuns.Add(entity);
                await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
                return entity.Id;
            }
        });
    }

    public async Task<IReadOnlyList<BackupRunReport>> GetRecentAsync(int max = 200, CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(max, 1);
        var page = await QueryAsync(new RunHistoryQuery { Limit = Math.Min(max, Paging.MaxLimit) }, cancellationToken)
            .ConfigureAwait(false);
        return [.. page.Items.Select(e => e.Report)];
    }

    public Task<RunHistoryEntry?> GetAsync(long id, CancellationToken cancellationToken = default)
        => DbErrors.Guard(async () =>
        {
            var db = await _contexts.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
            await using (db.ConfigureAwait(false))
            {
                var row = await db.BackupRuns.AsNoTracking()
                    .Include(r => r.Databases)
                    .SingleOrDefaultAsync(r => r.Id == id, cancellationToken)
                    .ConfigureAwait(false);
                return row is null ? null : RunHistoryMapping.ToEntry(row);
            }
        });

    public Task<Page<RunHistoryEntry>> QueryAsync(RunHistoryQuery query, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        Paging.Validate(query.Offset, query.Limit);

        return DbErrors.Guard(async () =>
        {
            var db = await _contexts.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
            await using (db.ConfigureAwait(false))
            {
                var filtered = Filter(db.BackupRuns.AsNoTracking(), query);
                var total = await filtered.CountAsync(cancellationToken).ConfigureAwait(false);
                var rows = await filtered
                    .OrderByDescending(r => r.StartedUtc)
                    .ThenByDescending(r => r.Id)
                    .Skip(query.Offset)
                    .Take(query.Limit)
                    .Include(r => r.Databases)
                    .AsSplitQuery()
                    .ToListAsync(cancellationToken)
                    .ConfigureAwait(false);
                return new Page<RunHistoryEntry>([.. rows.Select(RunHistoryMapping.ToEntry)], query.Offset, query.Limit, total);
            }
        });
    }

    public Task<RunOfArtifact?> FindByArtifactAsync(string artifactId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(artifactId);
        return DbErrors.Guard(async () =>
        {
            var db = await _contexts.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
            await using (db.ConfigureAwait(false))
            {
                var runId = await db.BackupRunDatabases.AsNoTracking()
                    .Where(d => d.ArtifactId == artifactId)
                    .OrderByDescending(d => d.RunId)
                    .Select(d => (long?)d.RunId)
                    .FirstOrDefaultAsync(cancellationToken)
                    .ConfigureAwait(false);
                if (runId is null)
                {
                    return null;
                }

                var run = await db.BackupRuns.AsNoTracking()
                    .Where(r => r.Id == runId)
                    .Select(r => new { r.Id, r.JobId, r.JobName, r.Trigger, r.StartedBy, r.StartedUtc })
                    .SingleOrDefaultAsync(cancellationToken)
                    .ConfigureAwait(false);
                return run is null ? null : new RunOfArtifact(run.Id, run.JobId, run.JobName, run.Trigger, run.StartedBy, run.StartedUtc);
            }
        });
    }

    public Task<IReadOnlyList<RunKey>> ListKeysAsync(string serverId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(serverId);
        return DbErrors.Guard<IReadOnlyList<RunKey>>(async () =>
        {
            var db = await _contexts.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
            await using (db.ConfigureAwait(false))
            {
                var runs = await db.BackupRuns.AsNoTracking()
                    .Where(r => r.ServerId == serverId)
                    .Select(r => new { r.Id, r.StartedUtc })
                    .ToListAsync(cancellationToken)
                    .ConfigureAwait(false);
                var ids = runs.Select(r => r.Id).ToList();
                var artifacts = await db.BackupRunDatabases.AsNoTracking()
                    .Where(d => ids.Contains(d.RunId) && d.ArtifactId != null)
                    .Select(d => new { d.RunId, d.ArtifactId })
                    .ToListAsync(cancellationToken)
                    .ConfigureAwait(false);
                var byRun = artifacts.GroupBy(a => a.RunId).ToDictionary(g => g.Key, g => g.Select(a => a.ArtifactId!).ToList());
                return [.. runs.Select(r => new RunKey(r.Id, r.StartedUtc, byRun.TryGetValue(r.Id, out var list) ? list : []))];
            }
        });
    }

    public Task<IReadOnlyList<RunHistoryEntry>> GetManyAsync(IReadOnlyCollection<long> ids, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(ids);
        if (ids.Count == 0)
        {
            return Task.FromResult<IReadOnlyList<RunHistoryEntry>>([]);
        }

        var wanted = ids.Distinct().ToList();
        return DbErrors.Guard<IReadOnlyList<RunHistoryEntry>>(async () =>
        {
            var db = await _contexts.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
            await using (db.ConfigureAwait(false))
            {
                var rows = await db.BackupRuns.AsNoTracking()
                    .Where(r => wanted.Contains(r.Id))
                    .Include(r => r.Databases)
                    .AsSplitQuery()
                    .ToListAsync(cancellationToken)
                    .ConfigureAwait(false);
                return [.. rows.Select(RunHistoryMapping.ToEntry)];
            }
        });
    }

    public Task<IReadOnlyList<RunSample>> SamplesAsync(string serverId, DateTimeOffset sinceUtc, int latestPerJob, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(serverId);
        ArgumentOutOfRangeException.ThrowIfNegative(latestPerJob);
        var since = UtcMillisecondsConverter.Truncate(sinceUtc);
        return DbErrors.Guard<IReadOnlyList<RunSample>>(async () =>
        {
            var db = await _contexts.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
            await using (db.ConfigureAwait(false))
            {
                var recentIds = await db.BackupRuns.AsNoTracking()
                    .Where(r => r.ServerId == serverId && r.StartedUtc >= since)
                    .Select(r => r.Id)
                    .ToListAsync(cancellationToken)
                    .ConfigureAwait(false);
                var jobIds = await db.BackupRuns.AsNoTracking()
                    .Where(r => r.ServerId == serverId && r.JobId != null)
                    .Select(r => r.JobId!)
                    .Distinct()
                    .ToListAsync(cancellationToken)
                    .ConfigureAwait(false);
                var ids = new HashSet<long>(recentIds);
                foreach (var jobId in jobIds)
                {
                    var latest = await db.BackupRuns.AsNoTracking()
                        .Where(r => r.ServerId == serverId && r.JobId == jobId)
                        .OrderByDescending(r => r.StartedUtc)
                        .ThenByDescending(r => r.Id)
                        .Take(latestPerJob)
                        .Select(r => r.Id)
                        .ToListAsync(cancellationToken)
                        .ConfigureAwait(false);
                    ids.UnionWith(latest);
                }

                var wanted = ids.ToList();
                var rows = await db.BackupRuns.AsNoTracking()
                    .Where(r => wanted.Contains(r.Id))
                    .Include(r => r.Databases)
                    .AsSplitQuery()
                    .ToListAsync(cancellationToken)
                    .ConfigureAwait(false);
                return
                [
                    .. rows
                        .OrderByDescending(r => r.StartedUtc)
                        .ThenByDescending(r => r.Id)
                        .Select(r => new RunSample(
                            r.Id,
                            r.ServerId,
                            r.JobId,
                            r.StartedUtc,
                            r.FinishedUtc,
                            RunHistoryMapping.Parse<RunOutcome>(r.Outcome),
                            r.Databases.Sum(RunHistoryMapping.UploadedBytes),
                            [.. r.Databases.OrderBy(d => d.Ordinal).Select(d => new RunSampleDatabase(d.DatabaseName, d.BackupKind, d.ChainCode, d.Status))])),
                ];
            }
        });
    }

    public Task<int> PruneAsync(CancellationToken cancellationToken = default)
    {
        var days = _options.CurrentValue.History.RetentionDays;
        return PruneOlderThanAsync(_time.GetUtcNow().AddDays(-days), cancellationToken);
    }

    public Task<int> PruneOlderThanAsync(DateTimeOffset cutoffUtc, CancellationToken cancellationToken = default)
        => DbErrors.Guard(async () =>
        {
            var db = await _contexts.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
            await using (db.ConfigureAwait(false))
            {
                return await db.BackupRuns
                    .Where(r => r.StartedUtc < cutoffUtc)
                    .ExecuteDeleteAsync(cancellationToken)
                    .ConfigureAwait(false);
            }
        });

    private static IQueryable<BackupRunEntity> Filter(IQueryable<BackupRunEntity> runs, RunHistoryQuery query)
    {
        if (query.ServerId is { } serverId)
        {
            runs = runs.Where(r => r.ServerId == serverId);
        }

        if (query.FromUtc is { } from)
        {
            runs = runs.Where(r => r.StartedUtc >= from);
        }

        if (query.ToUtc is { } to)
        {
            runs = runs.Where(r => r.StartedUtc < to);
        }

        if (query.Outcomes is { Count: > 0 } outcomes)
        {
            var names = outcomes.Select(RunHistoryMapping.Name).ToList();
            runs = runs.Where(r => names.Contains(r.Outcome));
        }

        if (query.JobId is { } jobId)
        {
            runs = runs.Where(r => r.JobId == jobId);
        }

        if (query.Trigger is { } trigger)
        {
            var name = RunHistoryMapping.Name(trigger);
            runs = runs.Where(r => r.Trigger == name);
        }

        return runs;
    }
}
