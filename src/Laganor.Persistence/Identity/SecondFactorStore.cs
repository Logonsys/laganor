using Laganor.Persistence.Storage;
using Microsoft.EntityFrameworkCore;

namespace Laganor.Persistence.Identity;

public sealed class SecondFactorStore : ISecondFactorStore
{
    private readonly IDbContextFactory<LaganorDbContext> _contexts;
    private readonly TimeProvider _time;

    public SecondFactorStore(IDbContextFactory<LaganorDbContext> contexts, TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(contexts);
        ArgumentNullException.ThrowIfNull(time);
        _contexts = contexts;
        _time = time;
    }

    public Task<SecondFactorState> GetAsync(string userId, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(userId);
        return RunAsync(async db =>
        {
            var user = await db.Users.AsNoTracking().SingleOrDefaultAsync(u => u.Id == userId, cancellationToken).ConfigureAwait(false)
                ?? throw NotFound(userId);
            var remaining = await db.RecoveryCodes.CountAsync(r => r.UserId == userId && r.UsedUtc == null, cancellationToken).ConfigureAwait(false);
            return new SecondFactorState(user.SecondFactorEnabledUtc is not null, user.SecondFactorEnabledUtc, user.SecondFactorLastStep, remaining);
        }, transaction: false, cancellationToken);
    }

    public Task<StoredUser> EnableAsync(string userId, long acceptedStep, IReadOnlyList<byte[]> recoveryCodeHashes, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(userId);
        ArgumentNullException.ThrowIfNull(recoveryCodeHashes);
        return RunAsync(async db =>
        {
            var user = await db.Users.SingleOrDefaultAsync(u => u.Id == userId, cancellationToken).ConfigureAwait(false)
                ?? throw NotFound(userId);
            var now = Now();
            await db.RecoveryCodes.Where(r => r.UserId == userId).ExecuteDeleteAsync(cancellationToken).ConfigureAwait(false);
            foreach (var hash in recoveryCodeHashes)
            {
                db.RecoveryCodes.Add(new RecoveryCodeEntity { UserId = userId, CodeHash = hash, CreatedUtc = now });
            }

            user.SecondFactorEnabledUtc = now;
            user.SecondFactorLastStep = acceptedStep;
            user.UpdatedUtc = now;
            user.Version++;
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            return UserStore.ToUser(user);
        }, transaction: true, cancellationToken);
    }

    public Task<StoredUser> DisableAsync(string userId, long? expectedVersion, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(userId);
        return RunAsync(async db =>
        {
            var user = await db.Users.SingleOrDefaultAsync(u => u.Id == userId, cancellationToken).ConfigureAwait(false)
                ?? throw NotFound(userId);
            if (expectedVersion is { } expected && user.Version != expected)
            {
                throw new PersistenceException(
                    PersistenceErrors.ConcurrencyConflict,
                    $"User '{userId}' was changed by someone else (expected version {expected}, found {user.Version}).");
            }

            await db.RecoveryCodes.Where(r => r.UserId == userId).ExecuteDeleteAsync(cancellationToken).ConfigureAwait(false);
            user.SecondFactorEnabledUtc = null;
            user.SecondFactorLastStep = null;
            user.UpdatedUtc = Now();
            user.Version++;
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            return UserStore.ToUser(user);
        }, transaction: true, cancellationToken);
    }

    public Task<bool> AcceptStepAsync(string userId, long timeStep, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(userId);
        return RunAsync(async db =>
        {
            var changed = await db.Users
                .Where(u => u.Id == userId && u.SecondFactorEnabledUtc != null && (u.SecondFactorLastStep == null || u.SecondFactorLastStep < timeStep))
                .ExecuteUpdateAsync(s => s.SetProperty(u => u.SecondFactorLastStep, timeStep), cancellationToken)
                .ConfigureAwait(false);
            return changed == 1;
        }, transaction: true, cancellationToken);
    }

    public Task<bool> UseRecoveryCodeAsync(string userId, byte[] codeHash, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(userId);
        ArgumentNullException.ThrowIfNull(codeHash);
        var now = Now();
        return RunAsync(async db =>
        {
            var changed = await db.RecoveryCodes
                .Where(r => r.UserId == userId && r.CodeHash == codeHash && r.UsedUtc == null)
                .ExecuteUpdateAsync(s => s.SetProperty(r => r.UsedUtc, now), cancellationToken)
                .ConfigureAwait(false);
            return changed == 1;
        }, transaction: true, cancellationToken);
    }

    private DateTimeOffset Now() => UtcMillisecondsConverter.Truncate(_time.GetUtcNow());

    private Task<T> RunAsync<T>(Func<LaganorDbContext, Task<T>> work, bool transaction, CancellationToken cancellationToken)
        => DbErrors.Guard(async () =>
        {
            var db = await _contexts.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
            await using (db.ConfigureAwait(false))
            {
                if (!transaction)
                {
                    return await work(db).ConfigureAwait(false);
                }

                var scope = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
                await using (scope.ConfigureAwait(false))
                {
                    var result = await work(db).ConfigureAwait(false);
                    await scope.CommitAsync(cancellationToken).ConfigureAwait(false);
                    return result;
                }
            }
        });

    private static PersistenceException NotFound(string id)
        => new(PersistenceErrors.NotFound, $"User '{id}' does not exist.");
}

public sealed class SetupStateStore : ISetupStateStore
{
    private const int RowId = 1;

    private readonly IDbContextFactory<LaganorDbContext> _contexts;
    private readonly TimeProvider _time;

    public SetupStateStore(IDbContextFactory<LaganorDbContext> contexts, TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(contexts);
        ArgumentNullException.ThrowIfNull(time);
        _contexts = contexts;
        _time = time;
    }

    public Task<SetupState> GetAsync(CancellationToken cancellationToken = default)
        => DbErrors.Guard(async () =>
        {
            var db = await _contexts.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
            await using (db.ConfigureAwait(false))
            {
                var row = await db.SetupState.AsNoTracking().SingleOrDefaultAsync(s => s.Id == RowId, cancellationToken).ConfigureAwait(false);
                return row is null ? SetupState.Initial : ToState(row);
            }
        });

    public Task<SetupState> SetEscrowSkippedAsync(bool skipped, string actor, long? expectedVersion, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(actor);
        return MutateAsync(expectedVersion, (row, now) =>
        {
            row.EscrowSkippedUtc = skipped ? now : null;
            row.EscrowSkippedBy = skipped ? actor : null;
        }, cancellationToken);
    }

    public Task<SetupState> ConfirmNetworkAsync(string actor, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(actor);
        return MutateAsync(null, (row, now) =>
        {
            row.NetworkConfirmedUtc = now;
            row.NetworkConfirmedBy = actor;
        }, cancellationToken);
    }

    public Task<SetupState> SetAuthenticatorRequestedAsync(bool requested, long? expectedVersion, CancellationToken cancellationToken = default)
        => MutateAsync(expectedVersion, (row, _) => row.AuthenticatorRequested = requested, cancellationToken);

    public Task<SetupState> FinishAsync(string actor, long? expectedVersion, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(actor);
        return MutateAsync(expectedVersion, (row, now) =>
        {
            if (row.FinishedUtc is not null)
            {
                throw new PersistenceException(IdentityErrors.SetupAlreadyFinished, "Setup has already been finished.");
            }

            row.FinishedUtc = now;
            row.FinishedBy = actor;
        }, cancellationToken);
    }

    private Task<SetupState> MutateAsync(long? expectedVersion, Action<SetupStateEntity, DateTimeOffset> change, CancellationToken cancellationToken)
        => DbErrors.Guard(async () =>
        {
            var db = await _contexts.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
            await using (db.ConfigureAwait(false))
            {
                var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
                await using (transaction.ConfigureAwait(false))
                {
                    var row = await db.SetupState.SingleOrDefaultAsync(s => s.Id == RowId, cancellationToken).ConfigureAwait(false);
                    var current = row?.Version ?? 0;
                    if (expectedVersion is { } expected && expected != current)
                    {
                        throw new PersistenceException(
                            PersistenceErrors.ConcurrencyConflict,
                            $"The setup state was changed by someone else (expected version {expected}, found {current}).");
                    }

                    if (row is null)
                    {
                        row = new SetupStateEntity { Id = RowId };
                        db.SetupState.Add(row);
                    }

                    change(row, UtcMillisecondsConverter.Truncate(_time.GetUtcNow()));
                    row.Version = current + 1;
                    await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
                    await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
                    return ToState(row);
                }
            }
        });

    private static SetupState ToState(SetupStateEntity row)
        => new(row.EscrowSkippedUtc, row.EscrowSkippedBy, row.NetworkConfirmedUtc, row.NetworkConfirmedBy, row.AuthenticatorRequested, row.FinishedUtc, row.FinishedBy, row.Version);
}
