using Laganor.Core.Notifications;
using Laganor.Persistence.Storage;
using Microsoft.EntityFrameworkCore;

namespace Laganor.Persistence.Notifications;

public sealed record ChannelDeliveryState(string ChannelId, NotificationDelivery Latest, DateTimeOffset? LastDeliveredUtc);

public interface INotificationDeliveryStore : INotificationDeliveryLog
{
    Task<Page<NotificationDelivery>> ListAsync(string? channelId, int offset, int limit, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<ChannelDeliveryState>> LatestPerChannelAsync(CancellationToken cancellationToken = default);
}

public sealed class NotificationDeliveryStore : INotificationDeliveryStore
{
    public const int MaxDetailLength = 300;
    public const int KeepPerChannel = 200;

    private readonly IDbContextFactory<LaganorDbContext> _contexts;

    public NotificationDeliveryStore(IDbContextFactory<LaganorDbContext> contexts)
    {
        ArgumentNullException.ThrowIfNull(contexts);
        _contexts = contexts;
    }

    public Task AppendAsync(NotificationDelivery delivery, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(delivery);
        return DbErrors.Guard(async () =>
        {
            var db = await _contexts.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
            await using (db.ConfigureAwait(false))
            {
                db.NotificationDeliveries.Add(new NotificationDeliveryEntity
                {
                    ChannelId = delivery.ChannelId,
                    ChannelName = delivery.ChannelName,
                    ChannelKind = delivery.ChannelKind,
                    EventKind = delivery.EventKind,
                    SourceId = delivery.SourceId,
                    Outcome = delivery.Outcome,
                    ErrorCode = delivery.ErrorCode,
                    Detail = delivery.Detail is { Length: > MaxDetailLength } detail ? detail[..MaxDetailLength] : delivery.Detail,
                    Attempts = delivery.Attempts,
                    OccurredUtc = UtcMillisecondsConverter.Truncate(delivery.OccurredUtc),
                    FinishedUtc = UtcMillisecondsConverter.Truncate(delivery.FinishedUtc),
                });
                await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
                var cut = await db.NotificationDeliveries.AsNoTracking()
                    .Where(d => d.ChannelId == delivery.ChannelId)
                    .OrderByDescending(d => d.Id)
                    .Skip(KeepPerChannel)
                    .Select(d => (long?)d.Id)
                    .FirstOrDefaultAsync(cancellationToken)
                    .ConfigureAwait(false);
                if (cut is { } oldest)
                {
                    await db.NotificationDeliveries.Where(d => d.ChannelId == delivery.ChannelId && d.Id <= oldest)
                        .ExecuteDeleteAsync(cancellationToken)
                        .ConfigureAwait(false);
                }

                return true;
            }
        });
    }

    public Task<Page<NotificationDelivery>> ListAsync(string? channelId, int offset, int limit, CancellationToken cancellationToken = default)
    {
        Paging.Validate(offset, limit);
        return DbErrors.Guard(async () =>
        {
            var db = await _contexts.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
            await using (db.ConfigureAwait(false))
            {
                var query = db.NotificationDeliveries.AsNoTracking();
                if (channelId is not null)
                {
                    query = query.Where(d => d.ChannelId == channelId);
                }

                var total = await query.CountAsync(cancellationToken).ConfigureAwait(false);
                var rows = await query.OrderByDescending(d => d.Id).Skip(offset).Take(limit).ToListAsync(cancellationToken).ConfigureAwait(false);
                return new Page<NotificationDelivery>([.. rows.Select(ToDelivery)], offset, limit, total);
            }
        });
    }

    public Task<IReadOnlyList<ChannelDeliveryState>> LatestPerChannelAsync(CancellationToken cancellationToken = default)
        => DbErrors.Guard<IReadOnlyList<ChannelDeliveryState>>(async () =>
        {
            var db = await _contexts.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
            await using (db.ConfigureAwait(false))
            {
                var latestIds = await db.NotificationDeliveries.AsNoTracking()
                    .GroupBy(d => d.ChannelId)
                    .Select(g => g.Max(d => d.Id))
                    .ToListAsync(cancellationToken)
                    .ConfigureAwait(false);
                var latest = await db.NotificationDeliveries.AsNoTracking()
                    .Where(d => latestIds.Contains(d.Id))
                    .ToListAsync(cancellationToken)
                    .ConfigureAwait(false);
                var delivered = await db.NotificationDeliveries.AsNoTracking()
                    .Where(d => d.Outcome == NotificationDeliveryOutcomes.Delivered)
                    .GroupBy(d => d.ChannelId)
                    .Select(g => new { ChannelId = g.Key, Id = g.Max(d => d.Id) })
                    .ToListAsync(cancellationToken)
                    .ConfigureAwait(false);
                var deliveredIds = delivered.Select(d => d.Id).ToList();
                var deliveredAt = await db.NotificationDeliveries.AsNoTracking()
                    .Where(d => deliveredIds.Contains(d.Id))
                    .Select(d => new { d.ChannelId, d.FinishedUtc })
                    .ToListAsync(cancellationToken)
                    .ConfigureAwait(false);
                return
                [
                    .. latest.OrderBy(d => d.ChannelId, StringComparer.Ordinal).Select(d => new ChannelDeliveryState(
                        d.ChannelId,
                        ToDelivery(d),
                        deliveredAt.FirstOrDefault(a => a.ChannelId == d.ChannelId)?.FinishedUtc)),
                ];
            }
        });

    private static NotificationDelivery ToDelivery(NotificationDeliveryEntity entity) => new()
    {
        Id = entity.Id,
        ChannelId = entity.ChannelId,
        ChannelName = entity.ChannelName,
        ChannelKind = entity.ChannelKind,
        EventKind = entity.EventKind,
        SourceId = entity.SourceId,
        Outcome = entity.Outcome,
        ErrorCode = entity.ErrorCode,
        Detail = entity.Detail,
        Attempts = entity.Attempts,
        OccurredUtc = entity.OccurredUtc,
        FinishedUtc = entity.FinishedUtc,
    };
}
