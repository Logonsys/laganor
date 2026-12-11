using Laganor.Core.Configuration;
using Laganor.Core.Notifications;
using Laganor.Core.Secrets;
using Laganor.Notifications;
using Laganor.Persistence;
using Microsoft.Extensions.Options;

namespace Laganor.Server.Scheduling;

public static class HeartbeatStates
{
    public const string Disabled = "disabled";
    public const string NotConfigured = "not-configured";
    public const string NotSentYet = "not-sent-yet";
    public const string Sent = "sent";
    public const string Failed = "failed";
    public const string Withheld = "withheld";
}

public sealed record HeartbeatStatus(string State)
{
    public bool AddressSet { get; init; }

    public string? AddressHost { get; init; }

    public DateTimeOffset? LastAttemptUtc { get; init; }

    public DateTimeOffset? LastSentUtc { get; init; }

    public string? ErrorCode { get; init; }

    public int? OpenAlarms { get; init; }
}

public sealed partial class HeartbeatService : BackgroundService
{
    private readonly IOptionsMonitor<LaganorOptions> _options;
    private readonly ISecretStore _secrets;
    private readonly ISecretVault _vault;
    private readonly HttpDelivery _http;
    private readonly JobAlarmWatcher _alarms;
    private readonly TimeProvider _time;
    private readonly ILogger<HeartbeatService> _logger;
    private readonly Lock _gate = new();
    private CancellationTokenSource _wake = new();
    private IDisposable? _subscription;
    private DateTimeOffset? _lastAttemptUtc;
    private DateTimeOffset? _lastSentUtc;
    private string? _errorCode;
    private bool _withheld;
    private int _beats;

    public HeartbeatService(
        IOptionsMonitor<LaganorOptions> options,
        ISecretStore secrets,
        ISecretVault vault,
        HttpDelivery http,
        JobAlarmWatcher alarms,
        TimeProvider time,
        ILogger<HeartbeatService> logger)
    {
        _options = options;
        _secrets = secrets;
        _vault = vault;
        _http = http;
        _alarms = alarms;
        _time = time;
        _logger = logger;
    }

    public int CompletedBeats => Volatile.Read(ref _beats);

    public override Task StartAsync(CancellationToken cancellationToken)
    {
        _subscription = _options.OnChange((_, _) => Wake());
        return base.StartAsync(cancellationToken);
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        _subscription?.Dispose();
        await base.StopAsync(cancellationToken).ConfigureAwait(false);
    }

    public override void Dispose()
    {
        _subscription?.Dispose();
        _wake.Dispose();
        base.Dispose();
    }

    public void Wake()
    {
        try
        {
            _wake.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    public HeartbeatStatus GetStatus()
    {
        var options = _options.CurrentValue.Heartbeat;
        var address = ReadAddress();
        var host = address is not null && Uri.TryCreate(address, UriKind.Absolute, out var parsed) ? parsed.Host : null;
        lock (_gate)
        {
            var state = !options.Enabled ? HeartbeatStates.Disabled
                : address is null ? HeartbeatStates.NotConfigured
                : _withheld ? HeartbeatStates.Withheld
                : _errorCode is not null ? HeartbeatStates.Failed
                : _lastSentUtc is null ? HeartbeatStates.NotSentYet
                : HeartbeatStates.Sent;
            return new HeartbeatStatus(state)
            {
                AddressSet = address is not null,
                AddressHost = host,
                LastAttemptUtc = _lastAttemptUtc,
                LastSentUtc = _lastSentUtc,
                ErrorCode = state == HeartbeatStates.Failed ? _errorCode : null,
                OpenAlarms = _alarms.OpenAlarms,
            };
        }
    }

    public async Task<HeartbeatStatus> BeatAsync(bool force, CancellationToken cancellationToken)
    {
        var options = _options.CurrentValue.Heartbeat;
        var address = ReadAddress();
        if (address is null || (!options.Enabled && !force))
        {
            return GetStatus();
        }

        if (!force && options.WithholdOnAlarm && _alarms.OpenAlarms is null)
        {
            try
            {
                await _alarms.EvaluateAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (PersistenceException ex)
            {
                LogAlarmsUnknown(ex);
            }
        }

        var now = _time.GetUtcNow();
        if (!force && options.WithholdOnAlarm && _alarms.OpenAlarms is > 0)
        {
            lock (_gate)
            {
                _withheld = true;
            }

            Interlocked.Increment(ref _beats);
            return GetStatus();
        }

        string? error = null;
        try
        {
            await _http.GetAsync(address, options.AllowHttp, cancellationToken).ConfigureAwait(false);
        }
        catch (NotificationException ex)
        {
            error = ex.Code;
            LogFailed(ex.Code);
        }

        lock (_gate)
        {
            _withheld = false;
            _lastAttemptUtc = now;
            _errorCode = error;
            if (error is null)
            {
                _lastSentUtc = now;
            }
        }

        Interlocked.Increment(ref _beats);
        return GetStatus();
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            var wake = Interlocked.Exchange(ref _wake, new CancellationTokenSource());
            wake.Dispose();
            var woken = _wake.Token;
            try
            {
                await BeatAsync(force: false, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }

            var minutes = Math.Clamp(_options.CurrentValue.Heartbeat.IntervalMinutes, HeartbeatOptions.MinIntervalMinutes, HeartbeatOptions.MaxIntervalMinutes);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken, woken);
            try
            {
                await Task.Delay(TimeSpan.FromMinutes(minutes), _time, linked.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                if (stoppingToken.IsCancellationRequested)
                {
                    break;
                }
            }
        }
    }

    private string? ReadAddress()
    {
        if (_vault.GetStatus().ErrorCode is not null)
        {
            return null;
        }

        try
        {
            var value = _secrets.GetString(HeartbeatOptions.AddressSecretName);
            return string.IsNullOrWhiteSpace(value) ? null : value;
        }
        catch (SecretVaultException)
        {
            return null;
        }
    }

    [LoggerMessage(EventId = 7412, Level = LogLevel.Warning, Message = "The job alarms could not be evaluated before the heartbeat; the heartbeat is sent")]
    private partial void LogAlarmsUnknown(Exception exception);

    [LoggerMessage(EventId = 7411, Level = LogLevel.Warning, Message = "The heartbeat request failed: {Code}")]
    private partial void LogFailed(string code);
}
