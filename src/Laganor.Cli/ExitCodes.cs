namespace Laganor.Cli;

internal static class ExitCodes
{
    public const int Success = 0;
    public const int Unexpected = 1;
    public const int Usage = 2;
    public const int WrongKey = 3;
    public const int Corrupted = 5;
    public const int Truncated = 6;
    public const int UnsupportedFormat = 7;
    public const int BadPassphrase = 8;
    public const int InvalidKeyMaterial = 9;
    public const int IoError = 10;
    public const int OutputExists = 11;
    public const int DataDirectoryUnavailable = 12;
    public const int SetupCompleted = 13;
    public const int UserNotFound = 14;
    public const int PasswordRejected = 15;
    public const int TargetNotFound = 16;
    public const int StorageUnavailable = 17;
    public const int CatalogIncomplete = 18;
    public const int OperationCompletedWithErrors = 19;
    public const int OperationFailed = 20;
    public const int OperationCancelled = 21;
    public const int NotSignedIn = 22;
    public const int Forbidden = 23;
    public const int NotFound = 24;
    public const int Conflict = 25;
    public const int ServerUnreachable = 26;
    public const int InvalidRequest = 27;
    public const int ServerError = 28;
    public const int TooManyRequests = 29;
    public const int Interrupted = 130;
}
