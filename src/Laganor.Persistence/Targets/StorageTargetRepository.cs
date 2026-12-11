using System.Text;
using System.Text.Json.Nodes;
using Laganor.Core.Auditing;
using Laganor.Core.Secrets;
using Laganor.Core.Storage;
using Laganor.Persistence.Json;
using Laganor.Persistence.Settings;
using Laganor.Persistence.Storage;
using Microsoft.EntityFrameworkCore;

namespace Laganor.Persistence.Targets;

public sealed record StoredStorageTarget(StorageTarget Target, long Version, DateTimeOffset CreatedUtc, DateTimeOffset UpdatedUtc);

public interface IStorageTargetRepository : IStorageTargetStore
{
    Task<IReadOnlyList<StoredStorageTarget>> ListStoredAsync(CancellationToken cancellationToken = default);

    Task<StoredStorageTarget?> GetStoredAsync(string id, CancellationToken cancellationToken = default);

    Task<StoredStorageTarget> CreateAsync(StorageTarget target, string? actorName = null, CancellationToken cancellationToken = default);

    Task<StoredStorageTarget> UpdateAsync(
        StorageTarget target,
        long expectedVersion,
        string? actorName = null,
        CancellationToken cancellationToken = default);

    Task<StoredStorageTarget> SetEnabledAsync(
        string id,
        bool enabled,
        long expectedVersion,
        string? actorName = null,
        CancellationToken cancellationToken = default);

    Task DeleteAsync(string id, long expectedVersion, string? actorName = null, CancellationToken cancellationToken = default);

    Task SetSecretAsync(string id, string secretKey, byte[] value, string? actorName = null, CancellationToken cancellationToken = default);
}

public sealed class StorageTargetRepository : IStorageTargetRepository
{
    private readonly IDbContextFactory<LaganorDbContext> _contexts;
    private readonly IStorageProviderRegistry _providers;
    private readonly ISecretStore _secrets;
    private readonly IAuditRecorder _audit;
    private readonly TimeProvider _time;

    public StorageTargetRepository(
        IDbContextFactory<LaganorDbContext> contexts,
        IStorageProviderRegistry providers,
        ISecretStore secrets,
        IAuditRecorder audit,
        TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(contexts);
        ArgumentNullException.ThrowIfNull(providers);
        ArgumentNullException.ThrowIfNull(secrets);
        ArgumentNullException.ThrowIfNull(audit);
        ArgumentNullException.ThrowIfNull(time);

        _contexts = contexts;
        _providers = providers;
        _secrets = secrets;
        _audit = audit;
        _time = time;
    }

    public async Task<IReadOnlyList<StorageTarget>> ListAsync(CancellationToken cancellationToken = default)
        => [.. (await ListStoredAsync(cancellationToken).ConfigureAwait(false)).Select(s => s.Target)];

    public async Task<StorageTarget?> GetAsync(string id, CancellationToken cancellationToken = default)
        => (await GetStoredAsync(id, cancellationToken).ConfigureAwait(false))?.Target;

    public Task<IReadOnlyList<StoredStorageTarget>> ListStoredAsync(CancellationToken cancellationToken = default)
        => DbErrors.Guard<IReadOnlyList<StoredStorageTarget>>(async () =>
        {
            var db = await _contexts.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
            await using (db.ConfigureAwait(false))
            {
                var rows = await db.StorageTargets.AsNoTracking()
                    .OrderBy(t => t.Id)
                    .ToListAsync(cancellationToken)
                    .ConfigureAwait(false);
                return [.. rows.Select(StorageTargetMapping.ToStored)];
            }
        });

    public Task<StoredStorageTarget?> GetStoredAsync(string id, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(id);
        return DbErrors.Guard(async () =>
        {
            var db = await _contexts.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
            await using (db.ConfigureAwait(false))
            {
                var row = await db.StorageTargets.AsNoTracking()
                    .SingleOrDefaultAsync(t => t.Id == id, cancellationToken)
                    .ConfigureAwait(false);
                return row is null ? null : StorageTargetMapping.ToStored(row);
            }
        });
    }

    public async Task<StoredStorageTarget> CreateAsync(
        StorageTarget target,
        string? actorName = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(target);
        Validation.ThrowIfAny(StorageTargetMapping.Validate(target, _providers));

        var stored = await DbErrors.Guard(async () =>
        {
            var db = await _contexts.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
            await using (db.ConfigureAwait(false))
            {
                var now = UtcMillisecondsConverter.Truncate(_time.GetUtcNow());
                var entity = new StorageTargetEntity { CreatedUtc = now, UpdatedUtc = now, Version = 1 };
                StorageTargetMapping.CopyTo(target, entity);
                if (await db.StorageTargets.AnyAsync(t => t.Id == entity.Id, cancellationToken).ConfigureAwait(false))
                {
                    throw AlreadyExists(entity.Id);
                }

                await EnsureUniqueNameAsync(db, entity, cancellationToken).ConfigureAwait(false);
                db.StorageTargets.Add(entity);
                await SaveAsync(db, entity, cancellationToken).ConfigureAwait(false);
                return StorageTargetMapping.ToStored(entity);
            }
        }).ConfigureAwait(false);

        await RecordAsync(AuditActions.StorageTargetCreated, stored.Target, actorName, cancellationToken).ConfigureAwait(false);
        return stored;
    }

    public async Task<StoredStorageTarget> UpdateAsync(
        StorageTarget target,
        long expectedVersion,
        string? actorName = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(target);
        Validation.ThrowIfAny(StorageTargetMapping.Validate(target, _providers));

        bool? enabledChange = null;
        var stored = await DbErrors.Guard(async () =>
        {
            var db = await _contexts.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
            await using (db.ConfigureAwait(false))
            {
                var entity = await LoadForWriteAsync(db, target.Id, expectedVersion, cancellationToken).ConfigureAwait(false);
                if (!string.Equals(entity.Kind, target.Kind, StringComparison.Ordinal))
                {
                    throw new PersistenceValidationException([new ValidationError("kind", ValidationCodes.Immutable)]);
                }

                if (entity.Enabled != target.Enabled)
                {
                    enabledChange = target.Enabled;
                }

                StorageTargetMapping.CopyTo(target, entity);
                entity.UpdatedUtc = UtcMillisecondsConverter.Truncate(_time.GetUtcNow());
                entity.Version = expectedVersion + 1;
                await EnsureUniqueNameAsync(db, entity, cancellationToken).ConfigureAwait(false);
                await SaveAsync(db, entity, cancellationToken).ConfigureAwait(false);
                return StorageTargetMapping.ToStored(entity);
            }
        }).ConfigureAwait(false);

        await RecordAsync(AuditActions.StorageTargetUpdated, stored.Target, actorName, cancellationToken).ConfigureAwait(false);
        if (enabledChange is { } enabled)
        {
            await RecordAsync(
                    enabled ? AuditActions.StorageTargetEnabled : AuditActions.StorageTargetDisabled,
                    stored.Target,
                    actorName,
                    cancellationToken)
                .ConfigureAwait(false);
        }

        return stored;
    }

    public async Task<StoredStorageTarget> SetEnabledAsync(
        string id,
        bool enabled,
        long expectedVersion,
        string? actorName = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(id);
        var stored = await DbErrors.Guard(async () =>
        {
            var db = await _contexts.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
            await using (db.ConfigureAwait(false))
            {
                var entity = await LoadForWriteAsync(db, id, expectedVersion, cancellationToken).ConfigureAwait(false);
                entity.Enabled = enabled;
                entity.UpdatedUtc = UtcMillisecondsConverter.Truncate(_time.GetUtcNow());
                entity.Version = expectedVersion + 1;
                await SaveAsync(db, entity, cancellationToken).ConfigureAwait(false);
                return StorageTargetMapping.ToStored(entity);
            }
        }).ConfigureAwait(false);

        await RecordAsync(
                enabled ? AuditActions.StorageTargetEnabled : AuditActions.StorageTargetDisabled,
                stored.Target,
                actorName,
                cancellationToken)
            .ConfigureAwait(false);
        return stored;
    }

    public async Task DeleteAsync(string id, long expectedVersion, string? actorName = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(id);
        var deleted = await DbErrors.Guard(async () =>
        {
            var db = await _contexts.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
            await using (db.ConfigureAwait(false))
            {
                var entity = await LoadForWriteAsync(db, id, expectedVersion, cancellationToken).ConfigureAwait(false);
                var target = StorageTargetMapping.ToTarget(entity);
                db.StorageTargets.Remove(entity);
                await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
                return target;
            }
        }).ConfigureAwait(false);

        if (_providers.TryResolve(deleted.Kind, out var provider))
        {
            foreach (var name in StorageSecretNames.AllFor(provider, deleted.Id))
            {
                _secrets.Delete(name);
            }
        }

        await RecordAsync(AuditActions.StorageTargetDeleted, deleted, actorName, cancellationToken).ConfigureAwait(false);
    }

    public async Task SetSecretAsync(
        string id,
        string secretKey,
        byte[] value,
        string? actorName = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(id);
        ArgumentNullException.ThrowIfNull(secretKey);
        ArgumentNullException.ThrowIfNull(value);
        var target = await GetAsync(id, cancellationToken).ConfigureAwait(false) ?? throw NotFound(id);
        var provider = _providers.Resolve(target.Kind);
        if (!provider.SecretNames.Contains(secretKey, StringComparer.Ordinal))
        {
            throw new PersistenceValidationException([new ValidationError("secretKey", ValidationCodes.InvalidFormat)]);
        }

        _secrets.SetBytes(StorageSecretNames.For(id, secretKey), value);
        await _audit.RecordAsync(
                new AuditEvent(AuditActions.StorageTargetUpdated)
                {
                    ActorName = actorName,
                    TargetType = AuditTargetTypes.StorageTarget,
                    TargetId = id,
                    Detail = new Dictionary<string, string?>(StringComparer.Ordinal) { ["secretChanged"] = secretKey },
                },
                cancellationToken)
            .ConfigureAwait(false);
    }

    private static async Task<StorageTargetEntity> LoadForWriteAsync(
        LaganorDbContext db,
        string id,
        long expectedVersion,
        CancellationToken cancellationToken)
    {
        var entity = await db.StorageTargets.SingleOrDefaultAsync(t => t.Id == id, cancellationToken).ConfigureAwait(false)
            ?? throw NotFound(id);
        if (entity.Version != expectedVersion)
        {
            throw new PersistenceException(
                PersistenceErrors.ConcurrencyConflict,
                $"Storage target '{id}' was changed by someone else (expected version {expectedVersion}, found {entity.Version}).");
        }

        return entity;
    }

    private static async Task EnsureUniqueNameAsync(LaganorDbContext db, StorageTargetEntity entity, CancellationToken cancellationToken)
    {
        if (await db.StorageTargets.AnyAsync(t => t.NormalizedName == entity.NormalizedName && t.Id != entity.Id, cancellationToken)
                .ConfigureAwait(false))
        {
            throw DuplicateName(entity.Id);
        }
    }

    private static async Task SaveAsync(LaganorDbContext db, StorageTargetEntity entity, CancellationToken cancellationToken)
    {
        try
        {
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (DbUpdateException ex) when (DbErrors.IsUniqueViolationOn(ex, LaganorDbContext.StorageTargetsTable, "normalized_name"))
        {
            throw DuplicateName(entity.Id, ex);
        }
        catch (DbUpdateException ex) when (DbErrors.IsUniqueViolationOn(ex, LaganorDbContext.StorageTargetsTable, "id"))
        {
            throw AlreadyExists(entity.Id, ex);
        }
    }

    private async Task RecordAsync(string action, StorageTarget target, string? actorName, CancellationToken cancellationToken)
        => await _audit.RecordAsync(
                new AuditEvent(action)
                {
                    ActorName = actorName,
                    TargetType = AuditTargetTypes.StorageTarget,
                    TargetId = target.Id,
                    Detail = new Dictionary<string, string?>(StringComparer.Ordinal)
                    {
                        ["kind"] = target.Kind,
                        ["name"] = target.Name,
                        ["enabled"] = target.Enabled ? "true" : "false",
                    },
                },
                cancellationToken)
            .ConfigureAwait(false);

    private static PersistenceException NotFound(string id)
        => new(PersistenceErrors.NotFound, $"Storage target '{id}' does not exist.");

    private static PersistenceException AlreadyExists(string id, Exception? inner = null)
        => new(PersistenceErrors.AlreadyExists, $"A storage target with id '{id}' already exists.", inner);

    private static PersistenceException DuplicateName(string id, Exception? inner = null)
        => new(PersistenceErrors.DuplicateName, $"Another storage target already uses the display name of '{id}'.", inner);
}

internal static class StorageTargetMapping
{
    public static string NormalizeName(string displayName)
        => displayName.Trim().Normalize(NormalizationForm.FormKC).ToUpperInvariant();

    public static IReadOnlyList<ValidationError> Validate(StorageTarget target, IStorageProviderRegistry providers)
        => [.. providers.Validate(target).Where(d => d.IsError).Select(d => new ValidationError(d.Field ?? "target", d.Code))];

    public static void CopyTo(StorageTarget target, StorageTargetEntity entity)
    {
        entity.Id = target.Id;
        entity.Name = target.Name.Trim();
        entity.NormalizedName = NormalizeName(target.DisplayName);
        entity.Kind = target.Kind;
        entity.Settings = target.Settings.ToJsonString();
        entity.Enabled = target.Enabled;
        entity.Retention = target.Retention is null ? null : PersistenceJson.Serialize(target.Retention);
        entity.BandwidthLimitBytesPerSecond = target.BandwidthLimitBytesPerSecond;
        entity.BandwidthWindow = target.BandwidthWindow is null ? null : PersistenceJson.Serialize(target.BandwidthWindow);
        entity.Retry = PersistenceJson.Serialize(target.Retry);
    }

    public static StorageTarget ToTarget(StorageTargetEntity entity) => new()
    {
        Id = entity.Id,
        Name = entity.Name,
        Kind = entity.Kind,
        Settings = JsonNode.Parse(entity.Settings) as JsonObject ?? [],
        Enabled = entity.Enabled,
        Retention = entity.Retention is null ? null : PersistenceJson.Deserialize<StorageRetentionPolicy>(entity.Retention),
        BandwidthLimitBytesPerSecond = entity.BandwidthLimitBytesPerSecond,
        BandwidthWindow = entity.BandwidthWindow is null ? null : PersistenceJson.Deserialize<BandwidthWindow>(entity.BandwidthWindow),
        Retry = PersistenceJson.Deserialize<StorageRetryOptions>(entity.Retry),
    };

    public static StoredStorageTarget ToStored(StorageTargetEntity entity)
        => new(ToTarget(entity), entity.Version, entity.CreatedUtc, entity.UpdatedUtc);
}
