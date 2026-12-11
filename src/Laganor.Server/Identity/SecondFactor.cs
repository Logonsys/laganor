using System.Collections.Concurrent;
using System.Security.Cryptography;
using Laganor.Core.Identity;
using Laganor.Core.Secrets;
using Laganor.Persistence.Identity;

namespace Laganor.Server.Identity;

public sealed record SecondFactorEnrolment(string Secret, string Issuer, string AccountName, int Digits, int PeriodSeconds, string Algorithm);

public sealed record PendingChallenge(string UserId, string? Address, DateTimeOffset ExpiresUtc);

public sealed class SecondFactorChallenges
{
    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(5);
    public const int MaxAttempts = 5;
    public const int MaxPending = 10_000;

    private readonly ConcurrentDictionary<string, Entry> _pending = new(StringComparer.Ordinal);
    private readonly TimeProvider _time;

    public SecondFactorChallenges(TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(time);
        _time = time;
    }

    public int Count => _pending.Count;

    public (string Challenge, DateTimeOffset ExpiresUtc) Create(string userId, string? address)
    {
        ArgumentNullException.ThrowIfNull(userId);
        var now = _time.GetUtcNow();
        Sweep(now);
        if (_pending.Count >= MaxPending)
        {
            foreach (var oldest in _pending.OrderBy(p => p.Value.Challenge.ExpiresUtc).Take(_pending.Count - MaxPending + 1).ToList())
            {
                _pending.TryRemove(oldest.Key, out _);
            }
        }

        foreach (var previous in _pending.Where(p => p.Value.Challenge.UserId == userId && p.Value.Challenge.Address == address).ToList())
        {
            _pending.TryRemove(previous.Key, out _);
        }

        var token = SecureTokens.NewToken();
        var expires = now + Lifetime;
        _pending[Key(token)] = new Entry(new PendingChallenge(userId, address, expires));
        return (token, expires);
    }

    public PendingChallenge? Find(string? challenge, string? address)
    {
        if (challenge is null || challenge.Length is 0 or > SecureTokens.MaxTokenLength)
        {
            return null;
        }

        var key = Key(challenge);
        if (!_pending.TryGetValue(key, out var entry))
        {
            return null;
        }

        if (entry.Challenge.ExpiresUtc <= _time.GetUtcNow())
        {
            _pending.TryRemove(key, out _);
            return null;
        }

        return entry.Challenge.Address == address ? entry.Challenge : null;
    }

    public void Fail(string challenge)
    {
        ArgumentNullException.ThrowIfNull(challenge);
        var key = Key(challenge);
        if (_pending.TryGetValue(key, out var entry) && Interlocked.Increment(ref entry.Failures) >= MaxAttempts)
        {
            _pending.TryRemove(key, out _);
        }
    }

    public void Remove(string challenge)
    {
        ArgumentNullException.ThrowIfNull(challenge);
        _pending.TryRemove(Key(challenge), out _);
    }

    public void RemoveForUser(string userId)
    {
        foreach (var entry in _pending.Where(p => p.Value.Challenge.UserId == userId).ToList())
        {
            _pending.TryRemove(entry.Key, out _);
        }
    }

    private void Sweep(DateTimeOffset now)
    {
        foreach (var expired in _pending.Where(p => p.Value.Challenge.ExpiresUtc <= now).ToList())
        {
            _pending.TryRemove(expired.Key, out _);
        }
    }

    private static string Key(string challenge) => Convert.ToHexString(SecureTokens.Hash(challenge));

    private sealed class Entry(PendingChallenge challenge)
    {
        public int Failures;

        public PendingChallenge Challenge { get; } = challenge;
    }
}

public sealed class SecondFactorService
{
    public const string Issuer = "Laganor";

    private readonly ISecretStore _secrets;
    private readonly ISecondFactorStore _store;
    private readonly SecondFactorChallenges _challenges;
    private readonly TimeProvider _time;

    public SecondFactorService(ISecretStore secrets, ISecondFactorStore store, SecondFactorChallenges challenges, TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(secrets);
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(challenges);
        ArgumentNullException.ThrowIfNull(time);
        _secrets = secrets;
        _store = store;
        _challenges = challenges;
        _time = time;
    }

    public static string ActiveSecretName(string userId) => SecondFactorSecrets.Active(userId);

    public static string PendingSecretName(string userId) => SecondFactorSecrets.Pending(userId);

    public SecondFactorEnrolment Start(StoredUser user, string hostName)
    {
        ArgumentNullException.ThrowIfNull(user);
        ArgumentNullException.ThrowIfNull(hostName);
        var secret = Totp.NewSecret();
        try
        {
            _secrets.SetBytes(PendingSecretName(user.Id), secret);
            return new SecondFactorEnrolment(Base32.Encode(secret), Issuer, user.UserName + "@" + hostName, Totp.DefaultDigits, Totp.StepSeconds, Totp.Algorithm);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(secret);
        }
    }

    public async Task<IReadOnlyList<string>?> ConfirmAsync(StoredUser user, string? code, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(user);
        var pending = _secrets.GetBytes(PendingSecretName(user.Id));
        if (pending is null)
        {
            return null;
        }

        try
        {
            if (Totp.Match(pending, code, _time.GetUtcNow(), null) is not { } step)
            {
                return null;
            }

            _secrets.SetBytes(ActiveSecretName(user.Id), pending);
            _secrets.Delete(PendingSecretName(user.Id));
            var codes = RecoveryCodes.Generate();
            await _store.EnableAsync(user.Id, step, [.. codes.Select(c => RecoveryCodes.Hash(c)!)], cancellationToken).ConfigureAwait(false);
            return codes;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(pending);
        }
    }

    public async Task<bool> VerifyCodeAsync(string userId, string? code, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(userId);
        var state = await _store.GetAsync(userId, cancellationToken).ConfigureAwait(false);
        var secret = _secrets.GetBytes(ActiveSecretName(userId));
        if (!state.Enabled || secret is null)
        {
            if (secret is not null)
            {
                CryptographicOperations.ZeroMemory(secret);
            }

            return false;
        }

        long? step;
        try
        {
            step = Totp.Match(secret, code, _time.GetUtcNow(), state.LastStep);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(secret);
        }

        return step is { } accepted && await _store.AcceptStepAsync(userId, accepted, cancellationToken).ConfigureAwait(false);
    }

    public Task<bool> UseRecoveryCodeAsync(string userId, string? code, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(userId);
        return RecoveryCodes.Hash(code) is { } hash
            ? _store.UseRecoveryCodeAsync(userId, hash, cancellationToken)
            : Task.FromResult(false);
    }

    public async Task<StoredUser> RemoveAsync(string userId, long? expectedVersion, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(userId);
        var user = await _store.DisableAsync(userId, expectedVersion, cancellationToken).ConfigureAwait(false);
        _secrets.Delete(ActiveSecretName(userId));
        _secrets.Delete(PendingSecretName(userId));
        _challenges.RemoveForUser(userId);
        return user;
    }
}
