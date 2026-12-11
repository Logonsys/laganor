namespace Laganor.Core.Storage;

public sealed record StorageAuthorizationRequest(string RedirectUri, string State, string CodeChallenge);

public sealed record StorageAuthorizationGrant(string SecretName, string SecretValue)
{
    public IReadOnlyDictionary<string, string> Settings { get; init; } = new Dictionary<string, string>(StringComparer.Ordinal);
}

public static class StorageAuthorizationCodes
{
    public const string NotSupported = "storage.authorization-not-supported";
    public const string StateInvalid = "storage.authorization-state-invalid";
    public const string Refused = "storage.authorization-refused";
    public const string Failed = "storage.authorization-failed";
}

public interface IStorageAuthorizer
{
    string AuthorizationSecret { get; }

    bool NeedsAuthorization(StorageTarget target);

    Uri BuildAuthorizationUri(StorageTarget target, IStorageSecretSource secrets, StorageAuthorizationRequest request);

    Task<StorageAuthorizationGrant> RedeemAsync(
        StorageTarget target,
        IStorageSecretSource secrets,
        string code,
        string redirectUri,
        string codeVerifier,
        CancellationToken cancellationToken = default);
}
