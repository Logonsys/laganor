using Laganor.Core.Catalog;
using Laganor.Persistence.Storage;
using Microsoft.EntityFrameworkCore;

namespace Laganor.Persistence.Catalog;

public sealed class ArtifactHolds : IArtifactHolds
{
    private readonly IDbContextFactory<LaganorDbContext> _contexts;

    public ArtifactHolds(IDbContextFactory<LaganorDbContext> contexts)
    {
        ArgumentNullException.ThrowIfNull(contexts);
        _contexts = contexts;
    }

    public Task<CatalogArtifact?> SetAsync(string artifactId, DateTimeOffset? heldUtc, string? heldBy, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(artifactId);
        return DbErrors.Guard(async () =>
        {
            var db = await _contexts.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
            await using (db.ConfigureAwait(false))
            {
                var entity = await db.CatalogArtifacts.SingleOrDefaultAsync(a => a.ArtifactId == artifactId, cancellationToken).ConfigureAwait(false);
                if (entity is null)
                {
                    return null;
                }

                entity.HeldUtc = heldUtc is { } held ? UtcMillisecondsConverter.Truncate(held) : null;
                entity.HeldBy = heldUtc is null ? null : heldBy;
                await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
                return CatalogMapping.ToArtifact(entity);
            }
        });
    }
}
