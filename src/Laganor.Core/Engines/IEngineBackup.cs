namespace Laganor.Core.Engines;

public interface IEngineBackup
{
    Task<BackupArtifact> BackupAsync(
        BackupRequest request,
        IProgress<int>? percent = null,
        CancellationToken cancellationToken = default);

    Task VerifyAsync(StagedArtifact artifact, CancellationToken cancellationToken = default);

    Task ReleaseAsync(StagedArtifact artifact, CancellationToken cancellationToken = default) => Task.CompletedTask;

    Task RestoreAsNewDatabaseAsync(
        StagedArtifact artifact,
        string newDatabaseName,
        IProgress<int>? percent = null,
        CancellationToken cancellationToken = default);
}
