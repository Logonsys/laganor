namespace Laganor.Core.Storage;

public interface IBackupStorage : IAsyncDisposable
{
    StorageCapabilities Capabilities { get; }

    Task<StoredObject> PutAsync(
        string key,
        Stream content,
        StoragePutOptions? options = null,
        CancellationToken cancellationToken = default);

    Task<Stream> OpenReadAsync(string key, long offset = 0, CancellationToken cancellationToken = default);

    Task<StoredObject?> StatAsync(string key, CancellationToken cancellationToken = default);

    IAsyncEnumerable<StoredObject> ListAsync(string prefix, CancellationToken cancellationToken = default);

    Task<bool> DeleteAsync(string key, CancellationToken cancellationToken = default);

    Task<StorageProbeResult> ProbeAsync(CancellationToken cancellationToken = default);
}

public sealed record StorageCapabilities
{
    public static StorageCapabilities Minimal { get; } = new();

    public bool AtomicPublish { get; init; }

    public bool SupportsImmutability { get; init; }

    public long? MaxObjectSizeBytes { get; init; }

    public bool StronglyConsistentListing { get; init; }

    public bool SupportsRangedReads { get; init; }

    public bool ReportsChecksum { get; init; }

    public string? ChecksumAlgorithm { get; init; }

    public TimeSpan? ObjectLockPeriod { get; init; }
}

public sealed record StoredObject(string Key, long SizeBytes, DateTimeOffset? LastModifiedUtc = null)
{
    public ContentHash? Checksum { get; init; }

    public DateTimeOffset? RetainUntilUtc { get; init; }
}

public sealed record ContentHash(string Algorithm, string Value)
{
    public const string Sha256 = "SHA256";

    public bool Matches(ContentHash? other)
        => other is not null
           && string.Equals(Algorithm, other.Algorithm, StringComparison.OrdinalIgnoreCase)
           && string.Equals(Value, other.Value, StringComparison.OrdinalIgnoreCase);
}

public sealed record StoragePutOptions
{
    public long? ExpectedLength { get; init; }

    public DateTimeOffset? RetainUntilUtc { get; init; }
}

public sealed record StorageProbeResult
{
    public bool Reachable { get; init; }

    public bool CanWrite { get; init; }

    public bool CanRead { get; init; }

    public bool CanDelete { get; init; }

    public long? FreeBytes { get; init; }

    public long ProbeBytes { get; init; }

    public TimeSpan? ClockSkew { get; init; }

    public string? ErrorCode { get; init; }

    public string? Detail { get; init; }

    public bool Succeeded => Reachable && CanWrite && CanRead && CanDelete && ErrorCode is null;

    public static StorageProbeResult Failed(string code, string? detail = null, bool reachable = false)
        => new() { Reachable = reachable, ErrorCode = code, Detail = detail };
}
