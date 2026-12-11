namespace Laganor.Core.Crypto;

public static class BackupEncryptionErrors
{
    public const string Unspecified = "core.encryption-failed";
    public const string WrongKey = "core.encryption-wrong-key";
    public const string UnknownKey = "core.encryption-unknown-key";
    public const string Corrupted = "core.encryption-corrupted";
    public const string Truncated = "core.encryption-truncated";
    public const string UnsupportedFormat = "core.encryption-unsupported-format";
    public const string NoActiveKey = "core.encryption-no-active-key";
    public const string PlaintextTooLarge = "core.encryption-plaintext-too-large";
}

public sealed class BackupEncryptionException : Exception
{
    public BackupEncryptionException()
    {
    }

    public BackupEncryptionException(string message)
        : base(message)
    {
    }

    public BackupEncryptionException(string message, Exception innerException)
        : base(message, innerException)
    {
    }

    public BackupEncryptionException(string code, string message, KeyId? keyId = null, Exception? innerException = null)
        : base(message, innerException)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(code);
        Code = code;
        KeyId = keyId;
    }

    public string Code { get; } = BackupEncryptionErrors.Unspecified;

    public KeyId? KeyId { get; }
}
