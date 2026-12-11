using System.Text.Json;
using Laganor.Persistence.Storage;
using Microsoft.EntityFrameworkCore;

namespace Laganor.Persistence.Restores;

public sealed record RestoreRunStep(string ArtifactId, string Kind, string TargetId, DateTimeOffset StartedUtc, DateTimeOffset FinishedUtc, long DownloadBytes);

public sealed record RestoreRunRecord
{
    public long Id { get; init; }

    public string? OperationId { get; init; }

    public required string SourceId { get; init; }

    public required string SourceName { get; init; }

    public required string EngineId { get; init; }

    public required string Database { get; init; }

    public required string TargetSourceId { get; init; }

    public required string TargetSourceName { get; init; }

    public required string TargetDatabase { get; init; }

    public required string Mode { get; init; }

    public required string PointKind { get; init; }

    public DateTimeOffset? RequestedPointUtc { get; init; }

    public DateTimeOffset? RestoredPointUtc { get; init; }

    public bool StopsAtPoint { get; init; }

    public bool Drill { get; init; }

    public bool CheckRequested { get; init; }

    public bool LeaveRestoring { get; init; }

    public required string Placement { get; init; }

    public IReadOnlyList<RestoreRunStep> Steps { get; init; } = [];

    public long DownloadBytes { get; init; }

    public long PlaintextBytes { get; init; }

    public long? DatabaseBytes { get; init; }

    public string Outcome { get; init; } = RestoreRunOutcomes.Running;

    public string? FailedPhase { get; init; }

    public int? FailedStep { get; init; }

    public string? ErrorCode { get; init; }

    public string? ErrorDetail { get; init; }

    public string? Condition { get; init; }

    public string? CheckOutcome { get; init; }

    public int? CheckErrors { get; init; }

    public bool StagingRemoved { get; init; }

    public required string StartedBy { get; init; }

    public DateTimeOffset StartedUtc { get; init; }

    public DateTimeOffset? FinishedUtc { get; init; }

    public long? DownloadMs { get; init; }

    public long? RestoreMs { get; init; }

    public long? CheckMs { get; init; }
}

public sealed record RestoreRunFinish
{
    public required string Outcome { get; init; }

    public string? FailedPhase { get; init; }

    public int? FailedStep { get; init; }

    public string? ErrorCode { get; init; }

    public string? ErrorDetail { get; init; }

    public string? Condition { get; init; }

    public string? CheckOutcome { get; init; }

    public int? CheckErrors { get; init; }

    public bool StagingRemoved { get; init; }

    public long DownloadBytes { get; init; }

    public DateTimeOffset FinishedUtc { get; init; }

    public long? DownloadMs { get; init; }

    public long? RestoreMs { get; init; }

    public long? CheckMs { get; init; }
}

public static class RestoreRunOutcomes
{
    public const string Running = "running";
    public const string Succeeded = "succeeded";
    public const string CompletedWithErrors = "completed-with-errors";
    public const string Failed = "failed";
    public const string Cancelled = "cancelled";
}

public interface IRestoreRunStore
{
    Task<RestoreRunRecord> StartAsync(RestoreRunRecord record, CancellationToken cancellationToken = default);

    Task<RestoreRunRecord?> FinishAsync(long id, RestoreRunFinish finish, CancellationToken cancellationToken = default);

    Task<RestoreRunRecord?> GetAsync(long id, CancellationToken cancellationToken = default);

    Task<Page<RestoreRunRecord>> ListForSourceAsync(string sourceId, int offset, int limit, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<RestoreRunRecord>> RecentSucceededAsync(string engineId, int max, CancellationToken cancellationToken = default);

    Task<RestoreRunRecord?> LatestSucceededDrillAsync(CancellationToken cancellationToken = default);

    Task<int> MarkInterruptedAsync(string errorCode, DateTimeOffset finishedUtc, CancellationToken cancellationToken = default);

    Task<IReadOnlyDictionary<string, DateTimeOffset>> LastProvenAsync(string sourceId, CancellationToken cancellationToken = default);

    Task<RestoreRunRecord?> LatestOnTargetAsync(string targetSourceId, string targetDatabase, CancellationToken cancellationToken = default);
}

public sealed class RestoreRunStore : IRestoreRunStore
{
    public const int MaxDetailLength = 2000;

    private static readonly JsonSerializerOptions _json = new(JsonSerializerDefaults.Web);

    private readonly IDbContextFactory<LaganorDbContext> _contexts;

    public RestoreRunStore(IDbContextFactory<LaganorDbContext> contexts)
    {
        ArgumentNullException.ThrowIfNull(contexts);
        _contexts = contexts;
    }

    public Task<RestoreRunRecord> StartAsync(RestoreRunRecord record, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(record);
        return DbErrors.Guard(async () =>
        {
            var db = await _contexts.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
            await using (db.ConfigureAwait(false))
            {
                var entity = ToEntity(record);
                entity.Version = 1;
                db.RestoreRuns.Add(entity);
                await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
                return ToRecord(entity);
            }
        });
    }

    public Task<RestoreRunRecord?> FinishAsync(long id, RestoreRunFinish finish, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(finish);
        return DbErrors.Guard(async () =>
        {
            var db = await _contexts.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
            await using (db.ConfigureAwait(false))
            {
                var entity = await db.RestoreRuns.FirstOrDefaultAsync(r => r.Id == id, cancellationToken).ConfigureAwait(false);
                if (entity is null)
                {
                    return null;
                }

                entity.Outcome = finish.Outcome;
                entity.FailedPhase = finish.FailedPhase;
                entity.FailedStep = finish.FailedStep;
                entity.ErrorCode = finish.ErrorCode;
                entity.ErrorDetail = Truncate(finish.ErrorDetail);
                entity.Condition = finish.Condition;
                entity.CheckOutcome = finish.CheckOutcome;
                entity.CheckErrors = finish.CheckErrors;
                entity.StagingRemoved = finish.StagingRemoved;
                entity.DownloadBytes = finish.DownloadBytes > 0 ? finish.DownloadBytes : entity.DownloadBytes;
                entity.FinishedUtc = finish.FinishedUtc;
                entity.DownloadMs = finish.DownloadMs;
                entity.RestoreMs = finish.RestoreMs;
                entity.CheckMs = finish.CheckMs;
                entity.Version++;
                await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
                return (RestoreRunRecord?)ToRecord(entity);
            }
        });
    }

    public Task<RestoreRunRecord?> GetAsync(long id, CancellationToken cancellationToken = default)
        => DbErrors.Guard(async () =>
        {
            var db = await _contexts.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
            await using (db.ConfigureAwait(false))
            {
                var entity = await db.RestoreRuns.AsNoTracking().FirstOrDefaultAsync(r => r.Id == id, cancellationToken).ConfigureAwait(false);
                return entity is null ? null : (RestoreRunRecord?)ToRecord(entity);
            }
        });

    public Task<Page<RestoreRunRecord>> ListForSourceAsync(string sourceId, int offset, int limit, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceId);
        Paging.Validate(offset, limit);
        return DbErrors.Guard(async () =>
        {
            var db = await _contexts.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
            await using (db.ConfigureAwait(false))
            {
                var query = db.RestoreRuns.AsNoTracking().Where(r => r.SourceId == sourceId || r.TargetSourceId == sourceId);
                var total = await query.CountAsync(cancellationToken).ConfigureAwait(false);
                var rows = await query
                    .OrderByDescending(r => r.StartedUtc)
                    .ThenByDescending(r => r.Id)
                    .Skip(offset)
                    .Take(limit)
                    .ToListAsync(cancellationToken)
                    .ConfigureAwait(false);
                return new Page<RestoreRunRecord>([.. rows.Select(ToRecord)], offset, limit, total);
            }
        });
    }

    public Task<IReadOnlyList<RestoreRunRecord>> RecentSucceededAsync(string engineId, int max, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(engineId);
        return DbErrors.Guard<IReadOnlyList<RestoreRunRecord>>(async () =>
        {
            var db = await _contexts.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
            await using (db.ConfigureAwait(false))
            {
                var rows = await db.RestoreRuns.AsNoTracking()
                    .Where(r => r.EngineId == engineId && (r.Outcome == RestoreRunOutcomes.Succeeded || r.Outcome == RestoreRunOutcomes.CompletedWithErrors))
                    .OrderByDescending(r => r.FinishedUtc)
                    .ThenByDescending(r => r.Id)
                    .Take(Math.Clamp(max, 1, Paging.MaxLimit))
                    .ToListAsync(cancellationToken)
                    .ConfigureAwait(false);
                return [.. rows.Select(ToRecord)];
            }
        });
    }

    public Task<RestoreRunRecord?> LatestSucceededDrillAsync(CancellationToken cancellationToken = default)
        => DbErrors.Guard(async () =>
        {
            var db = await _contexts.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
            await using (db.ConfigureAwait(false))
            {
                var row = await db.RestoreRuns.AsNoTracking()
                    .Where(r => r.Drill && r.Outcome == RestoreRunOutcomes.Succeeded)
                    .OrderByDescending(r => r.FinishedUtc)
                    .ThenByDescending(r => r.Id)
                    .FirstOrDefaultAsync(cancellationToken)
                    .ConfigureAwait(false);
                return row is null ? null : ToRecord(row);
            }
        });

    public Task<IReadOnlyDictionary<string, DateTimeOffset>> LastProvenAsync(string sourceId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceId);
        return DbErrors.Guard<IReadOnlyDictionary<string, DateTimeOffset>>(async () =>
        {
            var db = await _contexts.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
            await using (db.ConfigureAwait(false))
            {
                var rows = await db.RestoreRuns.AsNoTracking()
                    .Where(r => r.SourceId == sourceId && r.Outcome == RestoreRunOutcomes.Succeeded && r.FinishedUtc != null)
                    .Select(r => new { r.DatabaseName, r.FinishedUtc })
                    .ToListAsync(cancellationToken)
                    .ConfigureAwait(false);
                return rows
                    .GroupBy(r => r.DatabaseName, StringComparer.Ordinal)
                    .ToDictionary(g => g.Key, g => g.Max(r => r.FinishedUtc!.Value), StringComparer.Ordinal);
            }
        });
    }

    public Task<RestoreRunRecord?> LatestOnTargetAsync(string targetSourceId, string targetDatabase, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(targetSourceId);
        ArgumentException.ThrowIfNullOrWhiteSpace(targetDatabase);
        return DbErrors.Guard(async () =>
        {
            var db = await _contexts.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
            await using (db.ConfigureAwait(false))
            {
                var row = await db.RestoreRuns.AsNoTracking()
                    .Where(r => r.TargetSourceId == targetSourceId && r.TargetDatabase == targetDatabase)
                    .OrderByDescending(r => r.StartedUtc)
                    .ThenByDescending(r => r.Id)
                    .FirstOrDefaultAsync(cancellationToken)
                    .ConfigureAwait(false);
                return row is null ? null : ToRecord(row);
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
                var running = await db.RestoreRuns.Where(r => r.Outcome == RestoreRunOutcomes.Running).ToListAsync(cancellationToken).ConfigureAwait(false);
                foreach (var entity in running)
                {
                    entity.Outcome = RestoreRunOutcomes.Failed;
                    entity.ErrorCode = errorCode;
                    entity.FinishedUtc = finishedUtc;
                    entity.Version++;
                }

                await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
                return running.Count;
            }
        });
    }

    private static string? Truncate(string? text) => text is { Length: > MaxDetailLength } ? text[..MaxDetailLength] : text;

    private static RestoreRunEntity ToEntity(RestoreRunRecord record) => new()
    {
        OperationId = record.OperationId,
        SourceId = record.SourceId,
        SourceName = record.SourceName,
        EngineId = record.EngineId,
        DatabaseName = record.Database,
        TargetSourceId = record.TargetSourceId,
        TargetSourceName = record.TargetSourceName,
        TargetDatabase = record.TargetDatabase,
        Mode = record.Mode,
        PointKind = record.PointKind,
        RequestedPointUtc = record.RequestedPointUtc,
        RestoredPointUtc = record.RestoredPointUtc,
        StopsAtPoint = record.StopsAtPoint,
        Drill = record.Drill,
        CheckRequested = record.CheckRequested,
        LeaveRestoring = record.LeaveRestoring,
        Placement = record.Placement,
        Steps = JsonSerializer.Serialize(record.Steps, _json),
        StepCount = record.Steps.Count,
        DownloadBytes = record.DownloadBytes,
        PlaintextBytes = record.PlaintextBytes,
        DatabaseBytes = record.DatabaseBytes,
        Outcome = record.Outcome,
        FailedPhase = record.FailedPhase,
        FailedStep = record.FailedStep,
        ErrorCode = record.ErrorCode,
        ErrorDetail = Truncate(record.ErrorDetail),
        Condition = record.Condition,
        CheckOutcome = record.CheckOutcome,
        CheckErrors = record.CheckErrors,
        StagingRemoved = record.StagingRemoved,
        StartedBy = record.StartedBy.Length > AuditLimits.MaxActorLength ? record.StartedBy[..AuditLimits.MaxActorLength] : record.StartedBy,
        StartedUtc = record.StartedUtc,
        FinishedUtc = record.FinishedUtc,
        DownloadMs = record.DownloadMs,
        RestoreMs = record.RestoreMs,
        CheckMs = record.CheckMs,
    };

    private static RestoreRunRecord ToRecord(RestoreRunEntity entity) => new()
    {
        Id = entity.Id,
        OperationId = entity.OperationId,
        SourceId = entity.SourceId,
        SourceName = entity.SourceName,
        EngineId = entity.EngineId,
        Database = entity.DatabaseName,
        TargetSourceId = entity.TargetSourceId,
        TargetSourceName = entity.TargetSourceName,
        TargetDatabase = entity.TargetDatabase,
        Mode = entity.Mode,
        PointKind = entity.PointKind,
        RequestedPointUtc = entity.RequestedPointUtc,
        RestoredPointUtc = entity.RestoredPointUtc,
        StopsAtPoint = entity.StopsAtPoint,
        Drill = entity.Drill,
        CheckRequested = entity.CheckRequested,
        LeaveRestoring = entity.LeaveRestoring,
        Placement = entity.Placement,
        Steps = Steps(entity.Steps),
        DownloadBytes = entity.DownloadBytes,
        PlaintextBytes = entity.PlaintextBytes,
        DatabaseBytes = entity.DatabaseBytes,
        Outcome = entity.Outcome,
        FailedPhase = entity.FailedPhase,
        FailedStep = entity.FailedStep,
        ErrorCode = entity.ErrorCode,
        ErrorDetail = entity.ErrorDetail,
        Condition = entity.Condition,
        CheckOutcome = entity.CheckOutcome,
        CheckErrors = entity.CheckErrors,
        StagingRemoved = entity.StagingRemoved,
        StartedBy = entity.StartedBy,
        StartedUtc = entity.StartedUtc,
        FinishedUtc = entity.FinishedUtc,
        DownloadMs = entity.DownloadMs,
        RestoreMs = entity.RestoreMs,
        CheckMs = entity.CheckMs,
    };

    private static List<RestoreRunStep> Steps(string json)
    {
        try
        {
            return JsonSerializer.Deserialize<List<RestoreRunStep>>(json, _json) ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }
}
