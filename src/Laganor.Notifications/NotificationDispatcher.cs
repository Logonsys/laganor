using System.Collections.Concurrent;
using Laganor.Core.Backup;
using Laganor.Core.Notifications;
using Laganor.Core.Secrets;
using Microsoft.Extensions.Logging;

namespace Laganor.Notifications;

public sealed class VaultNotificationSecrets(ISecretStore store) : INotificationSecretSource
{
    public string? GetString(string name) => store.GetString(name);
}

public sealed partial class NotificationDispatcher : INotifier, IAsyncDisposable
{
    public static IReadOnlyList<TimeSpan> RetryDelays { get; } = [TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(5)];

    private readonly INotificationChannelStore _channels;
    private readonly INotificationProviderRegistry _providers;
    private readonly INotificationSecretSource _secrets;
    private readonly NotificationRenderer _renderer;
    private readonly INotificationDeliveryLog _log;
    private readonly TimeProvider _time;
    private readonly ILogger<NotificationDispatcher> _logger;
    private readonly ConcurrentDictionary<long, Task> _running = new();
    private readonly CancellationTokenSource _stopping = new();
    private long _next;
    private int _disposed;

    public NotificationDispatcher(
        INotificationChannelStore channels,
        INotificationProviderRegistry providers,
        INotificationSecretSource secrets,
        NotificationRenderer renderer,
        INotificationDeliveryLog log,
        TimeProvider time,
        ILogger<NotificationDispatcher> logger)
    {
        ArgumentNullException.ThrowIfNull(channels);
        ArgumentNullException.ThrowIfNull(providers);
        ArgumentNullException.ThrowIfNull(secrets);
        ArgumentNullException.ThrowIfNull(renderer);
        ArgumentNullException.ThrowIfNull(log);
        ArgumentNullException.ThrowIfNull(time);
        ArgumentNullException.ThrowIfNull(logger);
        _channels = channels;
        _providers = providers;
        _secrets = secrets;
        _renderer = renderer;
        _log = log;
        _time = time;
        _logger = logger;
    }

    public void Publish(NotificationEvent notification)
    {
        ArgumentNullException.ThrowIfNull(notification);
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        var id = Interlocked.Increment(ref _next);
        var task = Task.Run(() => DeliverAsync(notification, _stopping.Token));
        _running[id] = task;
        _ = task.ContinueWith(_ => _running.TryRemove(id, out Task? _), CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    public async Task<NotificationDelivery> SendTestAsync(NotificationChannel channel, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(channel);
        var notification = new NotificationEvent(NotificationEventKinds.Test, NotificationSeverity.Information, _time.GetUtcNow());
        return await DeliverToAsync(channel, notification, retry: false, cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        await _stopping.CancelAsync().ConfigureAwait(false);
        try
        {
            await Task.WhenAll(_running.Values).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }

        _stopping.Dispose();
    }

    internal Task WhenIdleAsync() => Task.WhenAll(_running.Values);

    private async Task DeliverAsync(NotificationEvent notification, CancellationToken cancellationToken)
    {
        IReadOnlyList<NotificationChannel> channels;
        try
        {
            channels = await _channels.ListAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception ex)
        {
            LogChannelsUnavailable(ex, notification.Kind);
            return;
        }

        try
        {
            await Task.WhenAll(channels.Where(c => c.Carries(notification)).Select(c => DeliverToAsync(c, notification, retry: true, cancellationToken)))
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
    }

    private async Task<NotificationDelivery> DeliverToAsync(
        NotificationChannel channel,
        NotificationEvent notification,
        bool retry,
        CancellationToken cancellationToken)
    {
        var attempts = 0;
        string? code = null;
        string? detail = null;
        while (true)
        {
            attempts++;
            try
            {
                if (!_providers.TryResolve(channel.Kind, out var provider))
                {
                    throw new NotificationException(NotificationErrors.UnknownKind, transient: false, $"No provider handles channels of kind '{channel.Kind}'.");
                }

                await provider.SendAsync(channel, _renderer.Render(notification, channel.Culture), _secrets, cancellationToken).ConfigureAwait(false);
                code = null;
                detail = null;
                break;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                var failure = ex as NotificationException;
                code = failure?.Code ?? NotificationErrors.Failed;
                detail = failure?.Message;
                var transient = failure?.Transient ?? false;
                LogAttemptFailed(ex, channel.Id, notification.Kind, attempts, code);
                if (!retry || !transient || attempts > RetryDelays.Count)
                {
                    break;
                }

                await Task.Delay(RetryDelays[attempts - 1], _time, cancellationToken).ConfigureAwait(false);
            }
        }

        var delivery = new NotificationDelivery
        {
            ChannelId = channel.Id,
            ChannelName = channel.DisplayName,
            ChannelKind = channel.Kind,
            EventKind = notification.Kind,
            SourceId = notification.SourceId,
            Outcome = code is null ? NotificationDeliveryOutcomes.Delivered : NotificationDeliveryOutcomes.Failed,
            ErrorCode = code,
            Detail = detail,
            Attempts = attempts,
            OccurredUtc = notification.OccurredUtc,
            FinishedUtc = _time.GetUtcNow(),
        };
        try
        {
            await _log.AppendAsync(delivery, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            LogDeliveryNotRecorded(ex, channel.Id);
        }

        return delivery;
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Sending {EventKind} through notification channel {Channel} failed on attempt {Attempt} ({Code}).")]
    private partial void LogAttemptFailed(Exception exception, string channel, string eventKind, int attempt, string code);

    [LoggerMessage(Level = LogLevel.Error, Message = "The notification channels could not be read; {EventKind} was not sent.")]
    private partial void LogChannelsUnavailable(Exception exception, string eventKind);

    [LoggerMessage(Level = LogLevel.Error, Message = "The delivery through notification channel {Channel} could not be recorded.")]
    private partial void LogDeliveryNotRecorded(Exception exception, string channel);
}

public sealed class BackupRunNotifier(INotifier notifier) : IBackupNotifier
{
    public Task NotifyAsync(BackupRunReport report, CancellationToken cancellationToken = default)
    {
        if (BackupRunEvents.From(report) is { } notification)
        {
            notifier.Publish(notification);
        }

        return Task.CompletedTask;
    }
}
