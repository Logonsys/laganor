using Laganor.Core.Jobs;
using Laganor.Persistence.Configuration;
using Laganor.Persistence.Settings;
using Laganor.Persistence.Storage;
using Microsoft.EntityFrameworkCore;

namespace Laganor.Persistence.Jobs;

public sealed record StoredBackupJob(string SourceId, BackupJob Job, long Version, DateTimeOffset CreatedUtc, DateTimeOffset UpdatedUtc);

public sealed record JobState(string SourceId, string JobId, DateTimeOffset? LastScheduledUtc, DateTimeOffset? LastStartedUtc)
{
    public DateTimeOffset? LastSkippedUtc { get; init; }

    public string? LastSkipReason { get; init; }

    public DateTimeOffset? AlertedUtc { get; init; }
}

public interface IBackupJobRepository
{
    Task<IReadOnlyList<StoredBackupJob>> ListAsync(string sourceId, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<StoredBackupJob>> ListAllAsync(CancellationToken cancellationToken = default);

    Task<StoredBackupJob?> GetAsync(string sourceId, string jobId, CancellationToken cancellationToken = default);

    Task<StoredBackupJob> CreateAsync(string sourceId, BackupJob job, CancellationToken cancellationToken = default);

    Task<StoredBackupJob> UpdateAsync(string sourceId, BackupJob job, long expectedVersion, CancellationToken cancellationToken = default);

    Task DeleteAsync(string sourceId, string jobId, long expectedVersion, CancellationToken cancellationToken = default);
}

public interface IJobStateStore
{
    Task<IReadOnlyList<JobState>> ListAsync(CancellationToken cancellationToken = default);

    Task RecordAsync(string sourceId, string jobId, DateTimeOffset? scheduledUtc, DateTimeOffset? startedUtc, CancellationToken cancellationToken = default);

    Task RecordSkipAsync(string sourceId, string jobId, DateTimeOffset scheduledUtc, string reason, CancellationToken cancellationToken = default);

    Task SetAlertedAsync(string sourceId, string jobId, DateTimeOffset? alertedUtc, CancellationToken cancellationToken = default);
}

public sealed class BackupJobRepository : IBackupJobRepository, IJobStateStore
{
    private readonly IDbContextFactory<LaganorDbContext> _contexts;
    private readonly DatabaseOptionsMonitor _options;
    private readonly TimeProvider _time;

    public BackupJobRepository(IDbContextFactory<LaganorDbContext> contexts, DatabaseOptionsMonitor options, TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(contexts);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(time);
        _contexts = contexts;
        _options = options;
        _time = time;
    }

    public Task<IReadOnlyList<StoredBackupJob>> ListAsync(string sourceId, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(sourceId);
        return DbErrors.Guard<IReadOnlyList<StoredBackupJob>>(async () =>
        {
            var db = await _contexts.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
            await using (db.ConfigureAwait(false))
            {
                var rows = await db.BackupJobs.AsNoTracking().Where(j => j.SourceId == sourceId).ToListAsync(cancellationToken).ConfigureAwait(false);
                return [.. rows.OrderBy(r => r.CreatedUtc).ThenBy(r => r.Id, StringComparer.Ordinal).Select(BackupJobMapping.ToStored)];
            }
        });
    }

    public Task<IReadOnlyList<StoredBackupJob>> ListAllAsync(CancellationToken cancellationToken = default)
        => DbErrors.Guard<IReadOnlyList<StoredBackupJob>>(async () =>
        {
            var db = await _contexts.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
            await using (db.ConfigureAwait(false))
            {
                var rows = await db.BackupJobs.AsNoTracking().ToListAsync(cancellationToken).ConfigureAwait(false);
                return [.. rows.OrderBy(r => r.SourceId, StringComparer.Ordinal).ThenBy(r => r.CreatedUtc).ThenBy(r => r.Id, StringComparer.Ordinal).Select(BackupJobMapping.ToStored)];
            }
        });

    public Task<StoredBackupJob?> GetAsync(string sourceId, string jobId, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(sourceId);
        ArgumentNullException.ThrowIfNull(jobId);
        return DbErrors.Guard(async () =>
        {
            var db = await _contexts.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
            await using (db.ConfigureAwait(false))
            {
                var row = await db.BackupJobs.AsNoTracking()
                    .SingleOrDefaultAsync(j => j.SourceId == sourceId && j.Id == jobId, cancellationToken)
                    .ConfigureAwait(false);
                return row is null ? null : BackupJobMapping.ToStored(row);
            }
        });
    }

    public async Task<StoredBackupJob> CreateAsync(string sourceId, BackupJob job, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(sourceId);
        ArgumentNullException.ThrowIfNull(job);
        Validation.ThrowIfAny(BackupJobValidator.Validate(job));
        var stored = await DbErrors.Guard(async () =>
        {
            var db = await _contexts.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
            await using (db.ConfigureAwait(false))
            {
                if (!await db.ServerProfiles.AnyAsync(p => p.Id == sourceId, cancellationToken).ConfigureAwait(false))
                {
                    throw new PersistenceException(PersistenceErrors.NotFound, $"Server profile '{sourceId}' does not exist.");
                }

                var now = UtcMillisecondsConverter.Truncate(_time.GetUtcNow());
                var entity = new BackupJobEntity { CreatedUtc = now, UpdatedUtc = now, Version = 1 };
                BackupJobMapping.CopyTo(sourceId, job, entity);
                await EnsureUniqueAsync(db, entity, isNew: true, cancellationToken).ConfigureAwait(false);
                db.BackupJobs.Add(entity);
                await SaveAsync(db, entity, cancellationToken).ConfigureAwait(false);
                return BackupJobMapping.ToStored(entity);
            }
        }).ConfigureAwait(false);
        await _options.NotifyChangedAsync().ConfigureAwait(false);
        return stored;
    }

    public async Task<StoredBackupJob> UpdateAsync(string sourceId, BackupJob job, long expectedVersion, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(sourceId);
        ArgumentNullException.ThrowIfNull(job);
        Validation.ThrowIfAny(BackupJobValidator.Validate(job));
        var stored = await DbErrors.Guard(async () =>
        {
            var db = await _contexts.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
            await using (db.ConfigureAwait(false))
            {
                var entity = await db.BackupJobs.SingleOrDefaultAsync(j => j.SourceId == sourceId && j.Id == job.Id, cancellationToken).ConfigureAwait(false)
                    ?? throw NotFound(sourceId, job.Id);
                if (entity.Version != expectedVersion)
                {
                    throw Conflict(sourceId, job.Id, expectedVersion, entity.Version);
                }

                BackupJobMapping.CopyTo(sourceId, job, entity);
                entity.UpdatedUtc = UtcMillisecondsConverter.Truncate(_time.GetUtcNow());
                entity.Version = expectedVersion + 1;
                await EnsureUniqueAsync(db, entity, isNew: false, cancellationToken).ConfigureAwait(false);
                await SaveAsync(db, entity, cancellationToken).ConfigureAwait(false);
                return BackupJobMapping.ToStored(entity);
            }
        }).ConfigureAwait(false);
        await _options.NotifyChangedAsync().ConfigureAwait(false);
        return stored;
    }

    public async Task DeleteAsync(string sourceId, string jobId, long expectedVersion, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(sourceId);
        ArgumentNullException.ThrowIfNull(jobId);
        await DbErrors.Guard(async () =>
        {
            var db = await _contexts.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
            await using (db.ConfigureAwait(false))
            {
                await db.BackupJobStates.Where(s => s.SourceId == sourceId && s.JobId == jobId).ExecuteDeleteAsync(cancellationToken).ConfigureAwait(false);
                var deleted = await db.BackupJobs
                    .Where(j => j.SourceId == sourceId && j.Id == jobId && j.Version == expectedVersion)
                    .ExecuteDeleteAsync(cancellationToken)
                    .ConfigureAwait(false);
                if (deleted == 1)
                {
                    return;
                }

                var current = await db.BackupJobs.AsNoTracking()
                    .Where(j => j.SourceId == sourceId && j.Id == jobId)
                    .Select(j => (long?)j.Version)
                    .SingleOrDefaultAsync(cancellationToken)
                    .ConfigureAwait(false);
                throw current is { } version ? Conflict(sourceId, jobId, expectedVersion, version) : NotFound(sourceId, jobId);
            }
        }).ConfigureAwait(false);
        await _options.NotifyChangedAsync().ConfigureAwait(false);
    }

    public Task<IReadOnlyList<JobState>> ListAsync(CancellationToken cancellationToken = default)
        => DbErrors.Guard<IReadOnlyList<JobState>>(async () =>
        {
            var db = await _contexts.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
            await using (db.ConfigureAwait(false))
            {
                var rows = await db.BackupJobStates.AsNoTracking().ToListAsync(cancellationToken).ConfigureAwait(false);
                return
                [
                    .. rows.Select(r => new JobState(r.SourceId, r.JobId, r.LastScheduledUtc, r.LastStartedUtc)
                    {
                        LastSkippedUtc = r.LastSkippedUtc,
                        LastSkipReason = r.LastSkipReason,
                        AlertedUtc = r.AlertedUtc,
                    }),
                ];
            }
        });

    public Task RecordAsync(string sourceId, string jobId, DateTimeOffset? scheduledUtc, DateTimeOffset? startedUtc, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(sourceId);
        ArgumentNullException.ThrowIfNull(jobId);
        long? scheduled = scheduledUtc is { } at ? UtcMillisecondsConverter.Truncate(at).ToUnixTimeMilliseconds() : null;
        long? started = startedUtc is { } begin ? UtcMillisecondsConverter.Truncate(begin).ToUnixTimeMilliseconds() : null;
        return DbErrors.Guard(async () =>
        {
            var db = await _contexts.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
            await using (db.ConfigureAwait(false))
            {
                await db.Database.ExecuteSqlAsync(
                        $"""
                        INSERT INTO backup_job_states (source_id, job_id, last_scheduled_utc, last_started_utc, version)
                        SELECT {sourceId}, {jobId}, {scheduled}, {started}, 1
                        WHERE EXISTS (SELECT 1 FROM backup_jobs WHERE source_id = {sourceId} AND id = {jobId})
                        ON CONFLICT (source_id, job_id) DO UPDATE SET
                            last_scheduled_utc = CASE
                                WHEN excluded.last_scheduled_utc IS NOT NULL
                                     AND (backup_job_states.last_scheduled_utc IS NULL OR excluded.last_scheduled_utc > backup_job_states.last_scheduled_utc)
                                THEN excluded.last_scheduled_utc
                                ELSE backup_job_states.last_scheduled_utc END,
                            last_started_utc = COALESCE(excluded.last_started_utc, backup_job_states.last_started_utc),
                            version = backup_job_states.version + 1;
                        """,
                        cancellationToken)
                    .ConfigureAwait(false);
            }
        });
    }

    public Task RecordSkipAsync(string sourceId, string jobId, DateTimeOffset scheduledUtc, string reason, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(sourceId);
        ArgumentNullException.ThrowIfNull(jobId);
        ArgumentException.ThrowIfNullOrEmpty(reason);
        var skipped = UtcMillisecondsConverter.Truncate(scheduledUtc).ToUnixTimeMilliseconds();
        return DbErrors.Guard(async () =>
        {
            var db = await _contexts.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
            await using (db.ConfigureAwait(false))
            {
                await db.Database.ExecuteSqlAsync(
                        $"""
                        INSERT INTO backup_job_states (source_id, job_id, last_skipped_utc, last_skip_reason, version)
                        SELECT {sourceId}, {jobId}, {skipped}, {reason}, 1
                        WHERE EXISTS (SELECT 1 FROM backup_jobs WHERE source_id = {sourceId} AND id = {jobId})
                        ON CONFLICT (source_id, job_id) DO UPDATE SET
                            last_skipped_utc = excluded.last_skipped_utc,
                            last_skip_reason = excluded.last_skip_reason,
                            version = backup_job_states.version + 1
                        WHERE backup_job_states.last_skipped_utc IS NULL OR excluded.last_skipped_utc >= backup_job_states.last_skipped_utc;
                        """,
                        cancellationToken)
                    .ConfigureAwait(false);
            }
        });
    }

    public Task SetAlertedAsync(string sourceId, string jobId, DateTimeOffset? alertedUtc, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(sourceId);
        ArgumentNullException.ThrowIfNull(jobId);
        long? alerted = alertedUtc is { } at ? UtcMillisecondsConverter.Truncate(at).ToUnixTimeMilliseconds() : null;
        return DbErrors.Guard(async () =>
        {
            var db = await _contexts.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
            await using (db.ConfigureAwait(false))
            {
                await db.Database.ExecuteSqlAsync(
                        $"""
                        INSERT INTO backup_job_states (source_id, job_id, alerted_utc, version)
                        SELECT {sourceId}, {jobId}, {alerted}, 1
                        WHERE EXISTS (SELECT 1 FROM backup_jobs WHERE source_id = {sourceId} AND id = {jobId})
                        ON CONFLICT (source_id, job_id) DO UPDATE SET
                            alerted_utc = excluded.alerted_utc,
                            version = backup_job_states.version + 1;
                        """,
                        cancellationToken)
                    .ConfigureAwait(false);
            }
        });
    }

    private static async Task EnsureUniqueAsync(LaganorDbContext db, BackupJobEntity entity, bool isNew, CancellationToken cancellationToken)
    {
        if (isNew && await db.BackupJobs.AnyAsync(j => j.SourceId == entity.SourceId && j.Id == entity.Id, cancellationToken).ConfigureAwait(false))
        {
            throw new PersistenceException(PersistenceErrors.AlreadyExists, $"Job '{entity.Id}' already exists on source '{entity.SourceId}'.");
        }

        if (await db.BackupJobs.AnyAsync(j => j.SourceId == entity.SourceId && j.NormalizedName == entity.NormalizedName && j.Id != entity.Id, cancellationToken)
                .ConfigureAwait(false))
        {
            throw DuplicateName(entity.SourceId, entity.Id);
        }
    }

    private static async Task SaveAsync(LaganorDbContext db, BackupJobEntity entity, CancellationToken cancellationToken)
    {
        try
        {
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (DbUpdateException ex) when (DbErrors.IsUniqueViolationOn(ex, LaganorDbContext.BackupJobsTable, "normalized_name"))
        {
            throw DuplicateName(entity.SourceId, entity.Id, ex);
        }
    }

    private static PersistenceException NotFound(string sourceId, string jobId)
        => new(PersistenceErrors.NotFound, $"Job '{jobId}' does not exist on source '{sourceId}'.");

    private static PersistenceException DuplicateName(string sourceId, string jobId, Exception? inner = null)
        => new(PersistenceErrors.DuplicateName, $"Another job of source '{sourceId}' already uses the name of job '{jobId}'.", inner);

    private static PersistenceException Conflict(string sourceId, string jobId, long expected, long actual)
        => new(
            PersistenceErrors.ConcurrencyConflict,
            $"Job '{jobId}' of source '{sourceId}' was changed by someone else (expected version {expected}, found {actual}).");
}
