using Laganor.Core.Auditing;
using Laganor.Core.Catalog;
using Laganor.Core.Storage;
using Microsoft.Extensions.Logging;

namespace Laganor.Core.Retention;

public enum ManualDeletionOutcome
{
    Deleted,
    NotFound,
    NewestProtected,
    Immutable,
    Held,
    Failed,
}

public sealed record ManualDeletionResult(ManualDeletionOutcome Outcome, IReadOnlyList<string> DeletedTargets)
{
    public DateTimeOffset? RetainUntilUtc { get; init; }

    public string? ErrorCode { get; init; }
}

public sealed record DeletionActor(string? Id, string Name);

public interface IManualDeletion
{
    Task<ManualDeletionResult> DeleteAsync(
        string artifactId,
        string? targetId,
        DeletionActor actor,
        CancellationToken cancellationToken = default);
}

public sealed partial class ManualDeletion : IManualDeletion
{
    private readonly IBackupCatalog _catalog;
    private readonly IStorageTargetStore _targets;
    private readonly IStorageProviderRegistry _providers;
    private readonly IAuditRecorder _audit;
    private readonly TimeProvider _time;
    private readonly ILogger<ManualDeletion> _logger;

    public ManualDeletion(
        IBackupCatalog catalog,
        IStorageTargetStore targets,
        IStorageProviderRegistry providers,
        IAuditRecorder audit,
        TimeProvider time,
        ILogger<ManualDeletion> logger)
    {
        _catalog = catalog;
        _targets = targets;
        _providers = providers;
        _audit = audit;
        _time = time;
        _logger = logger;
    }

    public async Task<ManualDeletionResult> DeleteAsync(
        string artifactId,
        string? targetId,
        DeletionActor actor,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(artifactId);
        ArgumentNullException.ThrowIfNull(actor);

        var artifact = await _catalog.GetArtifactAsync(artifactId, cancellationToken).ConfigureAwait(false);
        if (artifact is null)
        {
            return new ManualDeletionResult(ManualDeletionOutcome.NotFound, []);
        }

        var copies = (await _catalog.GetCopiesAsync(artifactId, cancellationToken).ConfigureAwait(false))
            .Where(c => c.State != CopyState.Deleted)
            .ToList();
        var selected = targetId is null
            ? copies
            : [.. copies.Where(c => string.Equals(c.TargetId, targetId, StringComparison.Ordinal))];
        if (targetId is not null && selected.Count == 0)
        {
            return new ManualDeletionResult(ManualDeletionOutcome.NotFound, []);
        }

        if (artifact.HeldUtc is not null)
        {
            return new ManualDeletionResult(ManualDeletionOutcome.Held, []);
        }

        if (await IsProtectedAsync(artifact, copies, selected, cancellationToken).ConfigureAwait(false))
        {
            return new ManualDeletionResult(ManualDeletionOutcome.NewestProtected, []);
        }

        var now = _time.GetUtcNow();
        var locked = selected.Where(c => c.RetainUntilUtc is { } until && until > now).ToList();
        if (locked.Count > 0)
        {
            return new ManualDeletionResult(ManualDeletionOutcome.Immutable, [])
            {
                RetainUntilUtc = locked.Max(c => c.RetainUntilUtc),
            };
        }

        var deleted = new List<string>();
        foreach (var copy in selected)
        {
            var failure = await DeleteCopyAsync(artifact, copy, actor, cancellationToken).ConfigureAwait(false);
            if (failure is not null)
            {
                return failure with { DeletedTargets = deleted };
            }

            deleted.Add(copy.TargetId);
        }

        return new ManualDeletionResult(ManualDeletionOutcome.Deleted, deleted);
    }

    private async Task<bool> IsProtectedAsync(
        CatalogArtifact artifact,
        IReadOnlyList<CatalogCopy> copies,
        IReadOnlyList<CatalogCopy> selected,
        CancellationToken cancellationToken)
    {
        var committed = await _catalog.ListAsync(
                new CatalogQuery { SourceId = artifact.SourceId, States = [CopyState.Committed] },
                cancellationToken)
            .ConfigureAwait(false);
        var newest = RetentionPlanner.NewestArtifactPerUnit(committed);
        if (!newest.TryGetValue(ArtifactNames.UnitKey(artifact), out var newestId)
            || !string.Equals(newestId, artifact.ArtifactId, StringComparison.Ordinal))
        {
            return false;
        }

        return !copies.Any(c => c.State == CopyState.Committed && !selected.Contains(c));
    }

    private async Task<ManualDeletionResult?> DeleteCopyAsync(
        CatalogArtifact artifact,
        CatalogCopy copy,
        DeletionActor actor,
        CancellationToken cancellationToken)
    {
        var target = await _targets.GetAsync(copy.TargetId, cancellationToken).ConfigureAwait(false);
        if (target is not null && copy.State is not CopyState.Missing)
        {
            try
            {
                var storage = _providers.Create(target);
                await using (storage.ConfigureAwait(false))
                {
                    if (copy.ManifestKey.Length > 0)
                    {
                        await storage.DeleteAsync(copy.ManifestKey, cancellationToken).ConfigureAwait(false);
                    }

                    foreach (var key in DataKeysOf(copy))
                    {
                        await storage.DeleteAsync(key, cancellationToken).ConfigureAwait(false);
                    }
                }
            }
            catch (StorageException ex) when (ex.Kind == StorageErrorKind.ImmutableRefused)
            {
                var until = ex.RetainUntilUtc ?? copy.RetainUntilUtc;
                await _catalog.UpsertCopyAsync(copy with { ErrorCode = ex.Code, RetainUntilUtc = until }, cancellationToken)
                    .ConfigureAwait(false);
                await RecordAsync(artifact, copy, actor, succeeded: false, ex.Code, cancellationToken).ConfigureAwait(false);
                return new ManualDeletionResult(ManualDeletionOutcome.Immutable, []) { RetainUntilUtc = until, ErrorCode = ex.Code };
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                LogDeleteFailed(ex, artifact.ArtifactId, copy.TargetId);
                var code = ex is StorageException storage ? storage.Code : StorageErrorCodes.Unspecified;
                await RecordAsync(artifact, copy, actor, succeeded: false, code, cancellationToken).ConfigureAwait(false);
                return new ManualDeletionResult(ManualDeletionOutcome.Failed, []) { ErrorCode = code };
            }
        }

        await _catalog.UpsertCopyAsync(
                copy with { State = CopyState.Deleted, StateChangedUtc = _time.GetUtcNow(), ErrorCode = null },
                cancellationToken)
            .ConfigureAwait(false);
        await RecordAsync(artifact, copy, actor, succeeded: true, null, cancellationToken).ConfigureAwait(false);
        return null;
    }

    private static List<string> DataKeysOf(CatalogCopy copy)
    {
        var keys = copy.Parts.Select(p => p.Key).ToList();
        if (copy.DataObjectKey is { } key && !keys.Contains(key, StringComparer.Ordinal))
        {
            keys.Add(key);
        }

        return keys;
    }

    private async Task RecordAsync(
        CatalogArtifact artifact,
        CatalogCopy copy,
        DeletionActor actor,
        bool succeeded,
        string? errorCode,
        CancellationToken cancellationToken)
    {
        var detail = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            ["targetId"] = copy.TargetId,
            ["artifactId"] = artifact.ArtifactId,
            ["sourceId"] = artifact.SourceId,
            ["unit"] = artifact.Unit,
        };
        if (errorCode is not null)
        {
            detail["error"] = errorCode;
        }

        await _audit.RecordAsync(
                new AuditEvent(AuditActions.CatalogCopyDeleted)
                {
                    ActorId = actor.Id,
                    ActorName = actor.Name,
                    TargetType = AuditTargetTypes.BackupCopy,
                    TargetId = copy.ArtifactId + "@" + copy.TargetId,
                    Succeeded = succeeded,
                    Detail = detail,
                },
                cancellationToken)
            .ConfigureAwait(false);
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Deleting the copy of {Artifact} on storage target {Target} failed.")]
    private partial void LogDeleteFailed(Exception exception, string artifact, string target);
}
