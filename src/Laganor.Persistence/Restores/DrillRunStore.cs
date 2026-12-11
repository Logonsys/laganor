using System.Text.Json;
using Laganor.Persistence.Storage;
using Microsoft.EntityFrameworkCore;

namespace Laganor.Persistence.Restores;

public sealed record DrillRunItem
{
    public required string Database { get; init; }

    public string? DrillDatabase { get; init; }

    public long? RestoreRunId { get; init; }

    public string Outcome { get; init; } = "not-reached";

    public string? ErrorCode { get; init; }

    public IReadOnlyList<string> Acknowledged { get; init; } = [];
}

public sealed record DrillRunSettings
{
    public required string TargetSourceId { get; init; }

    public required string TargetSourceName { get; init; }

    public required string Selection { get; init; }

    public bool Check { get; init; }

    public int MaxHours { get; init; }
}

public sealed record DrillRunRecord
{
    public long Id { get; init; }

    public string? OperationId { get; init; }

    public required string SourceId { get; init; }

    public required string SourceName { get; init; }

    public required string Trigger { get; init; }

    public required string StartedBy { get; init; }

    public DateTimeOffset StartedUtc { get; init; }

    public DateTimeOffset? FinishedUtc { get; init; }

    public string Outcome { get; init; } = "running";

    public string? ErrorCode { get; init; }

    public required DrillRunSettings Settings { get; init; }

    public IReadOnlyList<DrillRunItem> Items { get; init; } = [];
}

public static class DrillTriggers
{
    public const string Schedule = "schedule";
    public const string Manual = "manual";
}

public interface IDrillRunStore
{
    Task<DrillRunRecord> StartAsync(DrillRunRecord record, CancellationToken cancellationToken = default);

    Task SaveItemsAsync(long id, IReadOnlyList<DrillRunItem> items, CancellationToken cancellationToken = default);

    Task<DrillRunRecord?> FinishAsync(long id, string outcome, string? errorCode, IReadOnlyList<DrillRunItem> items, DateTimeOffset finishedUtc, CancellationToken cancellationToken = default);

    Task<DrillRunRecord?> GetAsync(long id, CancellationToken cancellationToken = default);

    Task<Page<DrillRunRecord>> ListForSourceAsync(string sourceId, int offset, int limit, CancellationToken cancellationToken = default);

    Task<int> MarkInterruptedAsync(string errorCode, DateTimeOffset finishedUtc, CancellationToken cancellationToken = default);
}

public sealed class DrillRunStore : IDrillRunStore
{
    public const int MaxItems = 1000;

    private static readonly JsonSerializerOptions _json = new(JsonSerializerDefaults.Web);

    private readonly IDbContextFactory<LaganorDbContext> _contexts;

    public DrillRunStore(IDbContextFactory<LaganorDbContext> contexts)
    {
        ArgumentNullException.ThrowIfNull(contexts);
        _contexts = contexts;
    }

    public Task<DrillRunRecord> StartAsync(DrillRunRecord record, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(record);
        return DbErrors.Guard(async () =>
        {
            var db = await _contexts.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
            await using (db.ConfigureAwait(false))
            {
                var entity = new DrillRunEntity
                {
                    OperationId = record.OperationId,
                    SourceId = record.SourceId,
                    SourceName = record.SourceName,
                    Trigger = record.Trigger,
                    StartedBy = record.StartedBy,
                    StartedUtc = record.StartedUtc,
                    Outcome = record.Outcome,
                    Settings = JsonSerializer.Serialize(record.Settings, _json),
                    Items = Serialize(record.Items),
                    Version = 1,
                };
                db.DrillRuns.Add(entity);
                await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
                return ToRecord(entity);
            }
        });
    }

    public Task SaveItemsAsync(long id, IReadOnlyList<DrillRunItem> items, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(items);
        return DbErrors.Guard(async () =>
        {
            var db = await _contexts.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
            await using (db.ConfigureAwait(false))
            {
                var entity = await db.DrillRuns.FirstOrDefaultAsync(r => r.Id == id, cancellationToken).ConfigureAwait(false);
                if (entity is not null)
                {
                    entity.Items = Serialize(items);
                    entity.Version++;
                    await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
                }

                return true;
            }
        });
    }

    public Task<DrillRunRecord?> FinishAsync(long id, string outcome, string? errorCode, IReadOnlyList<DrillRunItem> items, DateTimeOffset finishedUtc, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(outcome);
        ArgumentNullException.ThrowIfNull(items);
        return DbErrors.Guard(async () =>
        {
            var db = await _contexts.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
            await using (db.ConfigureAwait(false))
            {
                var entity = await db.DrillRuns.FirstOrDefaultAsync(r => r.Id == id, cancellationToken).ConfigureAwait(false);
                if (entity is null)
                {
                    return null;
                }

                entity.Outcome = outcome;
                entity.ErrorCode = errorCode;
                entity.Items = Serialize(items);
                entity.FinishedUtc = finishedUtc;
                entity.Version++;
                await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
                return (DrillRunRecord?)ToRecord(entity);
            }
        });
    }

    public Task<DrillRunRecord?> GetAsync(long id, CancellationToken cancellationToken = default)
        => DbErrors.Guard(async () =>
        {
            var db = await _contexts.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
            await using (db.ConfigureAwait(false))
            {
                var entity = await db.DrillRuns.AsNoTracking().FirstOrDefaultAsync(r => r.Id == id, cancellationToken).ConfigureAwait(false);
                return entity is null ? null : (DrillRunRecord?)ToRecord(entity);
            }
        });

    public Task<Page<DrillRunRecord>> ListForSourceAsync(string sourceId, int offset, int limit, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceId);
        Paging.Validate(offset, limit);
        return DbErrors.Guard(async () =>
        {
            var db = await _contexts.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
            await using (db.ConfigureAwait(false))
            {
                var query = db.DrillRuns.AsNoTracking().Where(r => r.SourceId == sourceId);
                var total = await query.CountAsync(cancellationToken).ConfigureAwait(false);
                var rows = await query
                    .OrderByDescending(r => r.StartedUtc)
                    .ThenByDescending(r => r.Id)
                    .Skip(offset)
                    .Take(limit)
                    .ToListAsync(cancellationToken)
                    .ConfigureAwait(false);
                return new Page<DrillRunRecord>([.. rows.Select(ToRecord)], offset, limit, total);
            }
        });
    }

    public Task<int> MarkInterruptedAsync(string errorCode, DateTimeOffset finishedUtc, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(errorCode);
        return DbErrors.Guard(async () =>
        {
            var db = await _contexts.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
            await using (db.ConfigureAwait(false))
            {
                var running = await db.DrillRuns.Where(r => r.Outcome == "running").ToListAsync(cancellationToken).ConfigureAwait(false);
                foreach (var entity in running)
                {
                    entity.Outcome = "failed";
                    entity.ErrorCode = errorCode;
                    entity.FinishedUtc = finishedUtc;
                    entity.Version++;
                }

                await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
                return running.Count;
            }
        });
    }

    private static string Serialize(IReadOnlyList<DrillRunItem> items)
        => JsonSerializer.Serialize(items.Take(MaxItems).ToList(), _json);

    private static DrillRunRecord ToRecord(DrillRunEntity entity) => new()
    {
        Id = entity.Id,
        OperationId = entity.OperationId,
        SourceId = entity.SourceId,
        SourceName = entity.SourceName,
        Trigger = entity.Trigger,
        StartedBy = entity.StartedBy,
        StartedUtc = entity.StartedUtc,
        FinishedUtc = entity.FinishedUtc,
        Outcome = entity.Outcome,
        ErrorCode = entity.ErrorCode,
        Settings = JsonSerializer.Deserialize<DrillRunSettings>(entity.Settings, _json)!,
        Items = JsonSerializer.Deserialize<List<DrillRunItem>>(entity.Items, _json) ?? [],
    };
}
