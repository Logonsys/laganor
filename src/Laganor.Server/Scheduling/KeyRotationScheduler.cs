using System.Text.Json.Nodes;
using Laganor.Core.Configuration;
using Laganor.Core.Crypto;
using Laganor.Core.Secrets;
using Laganor.Persistence.Audit;
using Laganor.Server.Api;
using Microsoft.Extensions.Options;

namespace Laganor.Server.Scheduling;

public sealed partial class KeyRotationScheduler : BackgroundService
{
    private readonly IKeyring _keyring;
    private readonly ISecretVault _vault;
    private readonly IAuditLog _audit;
    private readonly IOptionsMonitor<LaganorOptions> _options;
    private readonly SchedulerTuning _tuning;
    private readonly TimeProvider _time;
    private readonly ILogger<KeyRotationScheduler> _logger;
    private CancellationTokenSource _wake = new();
    private IDisposable? _subscription;

    public KeyRotationScheduler(
        IKeyring keyring,
        ISecretVault vault,
        IAuditLog audit,
        IOptionsMonitor<LaganorOptions> options,
        SchedulerTuning tuning,
        TimeProvider time,
        ILogger<KeyRotationScheduler> logger)
    {
        _keyring = keyring;
        _vault = vault;
        _audit = audit;
        _options = options;
        _tuning = tuning;
        _time = time;
        _logger = logger;
    }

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

    public async Task<MasterKeyInfo?> RotateIfDueAsync(CancellationToken cancellationToken)
    {
        if (_vault.GetStatus().ErrorCode is not null)
        {
            return null;
        }

        var options = _options.CurrentValue.Encryption;
        var active = _keyring.List().FirstOrDefault(k => k.State == MasterKeyState.Active);
        if (active is null || !KeyLifecycle.RotationDue(options, active.CreatedUtc, _time.GetUtcNow()))
        {
            return null;
        }

        MasterKeyInfo created;
        try
        {
            created = _keyring.Rotate();
        }
        catch (KeyringException ex)
        {
            await _audit.AppendAsync(
                    new AuditEntry
                    {
                        Action = KeyAuditActions.Rotated,
                        Actor = AuditActor.System,
                        TargetType = KeyEndpoints.KeyTarget,
                        TargetId = active.Id.ToString(),
                        Outcome = AuditOutcome.Failure,
                        Detail = new JsonObject { ["error"] = ex.Code, ["scheduled"] = true },
                    },
                    cancellationToken)
                .ConfigureAwait(false);
            throw;
        }

        var createdId = created.Id.ToString();
        var previousId = active.Id.ToString();
        await _audit.AppendAsync(
                new AuditEntry
                {
                    Action = KeyAuditActions.Rotated,
                    Actor = AuditActor.System,
                    TargetType = KeyEndpoints.KeyTarget,
                    TargetId = createdId,
                    Outcome = AuditOutcome.Success,
                    Detail = new JsonObject
                    {
                        ["keyId"] = createdId,
                        ["previousKeyId"] = previousId,
                        ["scheduled"] = true,
                        ["intervalMonths"] = options.RotationIntervalMonths,
                    },
                },
                cancellationToken)
            .ConfigureAwait(false);
        LogRotated(createdId, previousId);
        return created;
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
                await RotateIfDueAsync(stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                LogRotationFailed(ex);
            }

            var delay = _tuning.IdleRecheck;
            try
            {
                var active = _keyring.List().FirstOrDefault(k => k.State == MasterKeyState.Active);
                if (KeyLifecycle.NextRotation(_options.CurrentValue.Encryption, active?.CreatedUtc) is { } next)
                {
                    var until = next - _time.GetUtcNow();
                    delay = until < TimeSpan.Zero ? _tuning.IdleRecheck : until < delay ? until : delay;
                }
            }
            catch (Exception ex) when (ex is KeyringException or SecretVaultException)
            {
                LogRotationFailed(ex);
            }

            using var linked = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken, woken);
            try
            {
                await Task.Delay(delay, _time, linked.Token).ConfigureAwait(false);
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

    [LoggerMessage(EventId = 7301, Level = LogLevel.Information, Message = "Rotated the encryption key on schedule: key {KeyId} is active, key {PreviousKeyId} is retired")]
    private partial void LogRotated(string keyId, string previousKeyId);

    [LoggerMessage(EventId = 7302, Level = LogLevel.Error, Message = "The scheduled key rotation failed")]
    private partial void LogRotationFailed(Exception exception);
}
