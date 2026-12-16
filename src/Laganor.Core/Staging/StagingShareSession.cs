namespace Laganor.Core.Staging;

public interface IStagingShareConnector
{
    Task<IStagingShareSession> ConnectAsync(StagingShareEndpoint endpoint, CancellationToken cancellationToken = default);
}

public interface IStagingShareSession : IAsyncDisposable
{
    StagingShareConnection Connection { get; }

    Task CreateFolderAsync(string path, CancellationToken cancellationToken = default);

    Task<StagingShareEntry?> GetAsync(string path, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<StagingShareEntry>> ListAsync(string path, CancellationToken cancellationToken = default);

    Task<Stream> OpenReadAsync(string path, long offset, CancellationToken cancellationToken = default);

    Task<Stream> OpenWriteAsync(string path, long offset, CancellationToken cancellationToken = default);

    Task<bool> DeleteAsync(string path, CancellationToken cancellationToken = default);

    Task<bool> DeleteFolderAsync(string path, CancellationToken cancellationToken = default);

    Task<StagingShareSpace> SpaceAsync(string path, CancellationToken cancellationToken = default);
}

public sealed record StagingShareEndpoint(string Host, int Port, string Share, string Domain, string UserName, string Password, bool RequireEncryption)
{
    public override string ToString() => $"{Host}:{Port}/{Share}";
}

public sealed record StagingShareConnection(string Dialect, bool IsSigned, bool IsEncrypted, string Cipher, string ServerName);

public sealed record StagingShareEntry(string Name, long Length, bool IsFolder, DateTimeOffset LastWriteUtc);

public sealed record StagingShareSpace(long TotalBytes, long FreeBytes);

public static class StagingShareCodes
{
    public const string Unavailable = "core.share-unavailable";
    public const string NameUnresolved = "core.share-name-unresolved";
    public const string Unreachable = "core.share-unreachable";
    public const string Refused = "core.share-refused";
    public const string SignInFailed = "core.share-sign-in-failed";
    public const string PasswordExpired = "core.share-password-expired";
    public const string PasswordMustChange = "core.share-password-must-change";
    public const string AccountLocked = "core.share-account-locked";
    public const string AccountDisabled = "core.share-account-disabled";
    public const string AccountRestricted = "core.share-account-restricted";
    public const string NotFound = "core.share-not-found";
    public const string AccessDenied = "core.share-access-denied";
    public const string NotEncrypted = "core.share-not-encrypted";
    public const string DialectUnsupported = "core.share-dialect-unsupported";
    public const string DfsUnsupported = "core.share-dfs-unsupported";
    public const string DiskFull = "core.share-disk-full";
    public const string FileMissing = "core.share-file-missing";
    public const string PasswordMissing = "core.share-password-missing";
    public const string Interrupted = "core.share-interrupted";
    public const string Failed = "core.share-failed";
    public const string FolderOutside = "core.share-folder-outside";
    public const string DiskLow = "core.share-disk-low";
    public const string ScriptWindowsOnly = "core.share-script-windows-only";
    public const string ClusterUnsupported = "core.share-cluster-unsupported";

    public static bool IsTransient(string code) => code is Unreachable or Interrupted or Refused;
}

public sealed class StagingShareException : Exception
{
    public StagingShareException()
        : this(StagingShareCodes.Failed, "The staging share failed.")
    {
    }

    public StagingShareException(string message)
        : this(StagingShareCodes.Failed, message)
    {
    }

    public StagingShareException(string message, Exception innerException)
        : this(StagingShareCodes.Failed, message, innerException)
    {
    }

    public StagingShareException(string code, string message, Exception? innerException = null)
        : base(message, innerException)
    {
        Code = code;
    }

    public string Code { get; }

    public bool IsTransient => StagingShareCodes.IsTransient(Code);
}
