using System.Security.Cryptography;
using Laganor.Core.Configuration;
using Laganor.Core.Identity;
using Laganor.Persistence.Identity;
using Laganor.Persistence.Settings;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Laganor.Persistence.Tests;

public sealed class IdentityStoreTests
{
    private const string Hash = "pbkdf2-sha512$1$1000$AAAAAAAAAAAAAAAAAAAAAA==$AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA=";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task TheFirstAdministratorCanBeCreatedOnlyOnce()
    {
        await using var database = await TestDatabase.CreateAsync();
        var users = Users(database);

        Assert.False(await users.AnyEnabledAdministratorAsync(Ct));
        var first = await users.CreateFirstAdministratorAsync(new NewUser("admin", "Admin", UserRole.Administrator), Hash, Ct);
        var ex = await Assert.ThrowsAsync<PersistenceException>(() => users.CreateFirstAdministratorAsync(new NewUser("second", null, UserRole.Administrator), Hash, Ct));

        Assert.True(await users.AnyEnabledAdministratorAsync(Ct));
        Assert.Equal(IdentityErrors.SetupAlreadyCompleted, ex.Code);
        Assert.Equal(1, first.Version);
        Assert.Equal(database.Time.GetUtcNow(), first.CreatedUtc);
    }

    [Fact]
    public async Task ConcurrentFirstAdministratorAttemptsCreateExactlyOne()
    {
        await using var database = await TestDatabase.CreateAsync();
        var users = Users(database);

        var attempts = await Task.WhenAll(Enumerable.Range(0, 6).Select(async i =>
        {
            try
            {
                await users.CreateFirstAdministratorAsync(new NewUser($"admin{i}", null, UserRole.Administrator), Hash, Ct);
                return true;
            }
            catch (PersistenceException ex) when (ex.Code == IdentityErrors.SetupAlreadyCompleted)
            {
                return false;
            }
        }));

        Assert.Equal(1, attempts.Count(a => a));
        Assert.Equal(1, database.Scalar("SELECT COUNT(*) FROM users"));
    }

    [Fact]
    public async Task UserNamesAreUniqueAfterNormalisation()
    {
        await using var database = await TestDatabase.CreateAsync();
        var users = Users(database);
        await users.CreateAsync(new NewUser("Operator", null, UserRole.Operator), Hash, Ct);

        var ex = await Assert.ThrowsAsync<PersistenceException>(() => users.CreateAsync(new NewUser("OPERATOR", null, UserRole.Viewer), Hash, Ct));
        var invalid = await Assert.ThrowsAsync<PersistenceValidationException>(() => users.CreateAsync(new NewUser("with space", null, UserRole.Viewer), Hash, Ct));

        Assert.Equal(IdentityErrors.UserNameTaken, ex.Code);
        Assert.Equal("userName", Assert.Single(invalid.Errors).Field);
        Assert.NotNull(await users.FindCredentialByNameAsync("operator", Ct));
    }

    [Fact]
    public async Task TheLastEnabledAdministratorIsProtectedAgainstEveryRemovalPath()
    {
        await using var database = await TestDatabase.CreateAsync();
        var users = Users(database);
        var admin = await users.CreateFirstAdministratorAsync(new NewUser("admin", null, UserRole.Administrator), Hash, Ct);
        var disabledAdmin = await users.CreateAsync(new NewUser("dormant", null, UserRole.Administrator, Enabled: false), Hash, Ct);

        var codes = new[]
        {
            (await Assert.ThrowsAsync<PersistenceException>(() => users.DeleteAsync(admin.Id, admin.Version, Ct))).Code,
            (await Assert.ThrowsAsync<PersistenceException>(() => users.SetEnabledAsync(admin.Id, false, admin.Version, Ct))).Code,
            (await Assert.ThrowsAsync<PersistenceException>(() => users.SetRoleAsync(admin.Id, UserRole.Operator, admin.Version, Ct))).Code,
        };
        await users.SetRoleAsync(disabledAdmin.Id, UserRole.Viewer, disabledAdmin.Version, Ct);

        Assert.All(codes, c => Assert.Equal(IdentityErrors.LastAdministrator, c));
        var unchanged = await users.GetAsync(admin.Id, Ct);
        Assert.Equal(UserRole.Administrator, unchanged!.Role);
        Assert.True(unchanged.Enabled);
        Assert.Equal(admin.Version, unchanged.Version);
    }

    [Fact]
    public async Task TwoAdministratorsDemotingEachOtherConcurrentlyLeaveOne()
    {
        await using var database = await TestDatabase.CreateAsync();
        var users = Users(database);
        var first = await users.CreateFirstAdministratorAsync(new NewUser("first", null, UserRole.Administrator), Hash, Ct);
        var second = await users.CreateAsync(new NewUser("second", null, UserRole.Administrator), Hash, Ct);

        var results = await Task.WhenAll(
            Attempt(() => users.SetRoleAsync(first.Id, UserRole.Viewer, first.Version, Ct)),
            Attempt(() => users.SetEnabledAsync(second.Id, false, second.Version, Ct)));

        Assert.Equal(1, results.Count(r => r));
        Assert.Equal(1, database.Scalar("SELECT COUNT(*) FROM users WHERE role = 'administrator' AND enabled = 1"));
    }

    [Fact]
    public async Task OptimisticConcurrencyAppliesToUserChanges()
    {
        await using var database = await TestDatabase.CreateAsync();
        var users = Users(database);
        var user = await users.CreateAsync(new NewUser("paula", null, UserRole.Viewer), Hash, Ct);

        var updated = await users.UpdateDisplayNameAsync(user.Id, " Paula ", user.Version, Ct);
        var ex = await Assert.ThrowsAsync<PersistenceException>(() => users.UpdateDisplayNameAsync(user.Id, "Again", user.Version, Ct));
        var missing = await Assert.ThrowsAsync<PersistenceException>(() => users.UnlockAsync("nope", 1, Ct));

        Assert.Equal("Paula", updated.DisplayName);
        Assert.Equal(2, updated.Version);
        Assert.Equal(PersistenceErrors.ConcurrencyConflict, ex.Code);
        Assert.Equal(PersistenceErrors.NotFound, missing.Code);
    }

    [Fact]
    public async Task FailuresLockProgressivelyAndSuccessOrResetClearsTheCounter()
    {
        await using var database = await TestDatabase.CreateAsync();
        var settings = database.Settings;
        await settings.UpdateAsync(SettingsSections.Security, new SecurityOptions { LockoutThreshold = 3, LockoutBaseSeconds = 30, LockoutMaxSeconds = 300 }, 0, Ct);
        var users = Users(database);
        var user = await users.CreateAsync(new NewUser("lars", null, UserRole.Viewer), Hash, Ct);

        var first = await users.RecordSignInFailureAsync(user.Id, Ct);
        await users.RecordSignInFailureAsync(user.Id, Ct);
        var locked = await users.RecordSignInFailureAsync(user.Id, Ct);
        database.Time.Advance(TimeSpan.FromSeconds(31));
        await users.RecordSignInFailureAsync(user.Id, Ct);
        await users.RecordSignInFailureAsync(user.Id, Ct);
        var lockedAgain = await users.RecordSignInFailureAsync(user.Id, Ct);
        var success = await users.RecordSignInSuccessAsync(user.Id, Ct);

        Assert.False(first.LockedNow);
        Assert.True(locked.LockedNow);
        Assert.Equal(database.Time.GetUtcNow().AddSeconds(-31).AddSeconds(30), locked.LockoutUntilUtc);
        Assert.True(lockedAgain.LockedNow);
        Assert.Equal(database.Time.GetUtcNow().AddSeconds(60), lockedAgain.LockoutUntilUtc);
        Assert.Equal(0, success.FailedSignInCount);
        Assert.Null(success.LockoutUntilUtc);
        Assert.Equal(database.Time.GetUtcNow(), success.LastSignInUtc);
    }

    [Fact]
    public async Task RehashOnlyReplacesTheHashItWasComputedFrom()
    {
        await using var database = await TestDatabase.CreateAsync();
        var users = Users(database);
        var user = await users.CreateAsync(new NewUser("rhea", null, UserRole.Viewer), Hash, Ct);
        await users.SetPasswordAsync(user.Id, "pbkdf2-sha512$1$2000$BBBB$CCCC", null, Ct);

        await users.RehashPasswordAsync(user.Id, Hash, "stale-rehash", Ct);

        Assert.Equal("pbkdf2-sha512$1$2000$BBBB$CCCC", (await users.GetCredentialAsync(user.Id, Ct))!.PasswordHash);
        Assert.DoesNotContain("pbkdf2", (await users.GetCredentialAsync(user.Id, Ct))!.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task SessionsAreFoundByHashTouchedListedAndDeletedWithTheirUser()
    {
        await using var database = await TestDatabase.CreateAsync();
        var users = Users(database);
        var sessions = database.Provider.GetRequiredService<ISessionStore>();
        var user = await users.CreateAsync(new NewUser("sam", null, UserRole.Viewer), Hash, Ct);
        var other = await users.CreateAsync(new NewUser("tom", null, UserRole.Viewer), Hash, Ct);
        var hash = RandomNumberGenerator.GetBytes(32);

        var created = await sessions.CreateAsync(user.Id, hash, "192.0.2.1", new string('a', 400), Ct);
        await sessions.CreateAsync(user.Id, RandomNumberGenerator.GetBytes(32), null, null, Ct);
        await sessions.CreateAsync(other.Id, RandomNumberGenerator.GetBytes(32), null, null, Ct);
        database.Time.Advance(TimeSpan.FromMinutes(5));
        await sessions.TouchAsync(created.Id, database.Time.GetUtcNow(), Ct);
        var found = await sessions.FindByTokenHashAsync(hash, Ct);
        var removedOthers = await sessions.DeleteForUserAsync(user.Id, created.Id, Ct);
        var current = await users.GetAsync(user.Id, Ct);
        await users.DeleteAsync(user.Id, current!.Version, Ct);

        Assert.Equal(database.Time.GetUtcNow(), found!.LastSeenUtc);
        Assert.Equal(256, found.UserAgent!.Length);
        Assert.Equal(1, removedOthers);
        Assert.Null(await sessions.FindByTokenHashAsync(hash, Ct));
        Assert.Single(await sessions.ListForUserAsync(other.Id, Ct));
    }

    [Fact]
    public async Task ExpiredSessionsArePruned()
    {
        await using var database = await TestDatabase.CreateAsync();
        var user = await Users(database).CreateAsync(new NewUser("pam", null, UserRole.Viewer), Hash, Ct);
        var sessions = database.Provider.GetRequiredService<ISessionStore>();
        await sessions.CreateAsync(user.Id, RandomNumberGenerator.GetBytes(32), null, null, Ct);
        database.Time.Advance(TimeSpan.FromHours(1));
        await sessions.CreateAsync(user.Id, RandomNumberGenerator.GetBytes(32), null, null, Ct);

        var pruned = await sessions.DeleteExpiredAsync(database.Time.GetUtcNow().AddMinutes(-30), database.Time.GetUtcNow().AddDays(-1), Ct);

        Assert.Equal(1, pruned);
        Assert.Single(await sessions.ListForUserAsync(user.Id, Ct));
    }

    [Fact]
    public async Task TokensStoreOnlyHashesExpireAndAreRevocable()
    {
        await using var database = await TestDatabase.CreateAsync();
        var user = await Users(database).CreateAsync(new NewUser("tia", null, UserRole.Operator), Hash, Ct);
        var tokens = database.Provider.GetRequiredService<IApiTokenStore>();
        var hash = RandomNumberGenerator.GetBytes(32);

        var created = await tokens.CreateAsync(new NewApiToken(user.Id, " ci ", UserRole.Viewer, database.Time.GetUtcNow().AddDays(1), "lgn_ABCDEFGH"), hash, Ct);
        var invalid = await Assert.ThrowsAsync<PersistenceValidationException>(() => tokens.CreateAsync(new NewApiToken(user.Id, "", UserRole.Viewer, database.Time.GetUtcNow().AddDays(-1), "lgn_x"), RandomNumberGenerator.GetBytes(32), Ct));
        await tokens.TouchAsync(created.Id, database.Time.GetUtcNow(), "198.51.100.7", Ct);
        var found = await tokens.FindByTokenHashAsync(hash, Ct);
        database.Time.Advance(TimeSpan.FromDays(2));
        var revoked = await tokens.RevokeAsync(created.Id, Ct);
        var twice = await tokens.RevokeAsync(created.Id, Ct);

        Assert.Equal("ci", created.Name);
        Assert.Equal(["name", "expiresUtc"], invalid.Errors.Select(e => e.Field));
        Assert.Equal("198.51.100.7", found!.LastUsedAddress);
        Assert.True(found.IsUsable(database.Time.GetUtcNow().AddDays(-2)));
        Assert.False(found.IsUsable(database.Time.GetUtcNow()));
        Assert.True(revoked);
        Assert.False(twice);
        Assert.NotNull((await tokens.GetAsync(created.Id, Ct))!.RevokedUtc);
        Assert.Equal(1, database.Scalar("SELECT COUNT(*) FROM api_tokens WHERE length(token_hash) = 32"));
    }

    [Fact]
    public async Task TheSecuritySectionIsValidated()
    {
        await using var database = await TestDatabase.CreateAsync();

        var ex = await Assert.ThrowsAsync<PersistenceValidationException>(() => database.Settings.UpdateAsync(
            SettingsSections.Security,
            new SecurityOptions { SessionIdleTimeoutMinutes = 0, SessionAbsoluteTimeoutMinutes = 1, LockoutThreshold = 1, LockoutBaseSeconds = 60, LockoutMaxSeconds = 10 },
            0,
            Ct));

        Assert.Equal(
            ["security.sessionIdleTimeoutMinutes", "security.sessionAbsoluteTimeoutMinutes", "security.lockoutThreshold", "security.lockoutMaxSeconds"],
            ex.Errors.Select(e => e.Field).Distinct());
    }

    private static IUserStore Users(TestDatabase database) => database.Provider.GetRequiredService<IUserStore>();

    private static async Task<bool> Attempt(Func<Task> action)
    {
        try
        {
            await action();
            return true;
        }
        catch (PersistenceException ex) when (ex.Code is IdentityErrors.LastAdministrator or PersistenceErrors.DatabaseBusy)
        {
            return false;
        }
    }
}
