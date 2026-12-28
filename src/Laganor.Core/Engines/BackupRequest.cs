using Laganor.Core.Catalog;
using Laganor.Core.Configuration;
using Laganor.Core.Staging;

namespace Laganor.Core.Engines;

public sealed record BackupRequest
{
    public required ServerProfile Server { get; init; }

    public required string Database { get; init; }

    public required BackupMethod Method { get; init; }

    public required StagingPathMap Staging { get; init; }

    public required string FileName { get; init; }

    public bool Compression { get; init; }

    public bool? CopyOnly { get; init; }

    public Chains.ChainArtifact? Parent { get; init; }

    public DirectWriteTarget? Direct { get; init; }

    public IProgress<long>? BytesWritten { get; init; }

    public Func<BackupArtifact, Task>? Taken { get; init; }

    public string AgentPath => Staging.AgentPath(FileName);
}

public sealed record BackupArtifact(string Path)
{
    public IReadOnlyDictionary<string, string> Metadata { get; init; } = new Dictionary<string, string>(StringComparer.Ordinal);

    public bool? CopyOnly { get; init; }

    public bool Compressed { get; init; }

    public string? StoredKey { get; init; }

    public bool OnServer { get; init; }

    public bool Unconfirmed { get; init; }
}

public sealed record DirectWriteTarget(Storage.ObjectStoreLocation Location, string Key)
{
    public string? NativeEncryptionCertificate { get; init; }

    public bool Verify { get; init; }
}

public sealed record StagedArtifact(ServerProfile Server, StagingPathMap Staging, string Path)
{
    public IReadOnlyDictionary<string, string> Metadata { get; init; } = new Dictionary<string, string>(StringComparer.Ordinal);

    public string UnitKind { get; init; } = ArtifactNames.DatabaseUnit;
}
