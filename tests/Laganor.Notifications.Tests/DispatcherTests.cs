using System.Collections.Concurrent;
using Laganor.Core.Notifications;
using Laganor.Storage.Contract;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Laganor.Notifications.Tests;

public sealed class DispatcherTests : IAsyncDisposable
{
    private readonly TestTimeProvider _time = new(Samples.Now);
    private readonly ScriptedProvider _provider = new();
    private readonly Channels _channels = new();
    private readonly Deliveries _log = new();
    private readonly NotificationDispatcher _dispatcher;

    public DispatcherTests()
    {
        _dispatcher = new NotificationDispatcher(
            _channels,
            new NotificationProviderRegistry([_provider]),
            new MemorySecrets(),
            new NotificationRenderer(null, "host"),
            _log,
            _time,
            NullLogger<NotificationDispatcher>.Instance);
    }

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public ValueTask DisposeAsync() => _dispatcher.DisposeAsync();

    private async Task WaitForTimerAsync()
    {
        while (_time.PendingTimers == 0)
        {
            await Task.Delay(5, Token);
        }
    }

    private NotificationChannel Add(string id, Action<NotificationChannel>? change = null)
    {
        var channel = Samples.Channel(ScriptedProvider.ProviderKind, id);
        channel.Name = id;
        change?.Invoke(channel);
        _channels.Items.Add(channel);
        return channel;
    }

    [Fact]
    public async Task AnEventGoesToEveryEnabledChannelThatCarriesItInTheLanguageOfTheChannel()
    {
        Add("all");
        Add("turkish", c => c.Language = "tr");
        Add("off", c => c.Enabled = false);
        Add("successes", c => c.Events = [NotificationEventKinds.BackupSucceeded]);
        Add("crm-only", c => c.SourceIds = ["crm"]);
        Add("erp-only", c => c.SourceIds = ["erp"]);

        _dispatcher.Publish(Samples.FailedBackup());
        await _dispatcher.WhenIdleAsync();

        Assert.Equal(["all", "erp-only", "turkish"], _provider.Sent.Select(s => s.Channel).Order());
        Assert.StartsWith("Yedekleme", _provider.Sent.Single(s => s.Channel == "turkish").Message.Subject, StringComparison.Ordinal);
        Assert.All(_log.Items, d => Assert.Equal(NotificationDeliveryOutcomes.Delivered, d.Outcome));
        Assert.All(_log.Items, d => Assert.Equal((1, "erp", NotificationEventKinds.BackupPartial), (d.Attempts, d.SourceId, d.EventKind)));
    }

    [Fact]
    public async Task AFailedAttemptIsLoggedWithTheEventAndTheChannel()
    {
        var logger = new CapturingLogger();
        await using var dispatcher = new NotificationDispatcher(
            _channels,
            new NotificationProviderRegistry([_provider]),
            new MemorySecrets(),
            new NotificationRenderer(null, "host"),
            _log,
            _time,
            logger);
        Add("ops");
        _provider.Failures.Enqueue(new NotificationException(NotificationErrors.Rejected, transient: false, "403"));

        dispatcher.Publish(Samples.FailedBackup());
        await dispatcher.WhenIdleAsync();

        var line = Assert.Single(logger.Messages, m => m.Contains("through notification channel", StringComparison.Ordinal));
        Assert.Equal("Sending " + NotificationEventKinds.BackupPartial + " through notification channel ops failed on attempt 1 (" + NotificationErrors.Rejected + ").", line);
    }

    [Fact]
    public async Task ATemporaryFailureIsRetriedAfterEachWaitAndRecordedOnce()
    {
        Add("ops");
        _provider.Failures.Enqueue(new NotificationException(NotificationErrors.Unreachable, transient: true, "ConnectionRefused"));
        _provider.Failures.Enqueue(new NotificationException(NotificationErrors.TimedOut, transient: true, "slow"));

        _dispatcher.Publish(Samples.FailedBackup());
        await WaitForTimerAsync();
        Assert.Equal(1, _provider.Attempts);
        _time.Advance(NotificationDispatcher.RetryDelays[0]);
        while (_provider.Attempts < 2)
        {
            await Task.Delay(5, Token);
        }

        await WaitForTimerAsync();
        _time.Advance(NotificationDispatcher.RetryDelays[1]);
        await _dispatcher.WhenIdleAsync();

        var delivery = Assert.Single(_log.Items);
        Assert.Equal((NotificationDeliveryOutcomes.Delivered, 3), (delivery.Outcome, delivery.Attempts));
        Assert.Null(delivery.ErrorCode);
        Assert.Single(_provider.Sent);
    }

    [Fact]
    public async Task AfterTheLastRetryTheFailureIsRecordedWithItsCode()
    {
        Add("ops");
        for (var i = 0; i <= NotificationDispatcher.RetryDelays.Count; i++)
        {
            _provider.Failures.Enqueue(new NotificationException(NotificationErrors.Unreachable, transient: true, "ConnectionRefused"));
        }

        _dispatcher.Publish(Samples.FailedBackup());
        foreach (var delay in NotificationDispatcher.RetryDelays)
        {
            await WaitForTimerAsync();
            _time.Advance(delay);
        }

        await _dispatcher.WhenIdleAsync();

        var delivery = Assert.Single(_log.Items);
        Assert.Equal((NotificationDeliveryOutcomes.Failed, NotificationErrors.Unreachable, "ConnectionRefused", 3), (delivery.Outcome, delivery.ErrorCode, delivery.Detail, delivery.Attempts));
        Assert.Empty(_provider.Sent);
    }

    [Fact]
    public async Task APermanentFailureIsNotRetriedAndDoesNotHoldBackOtherChannels()
    {
        Add("broken");
        Add("fine");
        _provider.FailFor["broken"] = new NotificationException(NotificationErrors.AuthenticationFailed, transient: false, "HTTP 403");

        _dispatcher.Publish(Samples.FailedBackup());
        await _dispatcher.WhenIdleAsync();

        Assert.Equal(0, _time.PendingTimers);
        Assert.Equal(["fine"], _provider.Sent.Select(s => s.Channel));
        var failed = _log.Items.Single(d => d.ChannelId == "broken");
        Assert.Equal((NotificationDeliveryOutcomes.Failed, NotificationErrors.AuthenticationFailed, 1), (failed.Outcome, failed.ErrorCode, failed.Attempts));
    }

    [Fact]
    public async Task ATestMessageIsSentOnceToAChannelEvenWhenItIsSwitchedOffAndItsResultIsReturned()
    {
        var channel = Add("ops", c => c.Enabled = false);
        _provider.Failures.Enqueue(new NotificationException(NotificationErrors.Unreachable, transient: true, "ConnectionRefused"));

        var failed = await _dispatcher.SendTestAsync(channel, Token);
        var delivered = await _dispatcher.SendTestAsync(channel, Token);

        Assert.Equal((NotificationDeliveryOutcomes.Failed, NotificationErrors.Unreachable, 1), (failed.Outcome, failed.ErrorCode, failed.Attempts));
        Assert.Equal(NotificationDeliveryOutcomes.Delivered, delivered.Outcome);
        Assert.Equal(NotificationEventKinds.Test, Assert.Single(_provider.Sent).Message.Event.Kind);
        Assert.Equal("Test message from Laganor on host", _provider.Sent.Single().Message.Subject);
        Assert.Equal(2, _log.Items.Count);
    }

    [Fact]
    public async Task StoppingEndsAWaitingRetryWithoutRecordingADelivery()
    {
        Add("ops");
        _provider.Failures.Enqueue(new NotificationException(NotificationErrors.Unreachable, transient: true, "ConnectionRefused"));
        _dispatcher.Publish(Samples.FailedBackup());
        await WaitForTimerAsync();

        await _dispatcher.DisposeAsync();
        _dispatcher.Publish(Samples.FailedBackup());

        Assert.Empty(_log.Items);
        Assert.Equal(1, _provider.Attempts);
    }

    private sealed class Channels : INotificationChannelStore
    {
        public List<NotificationChannel> Items { get; } = [];

        public Task<IReadOnlyList<NotificationChannel>> ListAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<NotificationChannel>>([.. Items]);

        public Task<NotificationChannel?> GetAsync(string id, CancellationToken cancellationToken = default)
            => Task.FromResult(Items.FirstOrDefault(c => c.Id == id));
    }

    private sealed class Deliveries : INotificationDeliveryLog
    {
        private readonly ConcurrentQueue<NotificationDelivery> _items = new();

        public IReadOnlyList<NotificationDelivery> Items => [.. _items];

        public Task AppendAsync(NotificationDelivery delivery, CancellationToken cancellationToken = default)
        {
            _items.Enqueue(delivery);
            return Task.CompletedTask;
        }
    }

    private sealed class ScriptedProvider : INotificationProvider
    {
        public const string ProviderKind = "scripted";
        private readonly ConcurrentQueue<(string Channel, NotificationMessage Message)> _sent = new();
        private int _attempts;

        public string Kind => ProviderKind;

        public NotificationProviderDescription Description { get; } = new();

        public ConcurrentQueue<Exception> Failures { get; } = new();

        public ConcurrentDictionary<string, Exception> FailFor { get; } = new(StringComparer.Ordinal);

        public IReadOnlyList<(string Channel, NotificationMessage Message)> Sent => [.. _sent];

        public int Attempts => Volatile.Read(ref _attempts);

        public IReadOnlyList<NotificationDiagnostic> Validate(NotificationChannel channel) => [];

        public Task SendAsync(NotificationChannel channel, NotificationMessage message, INotificationSecretSource secrets, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _attempts);
            if (FailFor.TryGetValue(channel.Id, out var always))
            {
                return Task.FromException(always);
            }

            if (Failures.TryDequeue(out var failure))
            {
                return Task.FromException(failure);
            }

            _sent.Enqueue((channel.Id, message));
            return Task.CompletedTask;
        }
    }
}

internal sealed class CapturingLogger : Microsoft.Extensions.Logging.ILogger<NotificationDispatcher>
{
    public ConcurrentQueue<string> Messages { get; } = new();

    public IDisposable? BeginScope<TState>(TState state)
        where TState : notnull => null;

    public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;

    public void Log<TState>(Microsoft.Extensions.Logging.LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        => Messages.Enqueue(formatter(state, exception));
}
