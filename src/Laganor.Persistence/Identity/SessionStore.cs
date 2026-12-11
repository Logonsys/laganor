using Laganor.Core.Identity;
using Laganor.Persistence.Storage;
using Microsoft.EntityFrameworkCore;

namespace Laganor.Persistence.Identity;

public sealed class SessionStore : ISessionStore
{
    private readonly IDbContextFactory<LaganorDbContext> _contexts;
    private readonly TimeProvider _time;

    public SessionStore(IDbContextFactory<LaganorDbContext> contexts, TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(contexts);
        ArgumentNullException.ThrowIfNull(time);

        _contexts = contexts;
        _time = time;
    }

    public Task<StoredSession> CreateAsync(
        string userId,
        byte[] tokenHash,
        string? sourceAddress,
        string? userAgent,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(userId);
        ArgumentNullException.ThrowIfNull(tokenHash);
        if (tokenHash.Length != IdentityLimits.TokenHashLength)
        {
            throw new ArgumentException("A session token hash is 32 bytes.", nameof(tokenHash));
        }

        return Use(async db =>
        {
            var now = UtcMillisecondsConverter.Truncate(_time.GetUtcNow());
            var entity = new SessionEntity
            {
                Id = SecureTokens.NewId(),
                TokenHash = [.. tokenHash],
                UserId = userId,
                CreatedUtc = now,
                LastSeenUtc = now,
                SourceAddress = Truncate(sourceAddress, IdentityLimits.MaxAddressLength),
                UserAgent = Truncate(userAgent, IdentityLimits.MaxUserAgentLength),
            };
            db.Sessions.Add(entity);
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            return ToSession(entity);
        }, cancellationToken);
    }

    public Task<StoredSession?> FindByTokenHashAsync(byte[] tokenHash, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(tokenHash);
        return Use(async db =>
        {
            var row = await db.Sessions.AsNoTracking().SingleOrDefaultAsync(s => s.TokenHash == tokenHash, cancellationToken).ConfigureAwait(false);
            return row is null ? null : ToSession(row);
        }, cancellationToken);
    }

    public Task<StoredSession?> GetAsync(string id, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(id);
        return Use(async db =>
        {
            var row = await db.Sessions.AsNoTracking().SingleOrDefaultAsync(s => s.Id == id, cancellationToken).ConfigureAwait(false);
            return row is null ? null : ToSession(row);
        }, cancellationToken);
    }

    public Task TouchAsync(string id, DateTimeOffset seenUtc, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(id);
        var seen = UtcMillisecondsConverter.Truncate(seenUtc);
        return Use(
            db => db.Sessions.Where(s => s.Id == id && s.LastSeenUtc < seen)
                .ExecuteUpdateAsync(s => s.SetProperty(e => e.LastSeenUtc, seen), cancellationToken),
            cancellationToken);
    }

    public async Task<bool> DeleteAsync(string id, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(id);
        var deleted = await Use(db => db.Sessions.Where(s => s.Id == id).ExecuteDeleteAsync(cancellationToken), cancellationToken)
            .ConfigureAwait(false);
        return deleted > 0;
    }

    public Task<int> DeleteForUserAsync(string userId, string? exceptSessionId = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(userId);
        return Use(
            db => db.Sessions.Where(s => s.UserId == userId && (exceptSessionId == null || s.Id != exceptSessionId))
                .ExecuteDeleteAsync(cancellationToken),
            cancellationToken);
    }

    public Task<IReadOnlyList<StoredSession>> ListForUserAsync(string userId, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(userId);
        return Use<IReadOnlyList<StoredSession>>(async db =>
        {
            var rows = await db.Sessions.AsNoTracking()
                .Where(s => s.UserId == userId)
                .OrderByDescending(s => s.LastSeenUtc)
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);
            return [.. rows.Select(ToSession)];
        }, cancellationToken);
    }

    public Task<Page<StoredSession>> ListAsync(int offset, int limit, CancellationToken cancellationToken = default)
    {
        Paging.Validate(offset, limit);
        return Use(async db =>
        {
            var total = await db.Sessions.CountAsync(cancellationToken).ConfigureAwait(false);
            var rows = await db.Sessions.AsNoTracking()
                .OrderByDescending(s => s.LastSeenUtc)
                .ThenBy(s => s.Id)
                .Skip(offset)
                .Take(limit)
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);
            return new Page<StoredSession>([.. rows.Select(ToSession)], offset, limit, total);
        }, cancellationToken);
    }

    public Task<int> DeleteExpiredAsync(DateTimeOffset idleCutoffUtc, DateTimeOffset absoluteCutoffUtc, CancellationToken cancellationToken = default)
        => Use(
            db => db.Sessions.Where(s => s.LastSeenUtc < idleCutoffUtc || s.CreatedUtc < absoluteCutoffUtc)
                .ExecuteDeleteAsync(cancellationToken),
            cancellationToken);

    private static StoredSession ToSession(SessionEntity entity)
        => new(entity.Id, entity.UserId, entity.CreatedUtc, entity.LastSeenUtc, entity.SourceAddress, entity.UserAgent);

    private static string? Truncate(string? value, int max)
        => value is null ? null : value.Length <= max ? value : value[..max];

    private Task<T> Use<T>(Func<LaganorDbContext, Task<T>> operation, CancellationToken cancellationToken)
        => DbErrors.Guard(async () =>
        {
            var db = await _contexts.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
            await using (db.ConfigureAwait(false))
            {
                return await operation(db).ConfigureAwait(false);
            }
        });

    private Task Use(Func<LaganorDbContext, Task> operation, CancellationToken cancellationToken)
        => DbErrors.Guard(async () =>
        {
            var db = await _contexts.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
            await using (db.ConfigureAwait(false))
            {
                await operation(db).ConfigureAwait(false);
            }
        });
}
