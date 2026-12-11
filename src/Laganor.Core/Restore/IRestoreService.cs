namespace Laganor.Core.Restore;

public interface IRestoreService
{
    Task<RestoreResult> RestoreAsync(
        RestoreRequest request,
        IProgress<RestoreProgress>? progress = null,
        CancellationToken cancellationToken = default);
}

public interface IArtifactFetcher
{
    Task<ArtifactFetchResult> FetchArtifactAsync(
        Catalog.CatalogArtifact artifact,
        string? preferredTargetId,
        string path,
        IProgress<RestoreProgress>? progress = null,
        CancellationToken cancellationToken = default);

    Task<Chains.ServerReadSource?> ResolveServerReadAsync(Catalog.CatalogArtifact artifact, string targetId, CancellationToken cancellationToken = default)
        => Task.FromResult<Chains.ServerReadSource?>(null);
}

public sealed record ArtifactFetchResult(string Path, string TargetId, IReadOnlyList<RestoreCopyAttempt> Attempts);
