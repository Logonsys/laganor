using System.Collections.Concurrent;
using System.Security.Cryptography;
using Laganor.Core.Identity;

namespace Laganor.Server.Identity;

public sealed record SsoPendingSignIn(
    string Issuer,
    string ClientId,
    string RedirectUri,
    string Nonce,
    string CodeVerifier,
    string ReturnTo,
    byte[] BindingHash,
    DateTimeOffset ExpiresUtc);

public sealed class SsoPendingSignIns
{
    public const string BindingCookie = "__Host-laganor-sso";
    public const int MaxPending = 2000;
    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(10);

    private readonly ConcurrentDictionary<string, SsoPendingSignIn> _pending = new(StringComparer.Ordinal);
    private readonly TimeProvider _time;

    public SsoPendingSignIns(TimeProvider time)
    {
        _time = time;
    }

    public int Count => _pending.Count;

    public static CookieOptions BindingOptions() => new()
    {
        HttpOnly = true,
        Secure = true,
        SameSite = SameSiteMode.Lax,
        Path = "/",
        IsEssential = true,
        MaxAge = Lifetime,
    };

    public (string State, string Binding) Add(string issuer, string clientId, string redirectUri, string nonce, string codeVerifier, string returnTo)
    {
        var now = _time.GetUtcNow();
        Prune(now);
        while (_pending.Count >= MaxPending)
        {
            var oldest = _pending.OrderBy(p => p.Value.ExpiresUtc).FirstOrDefault();
            if (oldest.Key is null || !_pending.TryRemove(oldest.Key, out _))
            {
                break;
            }
        }

        var state = SecureTokens.NewToken();
        var binding = SecureTokens.NewToken();
        _pending[Key(state)] = new SsoPendingSignIn(issuer, clientId, redirectUri, nonce, codeVerifier, returnTo, SecureTokens.Hash(binding), now + Lifetime);
        return (state, binding);
    }

    public SsoPendingSignIn? Take(string? state, string? binding)
    {
        if (string.IsNullOrEmpty(state) || string.IsNullOrEmpty(binding) || state.Length > 256 || binding.Length > 256)
        {
            return null;
        }

        if (!_pending.TryRemove(Key(state), out var pending))
        {
            return null;
        }

        if (pending.ExpiresUtc <= _time.GetUtcNow() || !CryptographicOperations.FixedTimeEquals(pending.BindingHash, SecureTokens.Hash(binding)))
        {
            return null;
        }

        return pending;
    }

    private static string Key(string state) => Convert.ToHexString(SecureTokens.Hash(state));

    private void Prune(DateTimeOffset now)
    {
        foreach (var (key, value) in _pending)
        {
            if (value.ExpiresUtc <= now)
            {
                _pending.TryRemove(key, out _);
            }
        }
    }
}
