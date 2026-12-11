using Laganor.Core.Identity;
using Laganor.Persistence.Storage;
using Microsoft.EntityFrameworkCore;

namespace Laganor.Persistence.Identity;

public sealed class ApiTokenStore : IApiTokenStore
{
    private readonly IDbContextFactory<LaganorDbContext> _contexts;
    private readonly TimeProvider _time;

    public ApiTokenStore(IDbContextFactory<LaganorDbContext> contexts, TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(contexts);
        ArgumentNullException.ThrowIfNull(time);

        _contexts = contexts;
        _time = time;
    }

    public Task<StoredApiToken> CreateAsync(NewApiToken token, byte[] tokenHash, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(token);
        ArgumentNullException.ThrowIfNull(tokenHash);
        if (tokenHash.Length != IdentityLimits.TokenHashLength)
        {
            throw new ArgumentException("A token hash is 32 bytes.", nameof(tokenHash));
        }

        var errors = new List<ValidationError>();
        var name = token.Name?.Trim() ?? "";
        if (name.Length == 0 || name.Length > IdentityLimits.MaxTokenNameLength || name.Any(char.IsControl))
        {
            errors.Add(new ValidationError("name", ValidationCodes.InvalidFormat));
        }

        if (!Enum.IsDefined(token.Role))
        {
            errors.Add(new ValidationError("role", ValidationCodes.InvalidFormat));
        }

        var now = UtcMillisecondsConverter.Truncate(_time.GetUtcNow());
        if (token.ExpiresUtc is { } expires && expires <= now)
        {
            errors.Add(new ValidationError("expiresUtc", ValidationCodes.OutOfRange));
        }

        Settings.Validation.ThrowIfAny(errors);

        return Use(async db =>
        {
            var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            await using (transaction.ConfigureAwait(false))
            {
                var count = await db.ApiTokens.CountAsync(t => t.UserId == token.UserId && t.RevokedUtc == null, cancellationToken)
                    .ConfigureAwait(false);
                if (count >= IdentityLimits.MaxTokensPerUser)
                {
                    throw new PersistenceException(
                        IdentityErrors.TooManyTokens,
                        $"A user can have at most {IdentityLimits.MaxTokensPerUser} active API tokens.");
                }

                var entity = new ApiTokenEntity
                {
                    Id = SecureTokens.NewId(),
                    UserId = token.UserId,
                    Name = name,
                    TokenPrefix = token.DisplayPrefix,
                    TokenHash = [.. tokenHash],
                    Role = token.Role.Name(),
                    CreatedUtc = now,
                    ExpiresUtc = token.ExpiresUtc is { } value ? UtcMillisecondsConverter.Truncate(value) : null,
                };
                db.ApiTokens.Add(entity);
                await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
                await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
                return ToToken(entity);
            }
        }, cancellationToken);
    }

    public Task<StoredApiToken?> FindByTokenHashAsync(byte[] tokenHash, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(tokenHash);
        return Use(async db =>
        {
            var row = await db.ApiTokens.AsNoTracking().SingleOrDefaultAsync(t => t.TokenHash == tokenHash, cancellationToken).ConfigureAwait(false);
            return row is null ? null : ToToken(row);
        }, cancellationToken);
    }

    public Task<StoredApiToken?> GetAsync(string id, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(id);
        return Use(async db =>
        {
            var row = await db.ApiTokens.AsNoTracking().SingleOrDefaultAsync(t => t.Id == id, cancellationToken).ConfigureAwait(false);
            return row is null ? null : ToToken(row);
        }, cancellationToken);
    }

    public Task<IReadOnlyList<StoredApiToken>> ListForUserAsync(string userId, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(userId);
        return Use<IReadOnlyList<StoredApiToken>>(async db =>
        {
            var rows = await db.ApiTokens.AsNoTracking()
                .Where(t => t.UserId == userId)
                .OrderByDescending(t => t.CreatedUtc)
                .ThenBy(t => t.Id)
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);
            return [.. rows.Select(ToToken)];
        }, cancellationToken);
    }

    public Task<Page<StoredApiToken>> ListAsync(int offset, int limit, CancellationToken cancellationToken = default)
    {
        Paging.Validate(offset, limit);
        return Use(async db =>
        {
            var total = await db.ApiTokens.CountAsync(cancellationToken).ConfigureAwait(false);
            var rows = await db.ApiTokens.AsNoTracking()
                .OrderByDescending(t => t.CreatedUtc)
                .ThenBy(t => t.Id)
                .Skip(offset)
                .Take(limit)
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);
            return new Page<StoredApiToken>([.. rows.Select(ToToken)], offset, limit, total);
        }, cancellationToken);
    }

    public async Task<bool> RevokeAsync(string id, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(id);
        var now = UtcMillisecondsConverter.Truncate(_time.GetUtcNow());
        var changed = await Use(
                db => db.ApiTokens.Where(t => t.Id == id && t.RevokedUtc == null)
                    .ExecuteUpdateAsync(s => s.SetProperty(t => t.RevokedUtc, now), cancellationToken),
                cancellationToken)
            .ConfigureAwait(false);
        return changed > 0;
    }

    public Task TouchAsync(string id, DateTimeOffset usedUtc, string? address, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(id);
        var used = UtcMillisecondsConverter.Truncate(usedUtc);
        var trimmed = address is { Length: > IdentityLimits.MaxAddressLength } ? address[..IdentityLimits.MaxAddressLength] : address;
        return Use(
            db => db.ApiTokens.Where(t => t.Id == id)
                .ExecuteUpdateAsync(
                    s => s.SetProperty(t => t.LastUsedUtc, used).SetProperty(t => t.LastUsedAddress, trimmed),
                    cancellationToken),
            cancellationToken);
    }

    private static StoredApiToken ToToken(ApiTokenEntity entity)
        => new(
            entity.Id,
            entity.UserId,
            entity.Name,
            entity.TokenPrefix,
            UserRoles.Parse(entity.Role),
            entity.CreatedUtc,
            entity.ExpiresUtc,
            entity.LastUsedUtc,
            entity.LastUsedAddress,
            entity.RevokedUtc);

    private Task<T> Use<T>(Func<LaganorDbContext, Task<T>> operation, CancellationToken cancellationToken)
        => DbErrors.Guard(async () =>
        {
            var db = await _contexts.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
            await using (db.ConfigureAwait(false))
            {
                return await operation(db).ConfigureAwait(false);
            }
        });
}
