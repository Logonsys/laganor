using System.Text.Json;
using System.Text.Json.Nodes;
using Laganor.Core.Catalog;
using Laganor.Core.Configuration;
using Laganor.Core.Engines;
using Laganor.Core.Staging;

namespace Laganor.Core.Chains;

public enum LogFit
{
    Continues,
    Gap,
    Before,
}

public sealed record ChainArtifact(
    string ArtifactId,
    BackupKind Kind,
    bool CopyOnly,
    DateTimeOffset StartedUtc,
    DateTimeOffset FinishedUtc,
    IReadOnlyDictionary<string, string> Metadata)
{
    public string? ParentArtifactId { get; init; }

    public static ChainArtifact From(CatalogArtifact artifact)
    {
        ArgumentNullException.ThrowIfNull(artifact);
        return new ChainArtifact(
            artifact.ArtifactId,
            ArtifactNames.KindOf(artifact.BackupKind),
            artifact.CopyOnly,
            artifact.StartedUtc,
            artifact.FinishedUtc,
            MetadataOf(artifact.EngineMetadata))
        {
            ParentArtifactId = artifact.ParentArtifactId,
        };
    }

    public static IReadOnlyDictionary<string, string> MetadataOf(string? json)
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(json))
        {
            return values;
        }

        try
        {
            if (JsonNode.Parse(json) is JsonObject document)
            {
                foreach (var (name, node) in document)
                {
                    if (node is JsonValue value && value.TryGetValue<string>(out var text))
                    {
                        values[name] = text;
                    }
                    else if (node is not null)
                    {
                        values[name] = node.ToJsonString();
                    }
                }
            }
        }
        catch (JsonException)
        {
            return values;
        }

        return values;
    }
}

public sealed record ChainCandidate(ChainArtifact Artifact, bool Stored);

public sealed record ChainCheckRequest
{
    public required ServerProfile Server { get; init; }

    public required string Database { get; init; }

    public required BackupKind Kind { get; init; }

    public StagingPathMap? Staging { get; init; }

    public IReadOnlyList<ChainCandidate> Candidates { get; init; } = [];
}

public sealed record ChainCheckResult(bool Intact, string? BreakCode, string? ParentArtifactId)
{
    public static ChainCheckResult Continues(string parentArtifactId) => new(true, null, parentArtifactId);

    public static ChainCheckResult Broken(string code) => new(false, code, null);
}

public sealed record ChainRestoreStep(string Path, ChainArtifact Artifact)
{
    public ServerReadSource? Remote { get; init; }
}

public sealed record ServerReadSource(Storage.ObjectStoreLocation Location, string Key, string TargetId);

public sealed record ChainRestoreRequest
{
    public required ServerProfile Server { get; init; }

    public required StagingPathMap Staging { get; init; }

    public required IReadOnlyList<ChainRestoreStep> Steps { get; init; }

    public required string NewDatabaseName { get; init; }

    public DateTimeOffset? StopAtUtc { get; init; }
}

public interface IEngineChain
{
    bool IsDifferentialBase(ChainArtifact full, ChainArtifact differential);

    LogFit FitLog(ChainArtifact previous, ChainArtifact log);

    Task<ChainCheckResult> CheckAsync(ChainCheckRequest request, CancellationToken cancellationToken = default);

    Task RestoreChainAsync(ChainRestoreRequest request, IProgress<int>? percent = null, CancellationToken cancellationToken = default);

    IReadOnlyCollection<string>? DatabasesIn(ChainArtifact artifact) => null;
}

public static class ChainCodes
{
    public const string Broken = "core.chain-broken";
    public const string NoBase = "core.chain-no-base";
    public const string BaseFailed = "core.chain-base-failed";
    public const string BaseMissing = "core.chain-base-missing";
    public const string BaseMissingOnTarget = "core.chain-base-missing-on-target";
    public const string LogGap = "core.chain-log-gap";
    public const string ForeignBackup = "core.chain-foreign-backup";
    public const string NotEligible = "core.chain-not-eligible";
    public const string FullTaken = "core.chain-full-taken";
    public const string NoRestorePoint = "core.no-restore-point";

    public static IReadOnlyList<string> All { get; } =
        [Broken, NoBase, BaseFailed, BaseMissing, BaseMissingOnTarget, LogGap, ForeignBackup, NotEligible, FullTaken, NoRestorePoint];
}
