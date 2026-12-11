namespace Laganor.Core.Crypto;

public static class KeyringErrors
{
    public const string Unspecified = "core.keyring-failed";
    public const string NotInitialized = "core.keyring-not-initialized";
    public const string AlreadyInitialized = "core.keyring-already-initialized";
    public const string KeyNotFound = "core.keyring-key-not-found";
    public const string KeyExists = "core.keyring-key-exists";
    public const string ActiveKeyNotRemovable = "core.keyring-active-key-not-removable";
    public const string RemovalNotConfirmed = "core.keyring-removal-not-confirmed";
    public const string Malformed = "core.keyring-malformed";
    public const string UnsupportedVersion = "core.keyring-unsupported-version";
    public const string EscrowPassphraseTooShort = "core.key-escrow-passphrase-too-short";
    public const string EscrowWrongPassphrase = "core.key-escrow-wrong-passphrase";
    public const string EscrowMalformed = "core.key-escrow-malformed";
    public const string EscrowUnsupportedVersion = "core.key-escrow-unsupported-version";
    public const string EscrowKeyIdMismatch = "core.key-escrow-key-id-mismatch";
}

public sealed class KeyringException : Exception
{
    public KeyringException()
    {
    }

    public KeyringException(string message)
        : base(message)
    {
    }

    public KeyringException(string message, Exception innerException)
        : base(message, innerException)
    {
    }

    public KeyringException(string code, string message, KeyId? keyId = null, Exception? innerException = null)
        : base(message, innerException)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(code);
        Code = code;
        KeyId = keyId;
    }

    public string Code { get; } = KeyringErrors.Unspecified;

    public KeyId? KeyId { get; }
}
