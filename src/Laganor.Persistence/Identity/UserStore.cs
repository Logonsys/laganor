using Laganor.Core.Identity;
using Laganor.Persistence.Configuration;
using Laganor.Persistence.Storage;
using Microsoft.EntityFrameworkCore;

namespace Laganor.Persistence.Identity;

public sealed class UserStore : IUserStore
{
    private static readonly string _administrator = UserRole.Administrator.Name();

    private readonly IDbContextFactory<LaganorDbContext> _contexts;
    private readonly DatabaseOptionsMonitor _options;
    private readonly TimeProvider _time;

    public UserStore(IDbContextFactory<LaganorDbContext> contexts, DatabaseOptionsMonitor options, TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(contexts);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(time);

        _contexts = contexts;
        _options = options;
        _time = time;
    }

    public Task<bool> AnyEnabledAdministratorAsync(CancellationToken cancellationToken = default)
        => ReadAsync(db => db.Users.AnyAsync(u => u.Role == _administrator && u.Enabled, cancellationToken), cancellationToken);

    public async Task<StoredUser?> GetAsync(string id, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(id);
        var row = await ReadAsync(db => db.Users.AsNoTracking().SingleOrDefaultAsync(u => u.Id == id, cancellationToken), cancellationToken)
            .ConfigureAwait(false);
        return row is null ? null : ToUser(row);
    }

    public async Task<UserCredential?> GetCredentialAsync(string id, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(id);
        var row = await ReadAsync(db => db.Users.AsNoTracking().SingleOrDefaultAsync(u => u.Id == id, cancellationToken), cancellationToken)
            .ConfigureAwait(false);
        return row is null ? null : new UserCredential(ToUser(row), row.PasswordHash);
    }

    public async Task<UserCredential?> FindCredentialByNameAsync(string userName, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(userName);
        if (userName.Length > UserNames.MaxLength * 2)
        {
            return null;
        }

        var normalized = UserNames.Normalize(userName);
        var row = await ReadAsync(
                db => db.Users.AsNoTracking().SingleOrDefaultAsync(u => u.NormalizedUserName == normalized, cancellationToken),
                cancellationToken)
            .ConfigureAwait(false);
        return row is null ? null : new UserCredential(ToUser(row), row.PasswordHash);
    }

    public Task<Page<StoredUser>> ListAsync(int offset, int limit, CancellationToken cancellationToken = default)
    {
        Paging.Validate(offset, limit);
        return ReadAsync(async db =>
        {
            var total = await db.Users.CountAsync(cancellationToken).ConfigureAwait(false);
            var rows = await db.Users.AsNoTracking()
                .OrderBy(u => u.NormalizedUserName)
                .Skip(offset)
                .Take(limit)
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);
            return new Page<StoredUser>([.. rows.Select(ToUser)], offset, limit, total);
        }, cancellationToken);
    }

    public Task<StoredUser> CreateAsync(NewUser user, string passwordHash, CancellationToken cancellationToken = default)
        => InsertAsync(user, passwordHash, requireNoAdministrator: false, cancellationToken);

    public Task<StoredUser> CreateFirstAdministratorAsync(NewUser user, string passwordHash, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(user);
        if (user.Role != UserRole.Administrator || !user.Enabled)
        {
            throw new ArgumentException("The first user must be an enabled administrator.", nameof(user));
        }

        return InsertAsync(user, passwordHash, requireNoAdministrator: true, cancellationToken);
    }

    public Task<StoredUser> UpdateDisplayNameAsync(string id, string? displayName, long expectedVersion, CancellationToken cancellationToken = default)
    {
        var errors = new List<ValidationError>();
        if (!UserNames.IsValidDisplayName(displayName))
        {
            errors.Add(new ValidationError("displayName", IdentityCodes.DisplayNameInvalid));
        }

        Settings.Validation.ThrowIfAny(errors);
        return MutateAsync(id, expectedVersion, guardLastAdministrator: false, (entity, _) => entity.DisplayName = displayName?.Trim() ?? "", cancellationToken);
    }

    public Task<StoredUser> SetRoleAsync(string id, UserRole role, long expectedVersion, CancellationToken cancellationToken = default)
    {
        if (!Enum.IsDefined(role))
        {
            throw new ArgumentOutOfRangeException(nameof(role));
        }

        return MutateAsync(id, expectedVersion, guardLastAdministrator: role != UserRole.Administrator, (entity, _) => entity.Role = role.Name(), cancellationToken);
    }

    public Task<StoredUser> SetEnabledAsync(string id, bool enabled, long expectedVersion, CancellationToken cancellationToken = default)
        => MutateAsync(id, expectedVersion, guardLastAdministrator: !enabled, (entity, _) => entity.Enabled = enabled, cancellationToken);

    public Task DeleteAsync(string id, long expectedVersion, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(id);
        return WriteAsync(async db =>
        {
            var entity = await LoadForWriteAsync(db, id, expectedVersion, cancellationToken).ConfigureAwait(false);
            await GuardLastAdministratorAsync(db, entity, cancellationToken).ConfigureAwait(false);
            db.Users.Remove(entity);
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            return true;
        }, cancellationToken);
    }

    public Task<StoredUser> SetPasswordAsync(string id, string passwordHash, long? expectedVersion, CancellationToken cancellationToken = default)
        => SetPasswordAsync(id, passwordHash, expectedVersion, changeRequired: false, cancellationToken);

    public Task<StoredUser> SetPasswordAsync(string id, string passwordHash, long? expectedVersion, bool changeRequired, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(passwordHash);
        return MutateAsync(id, expectedVersion, guardLastAdministrator: false, (entity, now) =>
        {
            entity.PasswordHash = passwordHash;
            entity.PasswordChangedUtc = now;
            entity.FailedSignInCount = 0;
            entity.LockoutUntilUtc = null;
            entity.PasswordChangeRequired = changeRequired;
        }, cancellationToken);
    }

    public Task RehashPasswordAsync(string id, string expectedCurrentHash, string passwordHash, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(id);
        ArgumentNullException.ThrowIfNull(expectedCurrentHash);
        ArgumentException.ThrowIfNullOrWhiteSpace(passwordHash);
        return WriteAsync(
            db => db.Users
                .Where(u => u.Id == id && u.PasswordHash == expectedCurrentHash)
                .ExecuteUpdateAsync(s => s.SetProperty(u => u.PasswordHash, passwordHash), cancellationToken),
            cancellationToken);
    }

    public Task<StoredUser> UnlockAsync(string id, long expectedVersion, CancellationToken cancellationToken = default)
        => MutateAsync(id, expectedVersion, guardLastAdministrator: false, (entity, _) =>
        {
            entity.FailedSignInCount = 0;
            entity.LockoutUntilUtc = null;
        }, cancellationToken);

    public Task<StoredUser> SetLanguageAsync(string id, string? language, CancellationToken cancellationToken = default)
    {
        if (!UserLanguages.IsValid(language))
        {
            Settings.Validation.ThrowIfAny([new ValidationError("language", ValidationCodes.InvalidFormat)]);
        }

        return MutateAsync(id, null, guardLastAdministrator: false, (entity, _) => entity.Language = language, cancellationToken);
    }

    public Task<StoredUser> RecordSignInSuccessAsync(string id, CancellationToken cancellationToken = default)
        => RecordSignInSuccessAsync(id, null, cancellationToken);

    public Task<StoredUser> RecordSignInSuccessAsync(string id, string? address, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(id);
        return WriteAsync(async db =>
        {
            var entity = await db.Users.SingleOrDefaultAsync(u => u.Id == id, cancellationToken).ConfigureAwait(false)
                ?? throw NotFound(id);
            entity.LastSignInUtc = Now();
            entity.LastSignInAddress = address is { Length: > IdentityLimits.MaxAddressLength } ? address[..IdentityLimits.MaxAddressLength] : address;
            entity.FailedSignInCount = 0;
            entity.LockoutUntilUtc = null;
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            return ToUser(entity);
        }, cancellationToken);
    }

    public Task<SignInFailure> RecordSignInFailureAsync(string id, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(id);
        var policy = _options.CurrentValue.Security;
        return WriteAsync(async db =>
        {
            var entity = await db.Users.SingleOrDefaultAsync(u => u.Id == id, cancellationToken).ConfigureAwait(false)
                ?? throw NotFound(id);
            var now = Now();
            var wasLocked = entity.LockoutUntilUtc is { } until && until > now;
            entity.FailedSignInCount = Math.Min(entity.FailedSignInCount + 1, int.MaxValue - 1);
            var lockedNow = false;
            if (!wasLocked && policy.LockoutFor(entity.FailedSignInCount) is { } duration && entity.FailedSignInCount % Math.Max(1, policy.LockoutThreshold) == 0)
            {
                entity.LockoutUntilUtc = now + duration;
                lockedNow = true;
            }

            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            return new SignInFailure(entity.FailedSignInCount, entity.LockoutUntilUtc, lockedNow);
        }, cancellationToken);
    }

    internal static StoredUser ToUser(UserEntity entity)
        => new(
            entity.Id,
            entity.UserName,
            entity.DisplayName,
            UserRoles.Parse(entity.Role),
            entity.Enabled,
            entity.CreatedUtc,
            entity.UpdatedUtc,
            entity.PasswordChangedUtc,
            entity.LastSignInUtc,
            entity.FailedSignInCount,
            entity.LockoutUntilUtc,
            entity.Version)
        {
            Language = entity.Language,
            SecondFactorEnabledUtc = entity.SecondFactorEnabledUtc,
            ConsoleSignIn = entity.ConsoleSignIn,
            PasswordChangeRequired = entity.PasswordChangeRequired,
            LastSignInAddress = entity.LastSignInAddress,
            ExternalIssuer = entity.ExternalIssuer,
        };

    public async Task<StoredUser?> FindByExternalAsync(ExternalIdentity identity, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(identity);
        var row = await ReadAsync(
                db => db.Users.AsNoTracking().SingleOrDefaultAsync(u => u.ExternalIssuer == identity.Issuer && u.ExternalSubject == identity.Subject, cancellationToken),
                cancellationToken)
            .ConfigureAwait(false);
        return row is null ? null : ToUser(row);
    }

    public Task<StoredUser> CreateExternalAsync(NewUser user, ExternalIdentity identity, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(identity);
        if (identity.Issuer.Length is 0 or > IdentityLimits.MaxExternalIssuerLength || identity.Subject.Length is 0 or > IdentityLimits.MaxExternalSubjectLength)
        {
            throw new PersistenceValidationException([new ValidationError("externalIdentity", ValidationCodes.InvalidFormat)]);
        }

        return InsertAsync(user, "", requireNoAdministrator: false, cancellationToken, identity);
    }

    public Task<StoredUser> UpdateFromProviderAsync(string id, string displayName, UserRole? role, CancellationToken cancellationToken = default)
    {
        var name = !string.IsNullOrWhiteSpace(displayName) && UserNames.IsValidDisplayName(displayName) ? displayName.Trim() : null;
        return MutateAsync(
            id,
            null,
            guardLastAdministrator: role is { } demoted && demoted != UserRole.Administrator,
            (entity, _) =>
            {
                if (name is not null)
                {
                    entity.DisplayName = name;
                }

                if (role is { } changed)
                {
                    entity.Role = changed.Name();
                }
            },
            cancellationToken);
    }

    private Task<StoredUser> InsertAsync(NewUser user, string passwordHash, bool requireNoAdministrator, CancellationToken cancellationToken, ExternalIdentity? external = null)
    {
        ArgumentNullException.ThrowIfNull(user);
        if (external is null)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(passwordHash);
        }
        Validate(user);

        return WriteAsync(async db =>
        {
            if (requireNoAdministrator
                && await db.Users.AnyAsync(u => u.Role == _administrator && u.Enabled, cancellationToken).ConfigureAwait(false))
            {
                throw new PersistenceException(IdentityErrors.SetupAlreadyCompleted, "An administrator already exists; setup is complete.");
            }

            var normalized = UserNames.Normalize(user.UserName);
            if (await db.Users.AnyAsync(u => u.NormalizedUserName == normalized, cancellationToken).ConfigureAwait(false))
            {
                throw UserNameTaken();
            }

            var now = Now();
            var entity = new UserEntity
            {
                Id = Core.Identity.SecureTokens.NewId(),
                UserName = user.UserName,
                NormalizedUserName = normalized,
                DisplayName = user.DisplayName?.Trim() ?? "",
                Role = user.Role.Name(),
                Enabled = user.Enabled,
                PasswordHash = passwordHash,
                CreatedUtc = now,
                UpdatedUtc = now,
                PasswordChangedUtc = external is null ? now : null,
                ConsoleSignIn = user.ConsoleSignIn,
                PasswordChangeRequired = external is null && user.ConsoleSignIn && user.PasswordChangeRequired,
                ExternalIssuer = external?.Issuer,
                ExternalSubject = external?.Subject,
                Version = 1,
            };
            db.Users.Add(entity);
            try
            {
                await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (DbUpdateException ex) when (DbErrors.IsUniqueViolationOn(ex, LaganorDbContext.UsersTable, "normalized_user_name"))
            {
                throw UserNameTaken(ex);
            }

            return ToUser(entity);
        }, cancellationToken);
    }

    private Task<StoredUser> MutateAsync(
        string id,
        long? expectedVersion,
        bool guardLastAdministrator,
        Action<UserEntity, DateTimeOffset> change,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(id);
        return WriteAsync(async db =>
        {
            var entity = await LoadForWriteAsync(db, id, expectedVersion, cancellationToken).ConfigureAwait(false);
            var now = Now();
            change(entity, now);
            if (guardLastAdministrator)
            {
                await GuardLastAdministratorAsync(db, entity, cancellationToken).ConfigureAwait(false);
            }

            entity.UpdatedUtc = now;
            entity.Version++;
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            return ToUser(entity);
        }, cancellationToken);
    }

    private static async Task<UserEntity> LoadForWriteAsync(LaganorDbContext db, string id, long? expectedVersion, CancellationToken cancellationToken)
    {
        var entity = await db.Users.SingleOrDefaultAsync(u => u.Id == id, cancellationToken).ConfigureAwait(false)
            ?? throw NotFound(id);
        if (expectedVersion is { } expected && entity.Version != expected)
        {
            throw new PersistenceException(
                PersistenceErrors.ConcurrencyConflict,
                $"User '{id}' was changed by someone else (expected version {expected}, found {entity.Version}).");
        }

        return entity;
    }

    private static async Task GuardLastAdministratorAsync(LaganorDbContext db, UserEntity entity, CancellationToken cancellationToken)
    {
        var original = db.Entry(entity).OriginalValues;
        var wasEnabledAdministrator = original.GetValue<string>(nameof(UserEntity.Role)) == _administrator
                                      && original.GetValue<bool>(nameof(UserEntity.Enabled));
        if (!wasEnabledAdministrator)
        {
            return;
        }

        var id = entity.Id;
        var others = await db.Users.CountAsync(u => u.Id != id && u.Role == _administrator && u.Enabled, cancellationToken)
            .ConfigureAwait(false);
        if (others == 0)
        {
            throw new PersistenceException(
                IdentityErrors.LastAdministrator,
                "The last enabled administrator cannot be deleted, disabled or given another role.");
        }
    }

    private static void Validate(NewUser user)
    {
        var errors = new List<ValidationError>();
        if (!UserNames.IsValid(user.UserName))
        {
            errors.Add(new ValidationError("userName", IdentityCodes.UserNameInvalid));
        }

        if (!UserNames.IsValidDisplayName(user.DisplayName))
        {
            errors.Add(new ValidationError("displayName", IdentityCodes.DisplayNameInvalid));
        }

        if (!Enum.IsDefined(user.Role))
        {
            errors.Add(new ValidationError("role", ValidationCodes.InvalidFormat));
        }

        Settings.Validation.ThrowIfAny(errors);
    }

    private DateTimeOffset Now() => UtcMillisecondsConverter.Truncate(_time.GetUtcNow());

    private Task<T> ReadAsync<T>(Func<LaganorDbContext, Task<T>> read, CancellationToken cancellationToken)
        => DbErrors.Guard(async () =>
        {
            var db = await _contexts.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
            await using (db.ConfigureAwait(false))
            {
                return await read(db).ConfigureAwait(false);
            }
        });

    private Task<T> WriteAsync<T>(Func<LaganorDbContext, Task<T>> write, CancellationToken cancellationToken)
        => DbErrors.Guard(async () =>
        {
            var db = await _contexts.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
            await using (db.ConfigureAwait(false))
            {
                var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
                await using (transaction.ConfigureAwait(false))
                {
                    var result = await write(db).ConfigureAwait(false);
                    await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
                    return result;
                }
            }
        });

    private static PersistenceException NotFound(string id)
        => new(PersistenceErrors.NotFound, $"User '{id}' does not exist.");

    private static PersistenceException UserNameTaken(Exception? inner = null)
        => new(IdentityErrors.UserNameTaken, "Another user already has this user name.", inner);
}
