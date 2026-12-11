using System.Text.Json.Nodes;
using Laganor.Core.Configuration;
using Laganor.Core.Identity;
using Laganor.Persistence;
using Laganor.Persistence.Audit;
using Laganor.Persistence.Identity;
using Laganor.Server.Api;
using Laganor.Server.Hosting;
using Microsoft.Extensions.Options;

namespace Laganor.Server.Identity;

public static class AuditActions
{
    public const string SignIn = "auth.sign-in";
    public const string Lockout = "auth.lockout";
    public const string SignOut = "auth.sign-out";
    public const string PasswordChanged = "auth.password-changed";
    public const string SetupCompleted = "setup.completed";
    public const string SetupRejected = "setup.rejected";
    public const string UserCreated = "user.created";
    public const string UserUpdated = "user.updated";
    public const string UserDeleted = "user.deleted";
    public const string UserEnabled = "user.enabled";
    public const string UserDisabled = "user.disabled";
    public const string UserRoleChanged = "user.role-changed";
    public const string UserPasswordReset = "user.password-reset";
    public const string UserUnlocked = "user.unlocked";
    public const string UserSessionsEnded = "user.sessions-ended";
    public const string SessionRevoked = "session.revoked";
    public const string TokenCreated = "token.created";
    public const string TokenRevoked = "token.revoked";
    public const string NetworkExposed = "server.network-exposed";
    public const string NetworkChanged = "server.network-changed";
    public const string SecondFactorEnrolled = "auth.second-factor-enrolled";
    public const string SecondFactorDisabled = "auth.second-factor-disabled";
    public const string SecondFactorReset = "auth.second-factor-reset";
    public const string SecondFactorFailed = "auth.second-factor-failed";
    public const string RecoveryCodeUsed = "auth.recovery-code-used";
    public const string SetupFinished = "setup.finished";
    public const string SetupEscrowSkipped = "setup.escrow-skipped";
    public const string LanguageChanged = "user.language-changed";
    public const string UserTarget = "user";
    public const string SessionTarget = "session";
    public const string TokenTarget = "api-token";
}

public sealed class AuditWriter
{
    private readonly IAuditLog _log;

    public AuditWriter(IAuditLog log)
    {
        ArgumentNullException.ThrowIfNull(log);
        _log = log;
    }

    public Task WriteAsync(
        HttpContext? context,
        string action,
        AuditOutcome outcome,
        AuditActor actor,
        string? targetType = null,
        string? targetId = null,
        JsonObject? detail = null)
        => _log.AppendAsync(
            new AuditEntry
            {
                Action = action,
                Actor = actor,
                Outcome = outcome,
                TargetType = targetType,
                TargetId = targetId,
                Detail = detail,
                SourceAddress = context?.Connection.RemoteIpAddress?.ToString(),
            },
            context?.RequestAborted ?? CancellationToken.None);
}

public sealed record SignInOutcome(StoredUser User, string SessionToken, string CsrfToken, StoredSession Session);

public sealed record SignInAttempt(SignInOutcome? Outcome, string? Challenge, DateTimeOffset? ChallengeExpiresUtc);

public sealed class SignInService
{
    private readonly IUserStore _users;
    private readonly ISessionStore _sessions;
    private readonly IPasswordHasher _hasher;
    private readonly IOptionsMonitor<LaganorOptions> _settings;
    private readonly AuditWriter _audit;
    private readonly TimeProvider _time;
    private readonly SecondFactorChallenges _challenges;
    private readonly SecondFactorService _secondFactor;

    public SignInService(
        IUserStore users,
        ISessionStore sessions,
        IPasswordHasher hasher,
        IOptionsMonitor<LaganorOptions> settings,
        AuditWriter audit,
        TimeProvider time,
        SecondFactorChallenges challenges,
        SecondFactorService secondFactor)
    {
        _users = users;
        _sessions = sessions;
        _hasher = hasher;
        _settings = settings;
        _audit = audit;
        _time = time;
        _challenges = challenges;
        _secondFactor = secondFactor;
    }

    public async Task<SignInAttempt?> SignInAsync(HttpContext context, string userName, string password)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(userName);
        ArgumentNullException.ThrowIfNull(password);
        var ct = context.RequestAborted;

        var credential = await _users.FindCredentialByNameAsync(userName, ct).ConfigureAwait(false);
        if (credential is null)
        {
            _hasher.VerifyAgainstDummy(password);
            await _audit.WriteAsync(context, AuditActions.SignIn, AuditOutcome.Failure, AuditIdentity.Anonymous, detail: Reason("unknown-user"))
                .ConfigureAwait(false);
            return null;
        }

        var user = credential.User;
        if (user.SignsInWithSso)
        {
            _hasher.VerifyAgainstDummy(password);
            await _audit.WriteAsync(context, AuditActions.SignIn, AuditOutcome.Denied, AuditIdentity.Anonymous, AuditActions.UserTarget, user.Id, Reason("signs-in-with-sso"))
                .ConfigureAwait(false);
            return null;
        }

        if (user.IsLockedOut(_time.GetUtcNow()))
        {
            _hasher.VerifyAgainstDummy(password);
            await _audit.WriteAsync(context, AuditActions.SignIn, AuditOutcome.Denied, AuditIdentity.Anonymous, AuditActions.UserTarget, user.Id, Reason("locked-out"))
                .ConfigureAwait(false);
            return null;
        }

        var verification = _hasher.Verify(password, credential.PasswordHash);
        if (verification == PasswordVerification.Failed)
        {
            await RecordFailureAsync(context, user, "wrong-password").ConfigureAwait(false);
            return null;
        }

        if (!user.Enabled)
        {
            await _audit.WriteAsync(context, AuditActions.SignIn, AuditOutcome.Denied, AuditIdentity.Anonymous, AuditActions.UserTarget, user.Id, Reason("disabled"))
                .ConfigureAwait(false);
            return null;
        }

        if (!_settings.CurrentValue.Sso.PasswordAllowedFor(user.Role))
        {
            await _audit.WriteAsync(context, AuditActions.SignIn, AuditOutcome.Denied, AuditIdentity.Anonymous, AuditActions.UserTarget, user.Id, Reason("password-sign-in-disabled"))
                .ConfigureAwait(false);
            return null;
        }

        if (!user.ConsoleSignIn)
        {
            await _audit.WriteAsync(context, AuditActions.SignIn, AuditOutcome.Denied, AuditIdentity.Anonymous, AuditActions.UserTarget, user.Id, Reason("console-sign-in-disabled"))
                .ConfigureAwait(false);
            return null;
        }

        if (verification == PasswordVerification.SucceededRehashNeeded)
        {
            await _users.RehashPasswordAsync(user.Id, credential.PasswordHash, _hasher.Hash(password), ct).ConfigureAwait(false);
        }

        if (user.SecondFactorEnabled)
        {
            var (challenge, expires) = _challenges.Create(user.Id, context.Connection.RemoteIpAddress?.ToString());
            return new SignInAttempt(null, challenge, expires);
        }

        return new SignInAttempt(await CompleteAsync(context, user, "password").ConfigureAwait(false), null, null);
    }

    public async Task<SignInOutcome?> CompleteSecondFactorAsync(HttpContext context, string? challenge, string? code, string? recoveryCode)
    {
        ArgumentNullException.ThrowIfNull(context);
        var ct = context.RequestAborted;
        var pending = _challenges.Find(challenge, context.Connection.RemoteIpAddress?.ToString());
        if (pending is null)
        {
            await _audit.WriteAsync(context, AuditActions.SecondFactorFailed, AuditOutcome.Failure, AuditIdentity.Anonymous, detail: Reason("unknown-challenge"))
                .ConfigureAwait(false);
            return null;
        }

        var user = await _users.GetAsync(pending.UserId, ct).ConfigureAwait(false);
        if (user is null || !user.Enabled || !user.SecondFactorEnabled)
        {
            _challenges.Remove(challenge!);
            await _audit.WriteAsync(context, AuditActions.SecondFactorFailed, AuditOutcome.Denied, AuditIdentity.Anonymous, AuditActions.UserTarget, pending.UserId, Reason("not-available"))
                .ConfigureAwait(false);
            return null;
        }

        if (user.IsLockedOut(_time.GetUtcNow()))
        {
            _challenges.Remove(challenge!);
            await _audit.WriteAsync(context, AuditActions.SecondFactorFailed, AuditOutcome.Denied, AuditIdentity.Anonymous, AuditActions.UserTarget, user.Id, Reason("locked-out"))
                .ConfigureAwait(false);
            return null;
        }

        var useRecovery = !string.IsNullOrEmpty(recoveryCode);
        var method = useRecovery ? "recovery-code" : "totp";
        var accepted = useRecovery
            ? await _secondFactor.UseRecoveryCodeAsync(user.Id, recoveryCode, ct).ConfigureAwait(false)
            : await _secondFactor.VerifyCodeAsync(user.Id, code, ct).ConfigureAwait(false);
        if (!accepted)
        {
            _challenges.Fail(challenge!);
            await _audit.WriteAsync(context, AuditActions.SecondFactorFailed, AuditOutcome.Failure, AuditIdentity.Anonymous, AuditActions.UserTarget, user.Id, new JsonObject { ["method"] = method })
                .ConfigureAwait(false);
            await RecordFailureAsync(context, user, "wrong-second-factor").ConfigureAwait(false);
            return null;
        }

        _challenges.Remove(challenge!);
        if (useRecovery)
        {
            await _audit.WriteAsync(context, AuditActions.RecoveryCodeUsed, AuditOutcome.Success, new AuditActor(user.Id, user.UserName), AuditActions.UserTarget, user.Id)
                .ConfigureAwait(false);
        }

        return await CompleteAsync(context, user, "password+" + method).ConfigureAwait(false);
    }

    public Task<SignInOutcome> CompleteSingleSignOnAsync(HttpContext context, StoredUser user)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(user);
        return CompleteAsync(context, user, LaganorClaims.SsoMethod);
    }

    private async Task<SignInOutcome> CompleteAsync(HttpContext context, StoredUser user, string method)
    {
        var ct = context.RequestAborted;
        user = await _users.RecordSignInSuccessAsync(user.Id, context.Connection.RemoteIpAddress?.ToString(), ct).ConfigureAwait(false);
        if (context.Request.Cookies.TryGetValue(SessionCookie.Name, out var previous) && SecureTokens.HasPlausibleShape(previous, ""))
        {
            if (await _sessions.FindByTokenHashAsync(SecureTokens.Hash(previous), ct).ConfigureAwait(false) is { } old)
            {
                await _sessions.DeleteAsync(old.Id, ct).ConfigureAwait(false);
            }
        }

        var outcome = await StartSessionAsync(context, user).ConfigureAwait(false);
        var detail = new JsonObject { ["method"] = method, ["session"] = outcome.Session.Id };
        if (SessionRestrictions.For(user, _settings.CurrentValue.Security) is { } restriction)
        {
            detail["restriction"] = restriction;
        }

        await _audit.WriteAsync(
                context,
                AuditActions.SignIn,
                AuditOutcome.Success,
                new AuditActor(user.Id, user.UserName),
                AuditActions.UserTarget,
                user.Id,
                detail)
            .ConfigureAwait(false);
        return outcome;
    }

    public async Task<SignInOutcome> StartSessionAsync(HttpContext context, StoredUser user)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(user);
        var ct = context.RequestAborted;
        var now = _time.GetUtcNow();
        var security = _settings.CurrentValue.Security;
        await _sessions.DeleteExpiredAsync(
                now - TimeSpan.FromMinutes(security.SessionIdleTimeoutMinutes),
                now - TimeSpan.FromMinutes(security.SessionAbsoluteTimeoutMinutes),
                ct)
            .ConfigureAwait(false);

        var token = SecureTokens.NewToken();
        var session = await _sessions.CreateAsync(
                user.Id,
                SecureTokens.Hash(token),
                context.Connection.RemoteIpAddress?.ToString(),
                context.Request.Headers.UserAgent.ToString() is { Length: > 0 } agent ? agent : null,
                ct)
            .ConfigureAwait(false);
        SessionCookie.Write(context.Response, token);
        return new SignInOutcome(user, token, SessionCookie.CsrfToken(token), session);
    }

    public async Task RecordFailureAsync(HttpContext context, StoredUser user, string reason)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(user);
        var failure = await _users.RecordSignInFailureAsync(user.Id, context.RequestAborted).ConfigureAwait(false);
        await _audit.WriteAsync(context, AuditActions.SignIn, AuditOutcome.Failure, AuditIdentity.Anonymous, AuditActions.UserTarget, user.Id, Reason(reason))
            .ConfigureAwait(false);
        if (failure.LockedNow)
        {
            await _audit.WriteAsync(
                    context,
                    AuditActions.Lockout,
                    AuditOutcome.Success,
                    AuditActor.System,
                    AuditActions.UserTarget,
                    user.Id,
                    new JsonObject { ["failedAttempts"] = failure.FailedSignInCount, ["lockedUntilUtc"] = failure.LockoutUntilUtc?.ToString("O", System.Globalization.CultureInfo.InvariantCulture) })
                .ConfigureAwait(false);
        }
    }

    private static JsonObject Reason(string reason) => new() { ["reason"] = reason };
}

public sealed class SetupService : IDisposable
{
    private readonly IUserStore _users;
    private readonly IPasswordHasher _hasher;
    private readonly SetupTokenFile _tokens;
    private readonly ServerState _state;
    private readonly AuditWriter _audit;
    private readonly ISetupStateStore _setupState;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public SetupService(IUserStore users, IPasswordHasher hasher, SetupTokenFile tokens, ServerState state, AuditWriter audit, ISetupStateStore setupState)
    {
        _users = users;
        _hasher = hasher;
        _tokens = tokens;
        _state = state;
        _audit = audit;
        _setupState = setupState;
    }

    public async Task<bool> CheckTokenAsync(HttpContext context, string? token, string via)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (!_state.SetupRequired)
        {
            throw new PersistenceException(IdentityErrors.SetupAlreadyCompleted, "Setup has already been completed.");
        }

        if (_tokens.Verify(token))
        {
            return true;
        }

        await _audit.WriteAsync(context, AuditActions.SetupRejected, AuditOutcome.Failure, AuditIdentity.Anonymous, detail: new JsonObject { ["reason"] = "invalid-token", ["via"] = via })
            .ConfigureAwait(false);
        return false;
    }

    public async Task<StoredUser> CompleteAsync(HttpContext context, string? token, string? userName, string? displayName, string? password, bool authenticatorRequested = false)
    {
        ArgumentNullException.ThrowIfNull(context);
        await _gate.WaitAsync(context.RequestAborted).ConfigureAwait(false);
        try
        {
            if (!_state.SetupRequired)
            {
                throw new PersistenceException(IdentityErrors.SetupAlreadyCompleted, "Setup has already been completed.");
            }

            if (!_tokens.Verify(token))
            {
                await _audit.WriteAsync(context, AuditActions.SetupRejected, AuditOutcome.Failure, AuditIdentity.Anonymous, detail: new JsonObject { ["reason"] = "invalid-token" })
                    .ConfigureAwait(false);
                throw new ApiException(StatusCodes.Status403Forbidden, ApiCodes.SetupTokenInvalid);
            }

            var errors = new List<(string, string)>();
            if (!UserNames.IsValid(userName))
            {
                errors.Add(("userName", IdentityCodes.UserNameInvalid));
            }

            if (PasswordPolicy.Check(password, userName) is { } passwordError)
            {
                errors.Add(("password", passwordError));
            }

            if (errors.Count > 0)
            {
                throw new ApiException(StatusCodes.Status400BadRequest, ApiCodes.ValidationFailed, errors);
            }

            var user = await _users.CreateFirstAdministratorAsync(
                    new NewUser(userName!, displayName, UserRole.Administrator),
                    _hasher.Hash(password!),
                    context.RequestAborted)
                .ConfigureAwait(false);
            _tokens.Delete();
            _state.SetupRequired = false;
            if (authenticatorRequested)
            {
                await _setupState.SetAuthenticatorRequestedAsync(true, null, context.RequestAborted).ConfigureAwait(false);
            }

            await _audit.WriteAsync(
                    context,
                    AuditActions.SetupCompleted,
                    AuditOutcome.Success,
                    new AuditActor(user.Id, user.UserName),
                    AuditActions.UserTarget,
                    user.Id,
                    new JsonObject { ["role"] = user.Role.Name() })
                .ConfigureAwait(false);
            return user;
        }
        finally
        {
            _gate.Release();
        }
    }

    public void Dispose() => _gate.Dispose();
}
