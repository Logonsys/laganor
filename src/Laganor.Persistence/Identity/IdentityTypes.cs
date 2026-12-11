using Laganor.Core.Identity;

namespace Laganor.Persistence.Identity;

public static class IdentityErrors
{
    public const string UserNameTaken = "identity.user-name-taken";
    public const string LastAdministrator = "identity.last-administrator";
    public const string SetupAlreadyCompleted = "identity.setup-already-completed";
    public const string TooManyTokens = "identity.too-many-tokens";
    public const string SetupAlreadyFinished = "setup.already-finished";
}

public sealed record StoredUser(
    string Id,
    string UserName,
    string DisplayName,
    UserRole Role,
    bool Enabled,
    DateTimeOffset CreatedUtc,
    DateTimeOffset UpdatedUtc,
    DateTimeOffset? PasswordChangedUtc,
    DateTimeOffset? LastSignInUtc,
    int FailedSignInCount,
    DateTimeOffset? LockoutUntilUtc,
    long Version)
{
    public string? Language { get; init; }

    public DateTimeOffset? SecondFactorEnabledUtc { get; init; }

    public bool SecondFactorEnabled => SecondFactorEnabledUtc is not null;

    public bool ConsoleSignIn { get; init; } = true;

    public bool PasswordChangeRequired { get; init; }

    public string? LastSignInAddress { get; init; }

    public bool IsLockedOut(DateTimeOffset now) => LockoutUntilUtc is { } until && until > now;

    public string? ExternalIssuer { get; init; }

    public bool SignsInWithSso => ExternalIssuer is not null;
}

public sealed record ExternalIdentity(string Issuer, string Subject);

public static class UserLanguages
{
    public const string English = "en";
    public const string Turkish = "tr";

    public static IReadOnlyList<string> All { get; } = [English, Turkish];

    public static bool IsValid(string? language) => language is null || All.Contains(language, StringComparer.Ordinal);
}

public sealed record SecondFactorState(bool Enabled, DateTimeOffset? EnabledUtc, long? LastStep, int RecoveryCodesRemaining);

public interface ISecondFactorStore
{
    Task<SecondFactorState> GetAsync(string userId, CancellationToken cancellationToken = default);

    Task<StoredUser> EnableAsync(string userId, long acceptedStep, IReadOnlyList<byte[]> recoveryCodeHashes, CancellationToken cancellationToken = default);

    Task<StoredUser> DisableAsync(string userId, long? expectedVersion, CancellationToken cancellationToken = default);

    Task<bool> AcceptStepAsync(string userId, long timeStep, CancellationToken cancellationToken = default);

    Task<bool> UseRecoveryCodeAsync(string userId, byte[] codeHash, CancellationToken cancellationToken = default);
}

public sealed record SetupState(
    DateTimeOffset? EscrowSkippedUtc,
    string? EscrowSkippedBy,
    DateTimeOffset? NetworkConfirmedUtc,
    string? NetworkConfirmedBy,
    bool AuthenticatorRequested,
    DateTimeOffset? FinishedUtc,
    string? FinishedBy,
    long Version)
{
    public static SetupState Initial { get; } = new(null, null, null, null, false, null, null, 0);

    public bool EscrowSkipped => EscrowSkippedUtc is not null;

    public bool NetworkConfirmed => NetworkConfirmedUtc is not null;

    public bool Finished => FinishedUtc is not null;
}

public interface ISetupStateStore
{
    Task<SetupState> GetAsync(CancellationToken cancellationToken = default);

    Task<SetupState> SetEscrowSkippedAsync(bool skipped, string actor, long? expectedVersion, CancellationToken cancellationToken = default);

    Task<SetupState> ConfirmNetworkAsync(string actor, CancellationToken cancellationToken = default);

    Task<SetupState> SetAuthenticatorRequestedAsync(bool requested, long? expectedVersion, CancellationToken cancellationToken = default);

    Task<SetupState> FinishAsync(string actor, long? expectedVersion, CancellationToken cancellationToken = default);
}

public sealed class UserCredential
{
    public UserCredential(StoredUser user, string passwordHash)
    {
        ArgumentNullException.ThrowIfNull(user);
        ArgumentNullException.ThrowIfNull(passwordHash);
        User = user;
        PasswordHash = passwordHash;
    }

    public StoredUser User { get; }

    public string PasswordHash { get; }

    public override string ToString() => $"UserCredential({User.Id})";
}

public sealed record NewUser(string UserName, string? DisplayName, UserRole Role, bool Enabled = true)
{
    public bool ConsoleSignIn { get; init; } = true;

    public bool PasswordChangeRequired { get; init; }
}

public sealed record SignInFailure(int FailedSignInCount, DateTimeOffset? LockoutUntilUtc, bool LockedNow);

public sealed record StoredSession(
    string Id,
    string UserId,
    DateTimeOffset CreatedUtc,
    DateTimeOffset LastSeenUtc,
    string? SourceAddress,
    string? UserAgent);

public sealed record NewApiToken(string UserId, string Name, UserRole Role, DateTimeOffset? ExpiresUtc, string DisplayPrefix);

public sealed record StoredApiToken(
    string Id,
    string UserId,
    string Name,
    string DisplayPrefix,
    UserRole Role,
    DateTimeOffset CreatedUtc,
    DateTimeOffset? ExpiresUtc,
    DateTimeOffset? LastUsedUtc,
    string? LastUsedAddress,
    DateTimeOffset? RevokedUtc)
{
    public bool IsUsable(DateTimeOffset now) => RevokedUtc is null && (ExpiresUtc is not { } expires || expires > now);
}

public interface IUserStore
{
    Task<bool> AnyEnabledAdministratorAsync(CancellationToken cancellationToken = default);

    Task<StoredUser?> GetAsync(string id, CancellationToken cancellationToken = default);

    Task<UserCredential?> GetCredentialAsync(string id, CancellationToken cancellationToken = default);

    Task<UserCredential?> FindCredentialByNameAsync(string userName, CancellationToken cancellationToken = default);

    Task<Page<StoredUser>> ListAsync(int offset, int limit, CancellationToken cancellationToken = default);

    Task<StoredUser> CreateAsync(NewUser user, string passwordHash, CancellationToken cancellationToken = default);

    Task<StoredUser> CreateFirstAdministratorAsync(NewUser user, string passwordHash, CancellationToken cancellationToken = default);

    Task<StoredUser> UpdateDisplayNameAsync(string id, string? displayName, long expectedVersion, CancellationToken cancellationToken = default);

    Task<StoredUser> SetRoleAsync(string id, UserRole role, long expectedVersion, CancellationToken cancellationToken = default);

    Task<StoredUser> SetEnabledAsync(string id, bool enabled, long expectedVersion, CancellationToken cancellationToken = default);

    Task DeleteAsync(string id, long expectedVersion, CancellationToken cancellationToken = default);

    Task<StoredUser> SetPasswordAsync(string id, string passwordHash, long? expectedVersion, CancellationToken cancellationToken = default);

    Task<StoredUser> SetPasswordAsync(string id, string passwordHash, long? expectedVersion, bool changeRequired, CancellationToken cancellationToken = default);

    Task RehashPasswordAsync(string id, string expectedCurrentHash, string passwordHash, CancellationToken cancellationToken = default);

    Task<StoredUser> UnlockAsync(string id, long expectedVersion, CancellationToken cancellationToken = default);

    Task<StoredUser> SetLanguageAsync(string id, string? language, CancellationToken cancellationToken = default);

    Task<StoredUser> RecordSignInSuccessAsync(string id, CancellationToken cancellationToken = default);

    Task<StoredUser> RecordSignInSuccessAsync(string id, string? address, CancellationToken cancellationToken = default);

    Task<SignInFailure> RecordSignInFailureAsync(string id, CancellationToken cancellationToken = default);

    Task<StoredUser?> FindByExternalAsync(ExternalIdentity identity, CancellationToken cancellationToken = default);

    Task<StoredUser> CreateExternalAsync(NewUser user, ExternalIdentity identity, CancellationToken cancellationToken = default);

    Task<StoredUser> UpdateFromProviderAsync(string id, string displayName, UserRole? role, CancellationToken cancellationToken = default);
}

public interface ISessionStore
{
    Task<StoredSession> CreateAsync(
        string userId,
        byte[] tokenHash,
        string? sourceAddress,
        string? userAgent,
        CancellationToken cancellationToken = default);

    Task<StoredSession?> FindByTokenHashAsync(byte[] tokenHash, CancellationToken cancellationToken = default);

    Task<StoredSession?> GetAsync(string id, CancellationToken cancellationToken = default);

    Task TouchAsync(string id, DateTimeOffset seenUtc, CancellationToken cancellationToken = default);

    Task<bool> DeleteAsync(string id, CancellationToken cancellationToken = default);

    Task<int> DeleteForUserAsync(string userId, string? exceptSessionId = null, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<StoredSession>> ListForUserAsync(string userId, CancellationToken cancellationToken = default);

    Task<Page<StoredSession>> ListAsync(int offset, int limit, CancellationToken cancellationToken = default);

    Task<int> DeleteExpiredAsync(DateTimeOffset idleCutoffUtc, DateTimeOffset absoluteCutoffUtc, CancellationToken cancellationToken = default);
}

public interface IApiTokenStore
{
    Task<StoredApiToken> CreateAsync(NewApiToken token, byte[] tokenHash, CancellationToken cancellationToken = default);

    Task<StoredApiToken?> FindByTokenHashAsync(byte[] tokenHash, CancellationToken cancellationToken = default);

    Task<StoredApiToken?> GetAsync(string id, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<StoredApiToken>> ListForUserAsync(string userId, CancellationToken cancellationToken = default);

    Task<Page<StoredApiToken>> ListAsync(int offset, int limit, CancellationToken cancellationToken = default);

    Task<bool> RevokeAsync(string id, CancellationToken cancellationToken = default);

    Task TouchAsync(string id, DateTimeOffset usedUtc, string? address, CancellationToken cancellationToken = default);
}
