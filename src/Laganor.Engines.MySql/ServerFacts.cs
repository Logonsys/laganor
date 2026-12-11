namespace Laganor.Engines.MySql;

public sealed record ServerFacts
{
    public required ServerProduct Product { get; init; }

    public required ServerVersion Version { get; init; }

    public required string VersionText { get; init; }

    public string VersionComment { get; init; } = "";

    public string CurrentUser { get; init; } = "";

    public string HostName { get; init; } = "";

    public bool ReadOnly { get; init; }

    public bool SuperReadOnly { get; init; }

    public bool BinaryLogEnabled { get; init; }

    public string? BinaryLogFormat { get; init; }

    public string? GtidMode { get; init; }

    public string? GtidBinlogPos { get; init; }

    public long MaxAllowedPacket { get; init; }

    public bool? IsReplica { get; init; }

    public string? ManagedService { get; init; }

    public bool HasColumnStatistics { get; init; }

    public string? TlsVersion { get; init; }

    public GrantSet Grants { get; init; } = new();

    public bool GrantsKnown { get; init; }

    public bool CanReadBinaryLogStatus { get; init; }

    public bool IsManaged => ManagedService is not null;

    public string ProductDisplayName => Product.DisplayName();
}

public sealed record SchemaInfo(
    string Name,
    long SizeBytes,
    string? CharacterSet,
    string? Collation,
    int TableCount,
    IReadOnlyList<string> StorageEngines,
    bool IsSystem);

public sealed record NonTransactionalTable(string Name, string Engine);

public sealed record SchemaDetails(
    SchemaInfo Schema,
    IReadOnlyList<NonTransactionalTable> NonTransactionalTables,
    int ViewCount,
    int RoutineCount,
    int RoutinesWithoutDefinition,
    long LargestAverageRowBytes);

public sealed record BinaryLogStatus(string File, long Position, string? GtidExecuted, string? GtidBinlogPos);

public static class StorageEngines
{
    private static readonly HashSet<string> _transactional = new(StringComparer.OrdinalIgnoreCase) { "InnoDB", "ROCKSDB", "TokuDB" };
    private static readonly HashSet<string> _withoutData = new(StringComparer.OrdinalIgnoreCase) { "BLACKHOLE" };

    public static bool IsSnapshotConsistent(string? engine)
        => engine is null || _transactional.Contains(engine) || _withoutData.Contains(engine);
}
