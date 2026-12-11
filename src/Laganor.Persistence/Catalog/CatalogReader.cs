using Laganor.Core.Catalog;
using Laganor.Persistence.Storage;
using Microsoft.EntityFrameworkCore;

namespace Laganor.Persistence.Catalog;

public sealed record ArtifactQuery
{
    public string? SourceId { get; init; }

    public string? Unit { get; init; }

    public string? UnitKind { get; init; }

    public string? BackupKind { get; init; }

    public string? TargetId { get; init; }

    public CopyState? CopyState { get; init; }

    public DateTimeOffset? FromUtc { get; init; }

    public DateTimeOffset? ToUtc { get; init; }

    public string? KeyId { get; init; }

    public int Offset { get; init; }

    public int Limit { get; init; } = Paging.DefaultLimit;
}

public sealed record ArtifactWithCopies(CatalogArtifact Artifact, IReadOnlyList<CatalogCopy> Copies);

public sealed record TargetCopyCounts(string TargetId, int Committed, int Failed, int Missing, int Uploading, long CommittedBytes);

public sealed record ArtifactKey(string ArtifactId, DateTimeOffset StartedUtc, bool EverStored);

public sealed record KeyUsage(string KeyId, int Artifacts, int LiveArtifacts, int LiveCopies, IReadOnlyList<string> Sources, IReadOnlyList<string> Targets);

public sealed record SourceCatalogStats(string SourceId, int Artifacts, long CommittedPlaintextBytes, DateTimeOffset? NewestArtifactUtc);

public interface ICatalogReader
{
    Task<Page<ArtifactWithCopies>> QueryAsync(ArtifactQuery query, CancellationToken cancellationToken = default);

    Task<IReadOnlyDictionary<string, int>> CountArtifactsByKeyAsync(CancellationToken cancellationToken = default);

    Task<IReadOnlyList<KeyUsage>> KeyUsageAsync(CancellationToken cancellationToken = default);

    Task<int> CountLiveCopiesOnTargetAsync(string targetId, CancellationToken cancellationToken = default);

    Task<int> MarkCopiesOfTargetAsync(string targetId, string errorCode, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<TargetCopyCounts>> CountCopiesPerTargetAsync(CancellationToken cancellationToken = default);

    Task<IReadOnlyList<SourceCatalogStats>> SourceStatsAsync(CancellationToken cancellationToken = default);

    Task<IReadOnlyList<ArtifactKey>> ListArtifactKeysAsync(string sourceId, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<ArtifactWithCopies>> GetManyAsync(IReadOnlyCollection<string> artifactIds, CancellationToken cancellationToken = default);
}

public sealed class CatalogReader : ICatalogReader
{
    private readonly IDbContextFactory<LaganorDbContext> _contexts;
    private readonly TimeProvider _time;

    public CatalogReader(IDbContextFactory<LaganorDbContext> contexts, TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(contexts);
        ArgumentNullException.ThrowIfNull(time);
        _contexts = contexts;
        _time = time;
    }

    public Task<Page<ArtifactWithCopies>> QueryAsync(ArtifactQuery query, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        Paging.Validate(query.Offset, query.Limit);
        return DbErrors.Guard(async () =>
        {
            var db = await _contexts.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
            await using (db.ConfigureAwait(false))
            {
                var filtered = Filter(db.CatalogArtifacts.AsNoTracking(), query);
                var total = await filtered.CountAsync(cancellationToken).ConfigureAwait(false);
                var rows = await filtered
                    .OrderByDescending(a => a.StartedUtc)
                    .ThenByDescending(a => a.ArtifactId)
                    .Skip(query.Offset)
                    .Take(query.Limit)
                    .Include(a => a.Copies)
                    .AsSplitQuery()
                    .ToListAsync(cancellationToken)
                    .ConfigureAwait(false);
                return new Page<ArtifactWithCopies>(
                    [.. rows.Select(r => new ArtifactWithCopies(
                        CatalogMapping.ToArtifact(r),
                        [.. r.Copies.OrderBy(c => c.TargetId, StringComparer.Ordinal).Select(CatalogMapping.ToCopy)]))],
                    query.Offset,
                    query.Limit,
                    total);
            }
        });
    }

    public Task<IReadOnlyDictionary<string, int>> CountArtifactsByKeyAsync(CancellationToken cancellationToken = default)
        => DbErrors.Guard<IReadOnlyDictionary<string, int>>(async () =>
        {
            var db = await _contexts.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
            await using (db.ConfigureAwait(false))
            {
                var counts = await db.CatalogArtifacts.AsNoTracking()
                    .Where(a => a.KeyId != null)
                    .GroupBy(a => a.KeyId!)
                    .Select(g => new { KeyId = g.Key, Count = g.Count() })
                    .ToListAsync(cancellationToken)
                    .ConfigureAwait(false);
                return counts.ToDictionary(c => c.KeyId, c => c.Count, StringComparer.Ordinal);
            }
        });

    public Task<IReadOnlyList<KeyUsage>> KeyUsageAsync(CancellationToken cancellationToken = default)
    {
        string[] live = [CatalogMapping.Name(CopyState.Committed), CatalogMapping.Name(CopyState.Uploading), CatalogMapping.Name(CopyState.Missing)];
        return DbErrors.Guard<IReadOnlyList<KeyUsage>>(async () =>
        {
            var db = await _contexts.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
            await using (db.ConfigureAwait(false))
            {
                var artifacts = await db.CatalogArtifacts.AsNoTracking()
                    .Where(a => a.KeyId != null)
                    .GroupBy(a => a.KeyId!)
                    .Select(g => new { KeyId = g.Key, Count = g.Count() })
                    .ToListAsync(cancellationToken)
                    .ConfigureAwait(false);
                var copies = await db.CatalogCopies.AsNoTracking()
                    .Where(c => live.Contains(c.State))
                    .Join(db.CatalogArtifacts.Where(a => a.KeyId != null), c => c.ArtifactId, a => a.ArtifactId, (c, a) => new { KeyId = a.KeyId!, a.ArtifactId, a.SourceId, c.TargetId })
                    .ToListAsync(cancellationToken)
                    .ConfigureAwait(false);
                var byKey = copies.GroupBy(c => c.KeyId, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal);
                return
                [
                    .. artifacts.OrderBy(a => a.KeyId, StringComparer.Ordinal).Select(a =>
                    {
                        var rows = byKey.GetValueOrDefault(a.KeyId) ?? [];
                        return new KeyUsage(
                            a.KeyId,
                            a.Count,
                            rows.Select(r => r.ArtifactId).Distinct(StringComparer.Ordinal).Count(),
                            rows.Count,
                            [.. rows.Select(r => r.SourceId).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)],
                            [.. rows.Select(r => r.TargetId).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)]);
                    }),
                ];
            }
        });
    }

    public Task<int> CountLiveCopiesOnTargetAsync(string targetId, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(targetId);
        var deleted = CatalogMapping.Name(CopyState.Deleted);
        return DbErrors.Guard(async () =>
        {
            var db = await _contexts.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
            await using (db.ConfigureAwait(false))
            {
                return await db.CatalogCopies.AsNoTracking()
                    .CountAsync(c => c.TargetId == targetId && c.State != deleted, cancellationToken)
                    .ConfigureAwait(false);
            }
        });
    }

    public Task<int> MarkCopiesOfTargetAsync(string targetId, string errorCode, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(targetId);
        ArgumentException.ThrowIfNullOrWhiteSpace(errorCode);
        var deleted = CatalogMapping.Name(CopyState.Deleted);
        var missing = CatalogMapping.Name(CopyState.Missing);
        var now = UtcMillisecondsConverter.Truncate(_time.GetUtcNow());
        return DbErrors.Guard(async () =>
        {
            var db = await _contexts.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
            await using (db.ConfigureAwait(false))
            {
                return await db.CatalogCopies
                    .Where(c => c.TargetId == targetId && c.State != deleted)
                    .ExecuteUpdateAsync(
                        s => s.SetProperty(c => c.State, missing)
                            .SetProperty(c => c.ErrorCode, errorCode)
                            .SetProperty(c => c.StateChangedUtc, now),
                        cancellationToken)
                    .ConfigureAwait(false);
            }
        });
    }

    public Task<IReadOnlyList<TargetCopyCounts>> CountCopiesPerTargetAsync(CancellationToken cancellationToken = default)
        => DbErrors.Guard<IReadOnlyList<TargetCopyCounts>>(async () =>
        {
            var db = await _contexts.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
            await using (db.ConfigureAwait(false))
            {
                var rows = await db.CatalogCopies.AsNoTracking()
                    .GroupBy(c => new { c.TargetId, c.State })
                    .Select(g => new { g.Key.TargetId, g.Key.State, Count = g.Count(), Bytes = g.Sum(c => c.CiphertextSize) })
                    .ToListAsync(cancellationToken)
                    .ConfigureAwait(false);
                return
                [
                    .. rows.GroupBy(r => r.TargetId, StringComparer.Ordinal)
                        .OrderBy(g => g.Key, StringComparer.Ordinal)
                        .Select(g => new TargetCopyCounts(
                            g.Key,
                            g.Where(r => r.State == CatalogMapping.Name(CopyState.Committed)).Sum(r => r.Count),
                            g.Where(r => r.State == CatalogMapping.Name(CopyState.Failed)).Sum(r => r.Count),
                            g.Where(r => r.State == CatalogMapping.Name(CopyState.Missing)).Sum(r => r.Count),
                            g.Where(r => r.State == CatalogMapping.Name(CopyState.Uploading)).Sum(r => r.Count),
                            g.Where(r => r.State == CatalogMapping.Name(CopyState.Committed)).Sum(r => r.Bytes))),
                ];
            }
        });

    public Task<IReadOnlyList<SourceCatalogStats>> SourceStatsAsync(CancellationToken cancellationToken = default)
    {
        var committed = CatalogMapping.Name(CopyState.Committed);
        return DbErrors.Guard<IReadOnlyList<SourceCatalogStats>>(async () =>
        {
            var db = await _contexts.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
            await using (db.ConfigureAwait(false))
            {
                var rows = await db.CatalogArtifacts.AsNoTracking()
                    .Where(a => a.Copies.Any(c => c.State == committed))
                    .Select(a => new { a.SourceId, a.PlaintextSize, a.StartedUtc })
                    .ToListAsync(cancellationToken)
                    .ConfigureAwait(false);
                return
                [
                    .. rows.GroupBy(r => r.SourceId, StringComparer.Ordinal)
                        .OrderBy(g => g.Key, StringComparer.Ordinal)
                        .Select(g => new SourceCatalogStats(g.Key, g.Count(), g.Sum(r => r.PlaintextSize), g.Max(r => r.StartedUtc))),
                ];
            }
        });
    }

    public Task<IReadOnlyList<ArtifactKey>> ListArtifactKeysAsync(string sourceId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceId);
        var stored = new[] { CopyState.Committed, CopyState.Missing, CopyState.Deleted }.Select(CatalogMapping.Name).ToList();
        return DbErrors.Guard<IReadOnlyList<ArtifactKey>>(async () =>
        {
            var db = await _contexts.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
            await using (db.ConfigureAwait(false))
            {
                var rows = await db.CatalogArtifacts.AsNoTracking()
                    .Where(a => a.SourceId == sourceId)
                    .Select(a => new { a.ArtifactId, a.StartedUtc, Stored = a.Copies.Any(c => stored.Contains(c.State)) })
                    .ToListAsync(cancellationToken)
                    .ConfigureAwait(false);
                return [.. rows.Select(r => new ArtifactKey(r.ArtifactId, r.StartedUtc, r.Stored))];
            }
        });
    }

    public Task<IReadOnlyList<ArtifactWithCopies>> GetManyAsync(IReadOnlyCollection<string> artifactIds, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(artifactIds);
        if (artifactIds.Count == 0)
        {
            return Task.FromResult<IReadOnlyList<ArtifactWithCopies>>([]);
        }

        var wanted = artifactIds.Distinct(StringComparer.Ordinal).ToList();
        return DbErrors.Guard<IReadOnlyList<ArtifactWithCopies>>(async () =>
        {
            var db = await _contexts.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
            await using (db.ConfigureAwait(false))
            {
                var rows = await db.CatalogArtifacts.AsNoTracking()
                    .Where(a => wanted.Contains(a.ArtifactId))
                    .Include(a => a.Copies)
                    .AsSplitQuery()
                    .ToListAsync(cancellationToken)
                    .ConfigureAwait(false);
                return
                [
                    .. rows.Select(r => new ArtifactWithCopies(
                        CatalogMapping.ToArtifact(r),
                        [.. r.Copies.OrderBy(c => c.TargetId, StringComparer.Ordinal).Select(CatalogMapping.ToCopy)])),
                ];
            }
        });
    }

    private static IQueryable<CatalogArtifactEntity> Filter(IQueryable<CatalogArtifactEntity> artifacts, ArtifactQuery query)
    {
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

        if (query.BackupKind is { } backupKind)
        {
            artifacts = artifacts.Where(a => a.BackupKind == backupKind);
        }

        if (query.KeyId is { } keyId)
        {
            artifacts = artifacts.Where(a => a.KeyId == keyId);
        }

        if (query.FromUtc is { } from)
        {
            artifacts = artifacts.Where(a => a.StartedUtc >= from);
        }

        if (query.ToUtc is { } to)
        {
            artifacts = artifacts.Where(a => a.StartedUtc < to);
        }

        var state = query.CopyState is { } copyState ? CatalogMapping.Name(copyState) : null;
        if (query.TargetId is { } targetId)
        {
            artifacts = state is null
                ? artifacts.Where(a => a.Copies.Any(c => c.TargetId == targetId))
                : artifacts.Where(a => a.Copies.Any(c => c.TargetId == targetId && c.State == state));
        }
        else if (state is not null)
        {
            artifacts = artifacts.Where(a => a.Copies.Any(c => c.State == state));
        }

        return artifacts;
    }
}
