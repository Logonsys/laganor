using Laganor.Core.Restore;
using Laganor.Persistence;
using Laganor.Persistence.Restores;

namespace Laganor.Server.Restores;

public sealed partial class RestoreRunRecovery : IHostedService
{
    private readonly IRestoreRunStore _runs;
    private readonly IDrillRunStore _drills;
    private readonly TimeProvider _time;
    private readonly ILogger<RestoreRunRecovery> _logger;

    public RestoreRunRecovery(IRestoreRunStore runs, IDrillRunStore drills, TimeProvider time, ILogger<RestoreRunRecovery> logger)
    {
        _runs = runs;
        _drills = drills;
        _time = time;
        _logger = logger;
    }

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        try
        {
            var count = await _runs.MarkInterruptedAsync(RestoreCodes.Interrupted, _time.GetUtcNow(), cancellationToken).ConfigureAwait(false);
            if (count > 0)
            {
                LogInterrupted(count);
            }

            var drills = await _drills.MarkInterruptedAsync(RestoreCodes.Interrupted, _time.GetUtcNow(), cancellationToken).ConfigureAwait(false);
            if (drills > 0)
            {
                LogDrillsInterrupted(drills);
            }
        }
        catch (PersistenceException ex)
        {
            LogNotMarked(ex);
        }
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    [LoggerMessage(Level = LogLevel.Warning, Message = "{Count} restore(s) were still running when the service stopped; they are recorded as failed.")]
    private partial void LogInterrupted(int count);

    [LoggerMessage(Level = LogLevel.Warning, Message = "{Count} restore drill(s) were still running when the service stopped; they are recorded as failed.")]
    private partial void LogDrillsInterrupted(int count);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Restores interrupted by the last stop could not be marked as failed.")]
    private partial void LogNotMarked(Exception exception);
}
