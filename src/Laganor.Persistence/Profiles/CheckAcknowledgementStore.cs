using Laganor.Persistence.Storage;
using Microsoft.EntityFrameworkCore;

namespace Laganor.Persistence.Profiles;

public sealed record CheckAcknowledgement(string Kind, string Finding);

public sealed record StoredCheckAcknowledgement(string SourceId, string Kind, string Finding, string AcknowledgedBy, DateTimeOffset AcknowledgedUtc, long Version);

public interface ICheckAcknowledgementStore
{
    Task<IReadOnlyList<StoredCheckAcknowledgement>> ListAsync(string sourceId, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<StoredCheckAcknowledgement>> AddAsync(
        string sourceId,
        IReadOnlyCollection<CheckAcknowledgement> acknowledgements,
        string actorName,
        DateTimeOffset acknowledgedUtc,
        CancellationToken cancellationToken = default);
}

public sealed class CheckAcknowledgementStore : ICheckAcknowledgementStore
{
    public const int MaxCodeLength = 128;

    private readonly IDbContextFactory<LaganorDbContext> _contexts;

    public CheckAcknowledgementStore(IDbContextFactory<LaganorDbContext> contexts)
    {
        ArgumentNullException.ThrowIfNull(contexts);
        _contexts = contexts;
    }

    public Task<IReadOnlyList<StoredCheckAcknowledgement>> ListAsync(string sourceId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceId);
        return DbErrors.Guard<IReadOnlyList<StoredCheckAcknowledgement>>(async () =>
        {
            var db = await _contexts.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
            await using (db.ConfigureAwait(false))
            {
                var rows = await db.CheckAcknowledgements.AsNoTracking()
                    .Where(a => a.SourceId == sourceId)
                    .OrderBy(a => a.Kind)
                    .ThenBy(a => a.Finding)
                    .ToListAsync(cancellationToken)
                    .ConfigureAwait(false);
                return [.. rows.Select(ToStored)];
            }
        });
    }

    public Task<IReadOnlyList<StoredCheckAcknowledgement>> AddAsync(
        string sourceId,
        IReadOnlyCollection<CheckAcknowledgement> acknowledgements,
        string actorName,
        DateTimeOffset acknowledgedUtc,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceId);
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
        return DbErrors.Guard<IReadOnlyList<StoredCheckAcknowledgement>>(async () =>
        {
            var db = await _contexts.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
            await using (db.ConfigureAwait(false))
            {
                var existing = await db.CheckAcknowledgements
                    .Where(a => a.SourceId == sourceId)
                    .ToListAsync(cancellationToken)
                    .ConfigureAwait(false);
                var now = UtcMillisecondsConverter.Truncate(acknowledgedUtc);
                foreach (var acknowledgement in acknowledgements.Distinct())
                {
                    var entity = existing.FirstOrDefault(e => e.Kind == acknowledgement.Kind && e.Finding == acknowledgement.Finding);
                    if (entity is null)
                    {
                        entity = new CheckAcknowledgementEntity { SourceId = sourceId, Kind = acknowledgement.Kind, Finding = acknowledgement.Finding };
                        db.CheckAcknowledgements.Add(entity);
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
        if (string.IsNullOrWhiteSpace(acknowledgement.Kind) || acknowledgement.Kind.Length > MaxCodeLength)
        {
            yield return new ValidationError($"acknowledgements[{index}].kind", ValidationCodes.InvalidFormat);
        }

        if (string.IsNullOrWhiteSpace(acknowledgement.Finding) || acknowledgement.Finding.Length > MaxCodeLength)
        {
            yield return new ValidationError($"acknowledgements[{index}].finding", ValidationCodes.InvalidFormat);
        }
    }

    private static StoredCheckAcknowledgement ToStored(CheckAcknowledgementEntity entity)
        => new(entity.SourceId, entity.Kind, entity.Finding, entity.AcknowledgedBy, entity.AcknowledgedUtc, entity.Version);
}
