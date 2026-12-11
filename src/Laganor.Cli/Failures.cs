using Laganor.Core.Crypto;

namespace Laganor.Cli;

internal static class Failures
{
    public static CliFailure From(BackupEncryptionException ex) => ex.Code switch
    {
        BackupEncryptionErrors.WrongKey => new CliFailure(ExitCodes.WrongKey, TextKeys.ErrorWrongKey, innerException: ex),
        BackupEncryptionErrors.Corrupted => new CliFailure(ExitCodes.Corrupted, TextKeys.ErrorCorrupted, innerException: ex),
        BackupEncryptionErrors.Truncated => new CliFailure(ExitCodes.Truncated, TextKeys.ErrorTruncated, innerException: ex),
        BackupEncryptionErrors.UnsupportedFormat => new CliFailure(ExitCodes.UnsupportedFormat, TextKeys.ErrorUnsupportedFormat, innerException: ex),
        _ => new CliFailure(ExitCodes.Unexpected, TextKeys.ErrorUnexpected, [ex.Code], ex),
    };

    public static CliFailure From(KeyringException ex) => ex.Code switch
    {
        KeyringErrors.EscrowWrongPassphrase => new CliFailure(ExitCodes.BadPassphrase, TextKeys.ErrorBadPassphrase, innerException: ex),
        KeyringErrors.EscrowMalformed or KeyringErrors.EscrowUnsupportedVersion or KeyringErrors.EscrowKeyIdMismatch
            => new CliFailure(ExitCodes.InvalidKeyMaterial, TextKeys.ErrorInvalidEscrow, innerException: ex),
        _ => new CliFailure(ExitCodes.Unexpected, TextKeys.ErrorUnexpected, [ex.Code], ex),
    };

    public static CliFailure Io(string path, Exception ex)
        => new(ExitCodes.IoError, TextKeys.ErrorIo, [path], ex);

    public static bool IsIo(Exception ex) => ex is IOException or UnauthorizedAccessException;
}
