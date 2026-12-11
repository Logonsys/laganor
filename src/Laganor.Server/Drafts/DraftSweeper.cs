using Laganor.Core.Secrets;
using Laganor.Server.Hosting;

namespace Laganor.Server.Drafts;

public sealed class DraftSweeperOptions
{
    public TimeSpan Interval { get; set; } = TimeSpan.FromMinutes(1);

    public TimeSpan FirstRun { get; set; } = TimeSpan.FromSeconds(5);
}

public sealed partial class DraftSweeper : IHostedService, IDisposable
{
    private readonly IReadOnlyList<IDraftStore> _stores;
    private readonly ServerState _state;
    private readonly DraftSweeperOptions _options;
    private readonly ILogger<DraftSweeper> _logger;
    private readonly TimeProvider _time;
    private ITimer? _timer;
    private int _orphansChecked;

    public DraftSweeper(
        IEnumerable<IDraftStore> stores,
        ServerState state,
        DraftSweeperOptions options,
        ILogger<DraftSweeper> logger,
        TimeProvider time)
    {
        _stores = [.. stores];
        _state = state;
        _options = options;
        _logger = logger;
        _time = time;
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _timer = _time.CreateTimer(_ => Run(), null, _options.FirstRun, _options.Interval);
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        _timer?.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        foreach (var store in _stores)
        {
            try
            {
                store.Clear();
            }
            catch (Exception ex) when (ex is SecretVaultException or IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                LogSweepFailed(_logger, ex);
            }
        }

        return Task.CompletedTask;
    }

    public void Run()
    {
        if (!_state.StartupCompleted)
        {
            return;
        }

        try
        {
            var expired = 0;
            var orphans = 0;
            var checkOrphans = Interlocked.Exchange(ref _orphansChecked, 1) == 0;
            foreach (var store in _stores)
            {
                expired += store.Sweep();
                if (checkOrphans)
                {
                    orphans += store.RemoveOrphanedSecrets();
                }
            }

            if (expired + orphans > 0)
            {
                LogSwept(_logger, expired, orphans);
            }
        }
        catch (Exception ex) when (ex is SecretVaultException or IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            Interlocked.Exchange(ref _orphansChecked, 0);
            LogSweepFailed(_logger, ex);
        }
    }

    public void Dispose() => _timer?.Dispose();

    [LoggerMessage(Level = LogLevel.Information, Message = "Removed {Expired} expired drafts and {Orphans} orphaned draft secrets.")]
    private static partial void LogSwept(ILogger logger, int expired, int orphans);

    [LoggerMessage(Level = LogLevel.Debug, Message = "The draft sweep could not run.")]
    private static partial void LogSweepFailed(ILogger logger, Exception exception);
}
