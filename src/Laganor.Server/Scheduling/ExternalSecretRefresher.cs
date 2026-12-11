using Laganor.Core.Secrets;
using Laganor.Core.Secrets.External;
using Laganor.Persistence;
using Laganor.Persistence.Secrets;

namespace Laganor.Server.Scheduling;

public sealed partial class ExternalSecretRefresher : BackgroundService
{
    public static readonly TimeSpan Tick = TimeSpan.FromMinutes(1);

    private readonly ISecretSourceRepository _sources;
    private readonly ExternalSecretResolver _resolver;
    private readonly ISecretVault _vault;
    private readonly TimeProvider _time;
    private readonly ILogger<ExternalSecretRefresher> _logger;
    private readonly Dictionary<string, string?> _lastErrors = new(StringComparer.Ordinal);

    public ExternalSecretRefresher(
        ISecretSourceRepository sources,
        ExternalSecretResolver resolver,
        ISecretVault vault,
        TimeProvider time,
        ILogger<ExternalSecretRefresher> logger)
    {
        ArgumentNullException.ThrowIfNull(sources);
        ArgumentNullException.ThrowIfNull(resolver);
        ArgumentNullException.ThrowIfNull(vault);
        ArgumentNullException.ThrowIfNull(time);
        ArgumentNullException.ThrowIfNull(logger);
        _sources = sources;
        _resolver = resolver;
        _vault = vault;
        _time = time;
        _logger = logger;
    }

    public async Task RefreshDueAsync(CancellationToken cancellationToken)
    {
        if (_vault.GetStatus().ErrorCode is not null)
        {
            return;
        }

        try
        {
            _sources.Reload();
        }
        catch (PersistenceException ex)
        {
            LogReloadFailed(ex);
            return;
        }

        var current = _sources.References();
        foreach (var name in _lastErrors.Keys.Where(n => current.All(r => r.SecretName != n)).ToList())
        {
            _lastErrors.Remove(name);
        }

        foreach (var reference in current)
        {
            var status = await _resolver.RefreshAsync(reference, force: false, cancellationToken).ConfigureAwait(false);
            _lastErrors.TryGetValue(reference.SecretName, out var previous);
            if (status.ErrorCode is { } code && !string.Equals(code, previous, StringComparison.Ordinal))
            {
                if (status.Available)
                {
                    LogStale(reference.SecretName, reference.SourceId, code);
                }
                else
                {
                    LogUnavailable(reference.SecretName, reference.SourceId, code);
                }
            }
            else if (status.ErrorCode is null && previous is not null)
            {
                LogRecovered(reference.SecretName, reference.SourceId);
            }

            _lastErrors[reference.SecretName] = status.ErrorCode;
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await RefreshDueAsync(stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }

            try
            {
                await Task.Delay(Tick, _time, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    [LoggerMessage(EventId = 7421, Level = LogLevel.Error, Message = "The secret {SecretName} from the external source {SourceId} is not available: {Code}")]
    private partial void LogUnavailable(string secretName, string sourceId, string code);

    [LoggerMessage(EventId = 7422, Level = LogLevel.Warning, Message = "The secret {SecretName} from the external source {SourceId} could not be refreshed and its last value is used: {Code}")]
    private partial void LogStale(string secretName, string sourceId, string code);

    [LoggerMessage(EventId = 7423, Level = LogLevel.Information, Message = "The secret {SecretName} from the external source {SourceId} is available again")]
    private partial void LogRecovered(string secretName, string sourceId);

    [LoggerMessage(EventId = 7424, Level = LogLevel.Warning, Message = "The external secret references could not be read from the database")]
    private partial void LogReloadFailed(Exception exception);
}
