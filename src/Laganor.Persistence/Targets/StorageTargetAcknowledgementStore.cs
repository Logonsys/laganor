using Laganor.Persistence.Profiles;
using Laganor.Persistence.Storage;
using Microsoft.EntityFrameworkCore;

namespace Laganor.Persistence.Targets;

public sealed record StoredTargetAcknowledgement(string TargetId, string Kind, string Finding, string AcknowledgedBy, DateTimeOffset AcknowledgedUtc, long Version);

public interface IStorageTargetAcknowledgementStore
{
    Task<IReadOnlyList<StoredTargetAcknowledgement>> ListAsync(string targetId, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<StoredTargetAcknowledgement>> AddAsync(
        string targetId,
        IReadOnlyCollection<CheckAcknowledgement> acknowledgements,
        string actorName,
        DateTimeOffset acknowledgedUtc,
        CancellationToken cancellationToken = default);
}

public sealed class StorageTargetAcknowledgementStore : IStorageTargetAcknowledgementStore
{
    private readonly IDbContextFactory<LaganorDbContext> _contexts;

    public StorageTargetAcknowledgementStore(IDbContextFactory<LaganorDbContext> contexts)
    {
        ArgumentNullException.ThrowIfNull(contexts);
        _contexts = contexts;
    }

    public Task<IReadOnlyList<StoredTargetAcknowledgement>> ListAsync(string targetId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(targetId);
        return DbErrors.Guard<IReadOnlyList<StoredTargetAcknowledgement>>(async () =>
        {
            var db = await _contexts.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
            await using (db.ConfigureAwait(false))
            {
                var rows = await db.StorageTargetAcknowledgements.AsNoTracking()
                    .Where(a => a.TargetId == targetId)
                    .OrderBy(a => a.Kind)
                    .ThenBy(a => a.Finding)
                    .ToListAsync(cancellationToken)
                    .ConfigureAwait(false);
                return [.. rows.Select(ToStored)];
            }
        });
    }

    public Task<IReadOnlyList<StoredTargetAcknowledgement>> AddAsync(
        string targetId,
        IReadOnlyCollection<CheckAcknowledgement> acknowledgements,
        string actorName,
        DateTimeOffset acknowledgedUtc,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(targetId);
        ArgumentNullException.ThrowIfNull(acknowledgements);
        ArgumentException.ThrowIfNullOrWhiteSpace(actorName);
        var errors = acknowledgements
            .SelectMany((a, i) => Check(a, i))
            .ToList();
        if (errors.Count > 0)
        {
            throw new PersistenceValidationException(errors);
        }

        var actor = actorName.Length > AuditLimits.MaxActorLength ? actorName[..AuditLimits.MaxActorLength] : actorName;
        return DbErrors.Guard<IReadOnlyList<StoredTargetAcknowledgement>>(async () =>
        {
            var db = await _contexts.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
            await using (db.ConfigureAwait(false))
            {
                var existing = await db.StorageTargetAcknowledgements
                    .Where(a => a.TargetId == targetId)
                    .ToListAsync(cancellationToken)
                    .ConfigureAwait(false);
                var now = UtcMillisecondsConverter.Truncate(acknowledgedUtc);
                foreach (var acknowledgement in acknowledgements.Distinct())
                {
                    var entity = existing.FirstOrDefault(e => e.Kind == acknowledgement.Kind && e.Finding == acknowledgement.Finding);
                    if (entity is null)
                    {
                        entity = new StorageTargetAcknowledgementEntity { TargetId = targetId, Kind = acknowledgement.Kind, Finding = acknowledgement.Finding };
                        db.StorageTargetAcknowledgements.Add(entity);
                        existing.Add(entity);
                    }

                    entity.AcknowledgedBy = actor;
                    entity.AcknowledgedUtc = now;
                    entity.Version++;
                }

                await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
                return [.. existing.OrderBy(a => a.Kind, StringComparer.Ordinal).ThenBy(a => a.Finding, StringComparer.Ordinal).Select(ToStored)];
            }
        });
    }

    private static IEnumerable<ValidationError> Check(CheckAcknowledgement acknowledgement, int index)
    {
        if (string.IsNullOrWhiteSpace(acknowledgement.Kind) || acknowledgement.Kind.Length > CheckAcknowledgementStore.MaxCodeLength)
        {
            yield return new ValidationError($"acknowledgements[{index}].kind", ValidationCodes.InvalidFormat);
        }

        if (string.IsNullOrWhiteSpace(acknowledgement.Finding) || acknowledgement.Finding.Length > CheckAcknowledgementStore.MaxCodeLength)
        {
            yield return new ValidationError($"acknowledgements[{index}].finding", ValidationCodes.InvalidFormat);
        }
    }

    private static StoredTargetAcknowledgement ToStored(StorageTargetAcknowledgementEntity entity)
        => new(entity.TargetId, entity.Kind, entity.Finding, entity.AcknowledgedBy, entity.AcknowledgedUtc, entity.Version);
}
