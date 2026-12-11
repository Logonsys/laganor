using Laganor.Core.Preflight;
using Laganor.Persistence.Json;
using Laganor.Persistence.Storage;
using Microsoft.EntityFrameworkCore;

namespace Laganor.Persistence.Profiles;

public sealed record StoredSourceCheckRun(string SourceId, DateTimeOffset RunUtc, string StartedBy, IReadOnlyList<PreflightCheck> Checks, long Version)
{
    public int Errors => Checks.Count(c => c.Status == CheckStatus.Error);

    public int Warnings => Checks.Count(c => c.Status is CheckStatus.Warning or CheckStatus.Skipped);
}

public interface ISourceCheckRunStore
{
    Task<StoredSourceCheckRun?> GetAsync(string sourceId, CancellationToken cancellationToken = default);

    Task<StoredSourceCheckRun> SaveAsync(
        string sourceId,
        DateTimeOffset runUtc,
        string startedBy,
        IReadOnlyList<PreflightCheck> checks,
        CancellationToken cancellationToken = default);
}

public sealed class SourceCheckRunStore : ISourceCheckRunStore
{
    private readonly IDbContextFactory<LaganorDbContext> _contexts;

    public SourceCheckRunStore(IDbContextFactory<LaganorDbContext> contexts)
    {
        ArgumentNullException.ThrowIfNull(contexts);
        _contexts = contexts;
    }

    public Task<StoredSourceCheckRun?> GetAsync(string sourceId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceId);
        return DbErrors.Guard(async () =>
        {
            var db = await _contexts.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
            await using (db.ConfigureAwait(false))
            {
                var row = await db.SourceCheckRuns.AsNoTracking()
                    .SingleOrDefaultAsync(r => r.SourceId == sourceId, cancellationToken)
                    .ConfigureAwait(false);
                return row is null ? null : ToStored(row);
            }
        });
    }

    public Task<StoredSourceCheckRun> SaveAsync(
        string sourceId,
        DateTimeOffset runUtc,
        string startedBy,
        IReadOnlyList<PreflightCheck> checks,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceId);
        ArgumentException.ThrowIfNullOrWhiteSpace(startedBy);
        ArgumentNullException.ThrowIfNull(checks);
        var actor = startedBy.Length > AuditLimits.MaxActorLength ? startedBy[..AuditLimits.MaxActorLength] : startedBy;
        return DbErrors.Guard(async () =>
        {
            var db = await _contexts.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
            await using (db.ConfigureAwait(false))
            {
                var entity = await db.SourceCheckRuns.SingleOrDefaultAsync(r => r.SourceId == sourceId, cancellationToken).ConfigureAwait(false);
                if (entity is null)
                {
                    entity = new SourceCheckRunEntity { SourceId = sourceId };
                    db.SourceCheckRuns.Add(entity);
                }

                entity.RunUtc = UtcMillisecondsConverter.Truncate(runUtc);
                entity.StartedBy = actor;
                entity.Checks = PersistenceJson.Serialize(checks);
                entity.Errors = checks.Count(c => c.Status == CheckStatus.Error);
                entity.Warnings = checks.Count(c => c.Status is CheckStatus.Warning or CheckStatus.Skipped);
                entity.Version++;
                await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
                return ToStored(entity);
            }
        });
    }

    private static StoredSourceCheckRun ToStored(SourceCheckRunEntity entity)
        => new(entity.SourceId, entity.RunUtc, entity.StartedBy, PersistenceJson.Deserialize<PreflightCheck[]>(entity.Checks), entity.Version);
}
