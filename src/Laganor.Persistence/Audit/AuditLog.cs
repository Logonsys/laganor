using System.Security.Cryptography;
using Laganor.Core.Diagnostics;
using Laganor.Core.Secrets;
using Laganor.Persistence.History;
using Laganor.Persistence.Storage;
using Microsoft.EntityFrameworkCore;

namespace Laganor.Persistence.Audit;

public sealed class AuditLog : IAuditLog, IDisposable
{
    public const string ChainKeySecretName = "audit-chain-key";

    private const int VerifyBatchSize = 1000;

    private readonly IDbContextFactory<LaganorDbContext> _contexts;
    private readonly ISecretStore _secrets;
    private readonly TimeProvider _time;
    private readonly SemaphoreSlim _appendGate = new(1, 1);
    private readonly Lock _keyGate = new();
    private byte[]? _key;

    public AuditLog(IDbContextFactory<LaganorDbContext> contexts, ISecretStore secrets, TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(contexts);
        ArgumentNullException.ThrowIfNull(secrets);
        ArgumentNullException.ThrowIfNull(time);

        _contexts = contexts;
        _secrets = secrets;
        _time = time;
    }

    public async Task<AuditRecord> AppendAsync(AuditEntry entry, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(entry);
        var detail = entry.Detail?.ToJsonString();
        Validate(entry, detail);
        var key = ChainKey();

        await _appendGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await DbErrors.Guard(async () =>
            {
                var db = await _contexts.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
                await using (db.ConfigureAwait(false))
                {
                    var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
                    await using (transaction.ConfigureAwait(false))
                    {
                        var last = await db.AuditLog.AsNoTracking()
                            .OrderByDescending(a => a.Sequence)
                            .Select(a => new { a.Sequence, a.Hash })
                            .FirstOrDefaultAsync(cancellationToken)
                            .ConfigureAwait(false);
                        var record = new AuditRecordEntity
                        {
                            Sequence = (last?.Sequence ?? 0) + 1,
                            OccurredUtc = UtcMillisecondsConverter.Truncate(_time.GetUtcNow()),
                            ActorId = entry.Actor.Id,
                            ActorName = entry.Actor.Name,
                            Action = entry.Action,
                            TargetType = entry.TargetType,
                            TargetId = entry.TargetId,
                            Outcome = RunHistoryMapping.Name(entry.Outcome),
                            Detail = detail,
                            SourceAddress = entry.SourceAddress,
                            PreviousHash = last?.Hash ?? AuditChain.Genesis,
                        };
                        record.Hash = AuditChain.Compute(key, record);
                        db.AuditLog.Add(record);
                        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
                        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
                        return ToRecord(record);
                    }
                }
            }).ConfigureAwait(false);
        }
        finally
        {
            _appendGate.Release();
        }
    }

    public Task<Page<AuditRecord>> QueryAsync(AuditQuery query, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        Paging.Validate(query.Offset, query.Limit);

        return DbErrors.Guard(async () =>
        {
            var db = await _contexts.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
            await using (db.ConfigureAwait(false))
            {
                var filtered = Filter(db.AuditLog.AsNoTracking(), query);
                var total = await filtered.CountAsync(cancellationToken).ConfigureAwait(false);
                var rows = await filtered
                    .OrderByDescending(a => a.Sequence)
                    .Skip(query.Offset)
                    .Take(query.Limit)
                    .ToListAsync(cancellationToken)
                    .ConfigureAwait(false);
                return new Page<AuditRecord>([.. rows.Select(ToRecord)], query.Offset, query.Limit, total);
            }
        });
    }

    public Task<AuditChainVerification> VerifyAsync(CancellationToken cancellationToken = default)
    {
        var key = ChainKey();
        return DbErrors.Guard(async () =>
        {
            var db = await _contexts.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
            await using (db.ConfigureAwait(false))
            {
                var expectedSequence = 1L;
                var previous = AuditChain.Genesis;
                var verified = 0L;
                while (true)
                {
                    var after = expectedSequence - 1;
                    var batch = await db.AuditLog.AsNoTracking()
                        .Where(a => a.Sequence > after)
                        .OrderBy(a => a.Sequence)
                        .Take(VerifyBatchSize)
                        .ToListAsync(cancellationToken)
                        .ConfigureAwait(false);
                    if (batch.Count == 0)
                    {
                        return AuditChainVerification.Intact(verified);
                    }

                    foreach (var record in batch)
                    {
                        if (record.Sequence != expectedSequence)
                        {
                            return AuditChainVerification.Broken(verified, expectedSequence, AuditChainFailure.SequenceGap);
                        }

                        if (record.Hash.Length != AuditChain.HashSize || record.PreviousHash.Length != AuditChain.HashSize)
                        {
                            return AuditChainVerification.Broken(verified, record.Sequence, AuditChainFailure.MalformedRecord);
                        }

                        if (!CryptographicOperations.FixedTimeEquals(record.PreviousHash, previous))
                        {
                            return AuditChainVerification.Broken(verified, record.Sequence, AuditChainFailure.PreviousHashMismatch);
                        }

                        if (!CryptographicOperations.FixedTimeEquals(AuditChain.Compute(key, record), record.Hash))
                        {
                            return AuditChainVerification.Broken(verified, record.Sequence, AuditChainFailure.HashMismatch);
                        }

                        previous = record.Hash;
                        expectedSequence++;
                        verified++;
                    }
                }
            }
        });
    }

    public void Dispose()
    {
        _appendGate.Dispose();
        lock (_keyGate)
        {
            if (_key is not null)
            {
                CryptographicOperations.ZeroMemory(_key);
                _key = null;
            }
        }
    }

    private byte[] ChainKey()
    {
        lock (_keyGate)
        {
            if (_key is not null)
            {
                return _key;
            }

            var key = GC.AllocateUninitializedArray<byte>(AuditChain.KeySize, pinned: true);
            _secrets.Update(ChainKeySecretName, current =>
            {
                if (current is not null)
                {
                    if (current.Length != AuditChain.KeySize)
                    {
                        throw new PersistenceException(
                            $"The secret '{ChainKeySecretName}' does not hold a {AuditChain.KeySize}-byte audit chain key.");
                    }

                    current.CopyTo(key, 0);
                    return current;
                }

                var fresh = RandomNumberGenerator.GetBytes(AuditChain.KeySize);
                fresh.CopyTo(key, 0);
                return fresh;
            });
            _key = key;
            return key;
        }
    }

    private static void Validate(AuditEntry entry, string? detail)
    {
        var errors = new List<ValidationError>();
        if (!DiagnosticCode.IsValid(entry.Action) || entry.Action.Length > AuditLimits.MaxActionLength)
        {
            errors.Add(new ValidationError("action", ValidationCodes.InvalidFormat));
        }

        if (entry.Actor is null || string.IsNullOrWhiteSpace(entry.Actor.Name))
        {
            errors.Add(new ValidationError("actor.name", ValidationCodes.Required));
        }
        else
        {
            Settings.Validation.MaxLength(errors, "actor.name", entry.Actor.Name, AuditLimits.MaxActorLength);
            Settings.Validation.MaxLength(errors, "actor.id", entry.Actor.Id, AuditLimits.MaxActorLength);
        }

        if (!Enum.IsDefined(entry.Outcome))
        {
            errors.Add(new ValidationError("outcome", ValidationCodes.InvalidFormat));
        }

        Settings.Validation.MaxLength(errors, "targetType", entry.TargetType, AuditLimits.MaxTargetLength);
        Settings.Validation.MaxLength(errors, "targetId", entry.TargetId, AuditLimits.MaxTargetLength);
        Settings.Validation.MaxLength(errors, "sourceAddress", entry.SourceAddress, AuditLimits.MaxSourceAddressLength);
        Settings.Validation.MaxLength(errors, "detail", detail, AuditLimits.MaxDetailLength);
        Settings.Validation.ThrowIfAny(errors);
    }

    private static AuditRecord ToRecord(AuditRecordEntity entity)
        => new(
            entity.Sequence,
            entity.OccurredUtc,
            new AuditActor(entity.ActorId, entity.ActorName),
            entity.Action,
            entity.TargetType,
            entity.TargetId,
            RunHistoryMapping.Parse<AuditOutcome>(entity.Outcome),
            entity.Detail,
            entity.SourceAddress);

    private static IQueryable<AuditRecordEntity> Filter(IQueryable<AuditRecordEntity> records, AuditQuery query)
    {
        if (query.FromUtc is { } from)
        {
            records = records.Where(a => a.OccurredUtc >= from);
        }

        if (query.ToUtc is { } to)
        {
            records = records.Where(a => a.OccurredUtc < to);
        }

        if (query.ActorName is { } actorName)
        {
            records = records.Where(a => a.ActorName == actorName);
        }

        if (query.ActorId is { } actorId)
        {
            records = records.Where(a => a.ActorId == actorId);
        }

        if (query.Action is { } action)
        {
            records = records.Where(a => a.Action == action);
        }

        if (query.TargetType is { } targetType)
        {
            records = records.Where(a => a.TargetType == targetType);
        }

        if (query.TargetId is { } targetId)
        {
            records = records.Where(a => a.TargetId == targetId);
        }

        if (query.Outcome is { } outcome)
        {
            var outcomeName = RunHistoryMapping.Name(outcome);
            records = records.Where(a => a.Outcome == outcomeName);
        }

        if (query.ActionPrefix is { } prefix)
        {
            if (prefix.Length == 0 || prefix.Any(ch => ch is not (>= 'a' and <= 'z' or >= '0' and <= '9' or '-' or '.')))
            {
                throw new ArgumentException("An action prefix consists of a-z, 0-9, '-' and '.'.", nameof(query));
            }

            var pattern = prefix + "%";
            records = records.Where(a => EF.Functions.Like(a.Action, pattern));
        }

        return records;
    }
}
