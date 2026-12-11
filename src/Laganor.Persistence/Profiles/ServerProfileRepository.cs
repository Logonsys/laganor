using Laganor.Core.Configuration;
using Laganor.Persistence.Configuration;
using Laganor.Persistence.Settings;
using Laganor.Persistence.Storage;
using Microsoft.EntityFrameworkCore;

namespace Laganor.Persistence.Profiles;

public sealed record StoredServerProfile(ServerProfile Profile, long Version, DateTimeOffset CreatedUtc, DateTimeOffset UpdatedUtc);

public interface IServerProfileRepository
{
    Task<IReadOnlyList<StoredServerProfile>> ListAsync(CancellationToken cancellationToken = default);

    Task<StoredServerProfile?> GetAsync(string id, CancellationToken cancellationToken = default);

    Task<StoredServerProfile> CreateAsync(ServerProfile profile, CancellationToken cancellationToken = default);

    Task<StoredServerProfile> UpdateAsync(ServerProfile profile, long expectedVersion, CancellationToken cancellationToken = default);

    Task DeleteAsync(string id, long expectedVersion, CancellationToken cancellationToken = default);
}

public sealed class ServerProfileRepository : IServerProfileRepository
{
    private readonly IDbContextFactory<LaganorDbContext> _contexts;
    private readonly DatabaseOptionsMonitor _options;
    private readonly TimeProvider _time;

    public ServerProfileRepository(IDbContextFactory<LaganorDbContext> contexts, DatabaseOptionsMonitor options, TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(contexts);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(time);

        _contexts = contexts;
        _options = options;
        _time = time;
    }

    public Task<IReadOnlyList<StoredServerProfile>> ListAsync(CancellationToken cancellationToken = default)
        => DbErrors.Guard<IReadOnlyList<StoredServerProfile>>(async () =>
        {
            var db = await _contexts.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
            await using (db.ConfigureAwait(false))
            {
                var rows = await db.ServerProfiles.AsNoTracking()
                    .OrderBy(p => p.NormalizedName)
                    .ThenBy(p => p.Id)
                    .ToListAsync(cancellationToken)
                    .ConfigureAwait(false);
                var jobs = (await db.BackupJobs.AsNoTracking().ToListAsync(cancellationToken).ConfigureAwait(false))
                    .ToLookup(j => j.SourceId, StringComparer.Ordinal);
                return [.. rows.Select(r => ServerProfileMapping.ToStored(r, jobs[r.Id]))];
            }
        });

    public Task<StoredServerProfile?> GetAsync(string id, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(id);
        return DbErrors.Guard(async () =>
        {
            var db = await _contexts.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
            await using (db.ConfigureAwait(false))
            {
                var row = await db.ServerProfiles.AsNoTracking()
                    .SingleOrDefaultAsync(p => p.Id == id, cancellationToken)
                    .ConfigureAwait(false);
                if (row is null)
                {
                    return null;
                }

                var jobs = await db.BackupJobs.AsNoTracking().Where(j => j.SourceId == id).ToListAsync(cancellationToken).ConfigureAwait(false);
                return ServerProfileMapping.ToStored(row, jobs);
            }
        });
    }

    public async Task<StoredServerProfile> CreateAsync(ServerProfile profile, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(profile);
        Validation.ThrowIfAny(ServerProfileValidator.Validate(profile));
        Validation.ThrowIfAny([.. profile.Jobs.SelectMany((job, index) => Jobs.BackupJobValidator.Validate(job).Select(e => e with { Field = $"jobs[{index}].{e.Field}" }))]);

        var stored = await DbErrors.Guard(async () =>
        {
            var db = await _contexts.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
            await using (db.ConfigureAwait(false))
            {
                var now = UtcMillisecondsConverter.Truncate(_time.GetUtcNow());
                var entity = new ServerProfileEntity { CreatedUtc = now, UpdatedUtc = now, Version = 1 };
                ServerProfileMapping.CopyTo(profile, entity);
                await EnsureUniqueAsync(db, entity, isNew: true, cancellationToken).ConfigureAwait(false);
                db.ServerProfiles.Add(entity);
                var jobs = new List<BackupJobEntity>();
                foreach (var job in profile.Jobs)
                {
                    var jobEntity = new BackupJobEntity { CreatedUtc = now, UpdatedUtc = now, Version = 1 };
                    Jobs.BackupJobMapping.CopyTo(entity.Id, job, jobEntity);
                    jobs.Add(jobEntity);
                    db.BackupJobs.Add(jobEntity);
                }

                await SaveAsync(db, entity, cancellationToken).ConfigureAwait(false);
                return ServerProfileMapping.ToStored(entity, jobs);
            }
        }).ConfigureAwait(false);

        await _options.NotifyChangedAsync().ConfigureAwait(false);
        return stored;
    }

    public async Task<StoredServerProfile> UpdateAsync(ServerProfile profile, long expectedVersion, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(profile);
        Validation.ThrowIfAny(ServerProfileValidator.Validate(profile));

        var stored = await DbErrors.Guard(async () =>
        {
            var db = await _contexts.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
            await using (db.ConfigureAwait(false))
            {
                var entity = await db.ServerProfiles.SingleOrDefaultAsync(p => p.Id == profile.Id, cancellationToken).ConfigureAwait(false)
                    ?? throw NotFound(profile.Id);
                if (entity.Version != expectedVersion)
                {
                    throw Conflict(profile.Id, expectedVersion, entity.Version);
                }

                ServerProfileMapping.CopyTo(profile, entity);
                entity.UpdatedUtc = UtcMillisecondsConverter.Truncate(_time.GetUtcNow());
                entity.Version = expectedVersion + 1;
                await EnsureUniqueAsync(db, entity, isNew: false, cancellationToken).ConfigureAwait(false);
                await SaveAsync(db, entity, cancellationToken).ConfigureAwait(false);
                var jobs = await db.BackupJobs.AsNoTracking().Where(j => j.SourceId == entity.Id).ToListAsync(cancellationToken).ConfigureAwait(false);
                return ServerProfileMapping.ToStored(entity, jobs);
            }
        }).ConfigureAwait(false);

        await _options.NotifyChangedAsync().ConfigureAwait(false);
        return stored;
    }

    public async Task DeleteAsync(string id, long expectedVersion, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(id);

        await DbErrors.Guard(async () =>
        {
            var db = await _contexts.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
            await using (db.ConfigureAwait(false))
            {
                var deleted = await db.ServerProfiles
                    .Where(p => p.Id == id && p.Version == expectedVersion)
                    .ExecuteDeleteAsync(cancellationToken)
                    .ConfigureAwait(false);
                if (deleted == 1)
                {
                    return;
                }

                var current = await db.ServerProfiles.AsNoTracking()
                    .Where(p => p.Id == id)
                    .Select(p => (long?)p.Version)
                    .SingleOrDefaultAsync(cancellationToken)
                    .ConfigureAwait(false);
                throw current is { } version ? Conflict(id, expectedVersion, version) : NotFound(id);
            }
        }).ConfigureAwait(false);

        await _options.NotifyChangedAsync().ConfigureAwait(false);
    }

    private static async Task EnsureUniqueAsync(
        LaganorDbContext db,
        ServerProfileEntity entity,
        bool isNew,
        CancellationToken cancellationToken)
    {
        if (isNew && await db.ServerProfiles.AnyAsync(p => p.Id == entity.Id, cancellationToken).ConfigureAwait(false))
        {
            throw AlreadyExists(entity.Id);
        }

        if (await db.ServerProfiles.AnyAsync(p => p.NormalizedName == entity.NormalizedName && p.Id != entity.Id, cancellationToken)
                .ConfigureAwait(false))
        {
            throw DuplicateName(entity.Id);
        }
    }

    private static async Task SaveAsync(LaganorDbContext db, ServerProfileEntity entity, CancellationToken cancellationToken)
    {
        try
        {
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (DbUpdateException ex) when (DbErrors.IsUniqueViolationOn(ex, LaganorDbContext.ServerProfilesTable, "normalized_name"))
        {
            throw DuplicateName(entity.Id, ex);
        }
        catch (DbUpdateException ex) when (DbErrors.IsUniqueViolationOn(ex, LaganorDbContext.ServerProfilesTable, "id"))
        {
            throw AlreadyExists(entity.Id, ex);
        }
    }

    private static PersistenceException NotFound(string id)
        => new(PersistenceErrors.NotFound, $"Server profile '{id}' does not exist.");

    private static PersistenceException AlreadyExists(string id, Exception? inner = null)
        => new(PersistenceErrors.AlreadyExists, $"A server profile with id '{id}' already exists.", inner);

    private static PersistenceException DuplicateName(string id, Exception? inner = null)
        => new(PersistenceErrors.DuplicateName, $"Another server profile already uses the display name of '{id}'.", inner);

    private static PersistenceException Conflict(string id, long expected, long actual)
        => new(
            PersistenceErrors.ConcurrencyConflict,
            $"Server profile '{id}' was changed by someone else (expected version {expected}, found {actual}).");
}
