using Laganor.Persistence.Storage;
using Microsoft.EntityFrameworkCore;

namespace Laganor.Persistence.Keys;

public sealed record KeyEscrowStatus(
    string KeyId,
    DateTimeOffset? ExportedUtc,
    string? ExportedBy,
    DateTimeOffset? ConfirmedUtc,
    string? ConfirmedBy,
    long Version)
{
    public bool Confirmed => ConfirmedUtc is not null;
}

public interface IKeyEscrowStore
{
    Task<IReadOnlyList<KeyEscrowStatus>> ListAsync(CancellationToken cancellationToken = default);

    Task<KeyEscrowStatus> RecordExportAsync(string keyId, string actorName, CancellationToken cancellationToken = default);

    Task<KeyEscrowStatus> RecordConfirmationAsync(string keyId, string actorName, CancellationToken cancellationToken = default);

    Task<bool> DeleteAsync(string keyId, CancellationToken cancellationToken = default);
}

public sealed class KeyEscrowStore : IKeyEscrowStore
{
    public const int MaxKeyIdLength = 64;
    public const int MaxActorLength = 256;

    private readonly IDbContextFactory<LaganorDbContext> _contexts;
    private readonly TimeProvider _time;

    public KeyEscrowStore(IDbContextFactory<LaganorDbContext> contexts, TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(contexts);
        ArgumentNullException.ThrowIfNull(time);
        _contexts = contexts;
        _time = time;
    }

    public Task<IReadOnlyList<KeyEscrowStatus>> ListAsync(CancellationToken cancellationToken = default)
        => DbErrors.Guard<IReadOnlyList<KeyEscrowStatus>>(async () =>
        {
            var db = await _contexts.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
            await using (db.ConfigureAwait(false))
            {
                var rows = await db.KeyEscrows.AsNoTracking().OrderBy(e => e.KeyId).ToListAsync(cancellationToken).ConfigureAwait(false);
                return [.. rows.Select(ToStatus)];
            }
        });

    public Task<KeyEscrowStatus> RecordExportAsync(string keyId, string actorName, CancellationToken cancellationToken = default)
        => RecordAsync(keyId, actorName, (entity, now, actor) =>
        {
            entity.ExportedUtc = now;
            entity.ExportedBy = actor;
        }, cancellationToken);

    public Task<KeyEscrowStatus> RecordConfirmationAsync(string keyId, string actorName, CancellationToken cancellationToken = default)
        => RecordAsync(keyId, actorName, (entity, now, actor) =>
        {
            entity.ConfirmedUtc = now;
            entity.ConfirmedBy = actor;
        }, cancellationToken);

    public Task<bool> DeleteAsync(string keyId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(keyId);
        return DbErrors.Guard(async () =>
        {
            var db = await _contexts.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
            await using (db.ConfigureAwait(false))
            {
                return await db.KeyEscrows.Where(e => e.KeyId == keyId).ExecuteDeleteAsync(cancellationToken).ConfigureAwait(false) > 0;
            }
        });
    }

    private Task<KeyEscrowStatus> RecordAsync(
        string keyId,
        string actorName,
        Action<KeyEscrowEntity, DateTimeOffset, string> apply,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(keyId);
        ArgumentException.ThrowIfNullOrWhiteSpace(actorName);
        if (keyId.Length > MaxKeyIdLength)
        {
            throw new PersistenceValidationException([new ValidationError("keyId", ValidationCodes.TooLong)]);
        }

        var actor = actorName.Length > MaxActorLength ? actorName[..MaxActorLength] : actorName;
        return DbErrors.Guard(async () =>
        {
            var db = await _contexts.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
            await using (db.ConfigureAwait(false))
            {
                var entity = await db.KeyEscrows.SingleOrDefaultAsync(e => e.KeyId == keyId, cancellationToken).ConfigureAwait(false);
                if (entity is null)
                {
                    entity = new KeyEscrowEntity { KeyId = keyId };
                    db.KeyEscrows.Add(entity);
                }

                apply(entity, UtcMillisecondsConverter.Truncate(_time.GetUtcNow()), actor);
                entity.Version++;
                try
                {
                    await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
                }
                catch (DbUpdateException ex) when (DbErrors.IsUniqueViolation(ex))
                {
                    throw new PersistenceException(
                        PersistenceErrors.ConcurrencyConflict,
                        $"The escrow record of key {keyId} was created by someone else at the same time.",
                        ex);
                }

                return ToStatus(entity);
            }
        });
    }

    private static KeyEscrowStatus ToStatus(KeyEscrowEntity entity)
        => new(entity.KeyId, entity.ExportedUtc, entity.ExportedBy, entity.ConfirmedUtc, entity.ConfirmedBy, entity.Version);
}
