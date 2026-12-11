namespace Laganor.Core.Secrets;

public static class SecretVaultErrors
{
    public const string Unspecified = "core.secret-vault-failed";
    public const string Corrupted = "core.secret-vault-corrupted";
    public const string UnsupportedVersion = "core.secret-vault-unsupported-version";
    public const string WrongKey = "core.secret-vault-wrong-key";
    public const string ProtectorMismatch = "core.secret-vault-protector-mismatch";
    public const string LockTimeout = "core.secret-vault-lock-timeout";
    public const string VaultMissing = "core.secret-vault-missing";
    public const string AlreadyInitialized = "core.secret-vault-already-initialized";
    public const string NotInitialized = "core.secret-vault-not-initialized";
    public const string DirectoryNotOwned = "core.secret-vault-directory-not-owned";
    public const string TooLarge = "core.secret-vault-too-large";
    public const string KeyUnavailable = "core.vault-key-unavailable";
    public const string KeyMalformed = "core.vault-key-malformed";
    public const string KeyInsecure = "core.vault-key-insecure";
    public const string KeyUnwrapFailed = "core.vault-key-unwrap-failed";
    public const string KeySourcesConflict = "core.vault-key-sources-conflict";
    public const string RotationUnsupported = "core.vault-key-rotation-unsupported";
    public const string UnknownProtector = "core.vault-protector-unknown";
    public const string ProtectorUnavailable = "core.vault-protector-unavailable";
}

public sealed class SecretVaultException : Exception
{
    public SecretVaultException()
    {
    }

    public SecretVaultException(string message)
        : base(message)
    {
    }

    public SecretVaultException(string message, Exception innerException)
        : base(message, innerException)
    {
    }

    public SecretVaultException(string code, string message, Exception? innerException = null)
        : base(message, innerException)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(code);
        Code = code;
    }

    public string Code { get; } = SecretVaultErrors.Unspecified;
}
