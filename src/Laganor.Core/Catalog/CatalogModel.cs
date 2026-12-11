namespace Laganor.Core.Catalog;

public enum CopyState
{
    Uploading,
    Committed,
    Failed,
    Deleted,
    Missing,
}

public sealed record ArtifactPart(string Name, long PlaintextSize, string PlaintextSha256)
{
    public long? DecodedSize { get; init; }

    public long LocalSize => DecodedSize is { } decoded ? PlaintextSize + decoded : PlaintextSize;
}

public sealed record CopyPart(string Name, string Key, long CiphertextSize, string CiphertextSha256);

public sealed record CatalogArtifact
{
    public required string ArtifactId { get; init; }

    public required string SourceId { get; init; }

    public required string EngineId { get; init; }

    public required string Unit { get; init; }

    public string UnitKind { get; init; } = ArtifactNames.DatabaseUnit;

    public string BackupKind { get; init; } = ArtifactNames.FullBackup;

    public string? MethodId { get; init; }

    public DateTimeOffset StartedUtc { get; init; }

    public DateTimeOffset FinishedUtc { get; init; }

    public long PlaintextSize { get; init; }

    public string? PlaintextSha256 { get; init; }

    public bool Encrypted { get; init; }

    public string? KeyId { get; init; }

    public int? ChunkSize { get; init; }

    public string ProductVersion { get; init; } = "";

    public string? ParentArtifactId { get; init; }

    public bool CopyOnly { get; init; }

    public string? JobId { get; init; }

    public string EngineMetadata { get; init; } = "{}";

    public DateTimeOffset? HeldUtc { get; init; }

    public string? HeldBy { get; init; }

    public IReadOnlyList<ArtifactPart> Parts { get; init; } = [];

    public bool Equivalent(CatalogArtifact other)
    {
        ArgumentNullException.ThrowIfNull(other);
        return this with { Parts = [] } == other with { Parts = [] } && Parts.SequenceEqual(other.Parts);
    }
}

public sealed record CatalogCopy
{
    public required string ArtifactId { get; init; }

    public required string TargetId { get; init; }

    public CopyState State { get; init; }

    public string ManifestKey { get; init; } = "";

    public string? DataObjectKey { get; init; }

    public long CiphertextSize { get; init; }

    public string? CiphertextSha256 { get; init; }

    public IReadOnlyList<CopyPart> Parts { get; init; } = [];

    public DateTimeOffset CreatedUtc { get; init; }

    public DateTimeOffset? CommittedUtc { get; init; }

    public DateTimeOffset StateChangedUtc { get; init; }

    public string? ErrorCode { get; init; }

    public DateTimeOffset? RetainUntilUtc { get; init; }

    public DateTimeOffset? VerifiedUtc { get; init; }

    public bool Equivalent(CatalogCopy other)
    {
        ArgumentNullException.ThrowIfNull(other);
        return this with { Parts = [], VerifiedUtc = null } == other with { Parts = [], VerifiedUtc = null } && Parts.SequenceEqual(other.Parts);
    }
}

public sealed record CatalogEntry(CatalogArtifact Artifact, CatalogCopy Copy);

public sealed record CatalogQuery
{
    public string? TargetId { get; init; }

    public string? SourceId { get; init; }

    public string? Unit { get; init; }

    public string? UnitKind { get; init; }

    public IReadOnlyCollection<CopyState>? States { get; init; }

    public string? JobId { get; init; }
}

public interface IArtifactHolds
{
    Task<CatalogArtifact?> SetAsync(string artifactId, DateTimeOffset? heldUtc, string? heldBy, CancellationToken cancellationToken = default);
}

public interface IBackupCatalog
{
    Task UpsertArtifactAsync(CatalogArtifact artifact, CancellationToken cancellationToken = default);

    Task UpsertCopyAsync(CatalogCopy copy, CancellationToken cancellationToken = default);

    Task<CatalogArtifact?> GetArtifactAsync(string artifactId, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<CatalogCopy>> GetCopiesAsync(string artifactId, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<CatalogEntry>> ListAsync(CatalogQuery query, CancellationToken cancellationToken = default);
}

public static class ArtifactNames
{
    public const string DatabaseUnit = "database";
    public const string InstanceUnit = "instance";
    public const string GlobalsUnit = "globals";
    public const string GlobalsUnitName = "@globals";
    public const string InstanceUnitName = "@instance";
    public const string FullBackup = "full";
    public const string DifferentialBackup = "differential";
    public const string IncrementalBackup = "incremental";
    public const string LogBackup = "log";

    public static string KindName(Engines.BackupKind kind) => kind switch
    {
        Engines.BackupKind.Differential => DifferentialBackup,
        Engines.BackupKind.Incremental => IncrementalBackup,
        Engines.BackupKind.Log => LogBackup,
        _ => FullBackup,
    };

    public static Engines.BackupKind KindOf(string? name) => name switch
    {
        DifferentialBackup => Engines.BackupKind.Differential,
        IncrementalBackup => Engines.BackupKind.Incremental,
        LogBackup => Engines.BackupKind.Log,
        _ => Engines.BackupKind.Full,
    };

    public static string UnitKindOf(Engines.BackupUnit unit) => unit switch
    {
        Engines.BackupUnit.Instance => InstanceUnit,
        Engines.BackupUnit.Globals => GlobalsUnit,
        _ => DatabaseUnit,
    };

    public static Engines.BackupUnit UnitOf(string? unitKind) => unitKind switch
    {
        InstanceUnit => Engines.BackupUnit.Instance,
        GlobalsUnit => Engines.BackupUnit.Globals,
        _ => Engines.BackupUnit.Database,
    };

    public static string UnitKey(string unitKind, string unit) => $"{unitKind}:{unit}";

    public static string UnitKey(CatalogArtifact artifact)
    {
        ArgumentNullException.ThrowIfNull(artifact);
        return UnitKey(artifact.UnitKind, artifact.Unit);
    }
}
