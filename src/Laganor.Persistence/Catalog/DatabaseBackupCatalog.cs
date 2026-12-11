using System.Text.Json;
using Laganor.Core.Catalog;
using Laganor.Persistence.Json;
using Laganor.Persistence.Storage;
using Microsoft.EntityFrameworkCore;

namespace Laganor.Persistence.Catalog;

public sealed class DatabaseBackupCatalog : IBackupCatalog
{
    private readonly IDbContextFactory<LaganorDbContext> _contexts;

    public DatabaseBackupCatalog(IDbContextFactory<LaganorDbContext> contexts)
    {
        ArgumentNullException.ThrowIfNull(contexts);
        _contexts = contexts;
    }

    public Task UpsertArtifactAsync(CatalogArtifact artifact, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(artifact);
        if (!ArtifactKeys.IsValidArtifactId(artifact.ArtifactId))
        {
            throw new PersistenceValidationException([new ValidationError("artifactId", ValidationCodes.InvalidFormat)]);
        }

        return DbErrors.Guard(async () =>
        {
            var db = await _contexts.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
            await using (db.ConfigureAwait(false))
            {
                var entity = await db.CatalogArtifacts.SingleOrDefaultAsync(a => a.ArtifactId == artifact.ArtifactId, cancellationToken)
                    .ConfigureAwait(false);
                if (entity is null)
                {
                    entity = new CatalogArtifactEntity();
                    db.CatalogArtifacts.Add(entity);
                }

                CatalogMapping.CopyTo(artifact, entity);
                await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            }
        });
    }

    public Task UpsertCopyAsync(CatalogCopy copy, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(copy);
        return DbErrors.Guard(async () =>
        {
            var db = await _contexts.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
            await using (db.ConfigureAwait(false))
            {
                if (!await db.CatalogArtifacts.AnyAsync(a => a.ArtifactId == copy.ArtifactId, cancellationToken).ConfigureAwait(false))
                {
                    throw new PersistenceException(
                        PersistenceErrors.NotFound,
                        $"Backup artifact '{copy.ArtifactId}' is not in the catalog.");
                }

                var entity = await db.CatalogCopies
                    .SingleOrDefaultAsync(c => c.ArtifactId == copy.ArtifactId && c.TargetId == copy.TargetId, cancellationToken)
                    .ConfigureAwait(false);
                if (entity is null)
                {
                    entity = new CatalogCopyEntity();
                    db.CatalogCopies.Add(entity);
                }

                CatalogMapping.CopyTo(copy, entity);
                await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            }
        });
    }

    public Task<CatalogArtifact?> GetArtifactAsync(string artifactId, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(artifactId);
        return DbErrors.Guard(async () =>
        {
            var db = await _contexts.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
            await using (db.ConfigureAwait(false))
            {
                var row = await db.CatalogArtifacts.AsNoTracking()
                    .SingleOrDefaultAsync(a => a.ArtifactId == artifactId, cancellationToken)
                    .ConfigureAwait(false);
                return row is null ? null : CatalogMapping.ToArtifact(row);
            }
        });
    }

    public Task<IReadOnlyList<CatalogCopy>> GetCopiesAsync(string artifactId, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(artifactId);
        return DbErrors.Guard<IReadOnlyList<CatalogCopy>>(async () =>
        {
            var db = await _contexts.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
            await using (db.ConfigureAwait(false))
            {
                var rows = await db.CatalogCopies.AsNoTracking()
                    .Where(c => c.ArtifactId == artifactId)
                    .OrderBy(c => c.TargetId)
                    .ToListAsync(cancellationToken)
                    .ConfigureAwait(false);
                return [.. rows.Select(CatalogMapping.ToCopy)];
            }
        });
    }

    public Task<IReadOnlyList<CatalogEntry>> ListAsync(CatalogQuery query, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        return DbErrors.Guard<IReadOnlyList<CatalogEntry>>(async () =>
        {
            var db = await _contexts.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
            await using (db.ConfigureAwait(false))
            {
                var copies = db.CatalogCopies.AsNoTracking();
                if (query.TargetId is { } targetId)
                {
                    copies = copies.Where(c => c.TargetId == targetId);
                }

                if (query.States is { Count: > 0 } states)
                {
                    var names = states.Select(CatalogMapping.Name).ToList();
                    copies = copies.Where(c => names.Contains(c.State));
                }

                var artifacts = db.CatalogArtifacts.AsNoTracking();
                if (query.SourceId is { } sourceId)
                {
                    artifacts = artifacts.Where(a => a.SourceId == sourceId);
                }

                if (query.Unit is { } unit)
                {
                    artifacts = artifacts.Where(a => a.Unit == unit);
                }

                if (query.UnitKind is { } unitKind)
                {
                    artifacts = artifacts.Where(a => a.UnitKind == unitKind);
                }

                var rows = await copies
                    .Join(artifacts, c => c.ArtifactId, a => a.ArtifactId, (c, a) => new { Copy = c, Artifact = a })
                    .OrderBy(r => r.Artifact.StartedUtc)
                    .ThenBy(r => r.Artifact.ArtifactId)
                    .ThenBy(r => r.Copy.TargetId)
                    .ToListAsync(cancellationToken)
                    .ConfigureAwait(false);
                return [.. rows.Select(r => new CatalogEntry(CatalogMapping.ToArtifact(r.Artifact), CatalogMapping.ToCopy(r.Copy)))];
            }
        });
    }
}

internal static class CatalogMapping
{
    private static readonly Dictionary<string, CopyState> _states =
        Enum.GetValues<CopyState>().ToDictionary(Name, s => s, StringComparer.Ordinal);

    public static string Name(CopyState state) => JsonNamingPolicy.KebabCaseLower.ConvertName(state.ToString());

    public static CopyState ParseState(string name)
        => _states.TryGetValue(name, out var state)
            ? state
            : throw new PersistenceException($"'{name}' is not a known copy state in the catalog.");

    public static void CopyTo(CatalogArtifact artifact, CatalogArtifactEntity entity)
    {
        entity.ArtifactId = artifact.ArtifactId;
        entity.SourceId = artifact.SourceId;
        entity.EngineId = artifact.EngineId;
        entity.Unit = artifact.Unit;
        entity.UnitKind = artifact.UnitKind;
        entity.BackupKind = artifact.BackupKind;
        entity.MethodId = artifact.MethodId;
        entity.StartedUtc = UtcMillisecondsConverter.Truncate(artifact.StartedUtc);
        entity.FinishedUtc = UtcMillisecondsConverter.Truncate(artifact.FinishedUtc);
        entity.PlaintextSize = artifact.PlaintextSize;
        entity.PlaintextSha256 = artifact.PlaintextSha256;
        entity.Encrypted = artifact.Encrypted;
        entity.KeyId = artifact.KeyId;
        entity.ChunkSize = artifact.ChunkSize;
        entity.ProductVersion = artifact.ProductVersion;
        entity.ParentArtifactId = artifact.ParentArtifactId;
        entity.CopyOnly = artifact.CopyOnly;
        entity.JobId = artifact.JobId;
        entity.EngineMetadata = artifact.EngineMetadata;
        entity.Parts = PersistenceJson.Serialize(artifact.Parts);
    }

    public static void CopyTo(CatalogCopy copy, CatalogCopyEntity entity)
    {
        entity.ArtifactId = copy.ArtifactId;
        entity.TargetId = copy.TargetId;
        entity.State = Name(copy.State);
        entity.ManifestKey = copy.ManifestKey;
        entity.DataObjectKey = copy.DataObjectKey;
        entity.CiphertextSize = copy.CiphertextSize;
        entity.CiphertextSha256 = copy.CiphertextSha256;
        entity.Parts = PersistenceJson.Serialize(copy.Parts);
        entity.CreatedUtc = UtcMillisecondsConverter.Truncate(copy.CreatedUtc);
        entity.CommittedUtc = copy.CommittedUtc is { } committed ? UtcMillisecondsConverter.Truncate(committed) : null;
        entity.StateChangedUtc = UtcMillisecondsConverter.Truncate(copy.StateChangedUtc);
        entity.ErrorCode = copy.ErrorCode;
        entity.RetainUntilUtc = copy.RetainUntilUtc is { } retain ? UtcMillisecondsConverter.Truncate(retain) : null;
        entity.VerifiedUtc = copy.VerifiedUtc is { } verified ? UtcMillisecondsConverter.Truncate(verified) : null;
    }

    public static CatalogArtifact ToArtifact(CatalogArtifactEntity entity) => new()
    {
        ArtifactId = entity.ArtifactId,
        SourceId = entity.SourceId,
        EngineId = entity.EngineId,
        Unit = entity.Unit,
        UnitKind = entity.UnitKind,
        BackupKind = entity.BackupKind,
        MethodId = entity.MethodId,
        StartedUtc = entity.StartedUtc,
        FinishedUtc = entity.FinishedUtc,
        PlaintextSize = entity.PlaintextSize,
        PlaintextSha256 = entity.PlaintextSha256,
        Encrypted = entity.Encrypted,
        KeyId = entity.KeyId,
        ChunkSize = entity.ChunkSize,
        ProductVersion = entity.ProductVersion,
        ParentArtifactId = entity.ParentArtifactId,
        CopyOnly = entity.CopyOnly,
        JobId = entity.JobId,
        HeldUtc = entity.HeldUtc,
        HeldBy = entity.HeldBy,
        EngineMetadata = entity.EngineMetadata,
        Parts = PersistenceJson.Deserialize<List<ArtifactPart>>(entity.Parts),
    };

    public static CatalogCopy ToCopy(CatalogCopyEntity entity) => new()
    {
        ArtifactId = entity.ArtifactId,
        TargetId = entity.TargetId,
        State = ParseState(entity.State),
        ManifestKey = entity.ManifestKey,
        DataObjectKey = entity.DataObjectKey,
        CiphertextSize = entity.CiphertextSize,
        CiphertextSha256 = entity.CiphertextSha256,
        Parts = PersistenceJson.Deserialize<List<CopyPart>>(entity.Parts),
        CreatedUtc = entity.CreatedUtc,
        CommittedUtc = entity.CommittedUtc,
        StateChangedUtc = entity.StateChangedUtc,
        ErrorCode = entity.ErrorCode,
        RetainUntilUtc = entity.RetainUntilUtc,
        VerifiedUtc = entity.VerifiedUtc,
    };
}
