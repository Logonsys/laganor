using System.Collections.Concurrent;

namespace Laganor.Server.Scheduling;

public sealed partial class BackupRunTracker
{
    public static readonly TimeSpan CancellationWait = TimeSpan.FromSeconds(30);

    private readonly ConcurrentDictionary<long, RunHandle> _runs = new();
    private readonly ILogger<BackupRunTracker> _logger;
    private long _next;
    private int _stopping;

    public BackupRunTracker(ILogger<BackupRunTracker> logger)
    {
        ArgumentNullException.ThrowIfNull(logger);
        _logger = logger;
    }

    public bool IsStopping => Volatile.Read(ref _stopping) == 1;

    public IReadOnlyList<string> RunningServers => [.. _runs.Values.Select(r => r.ServerId).Order(StringComparer.Ordinal)];

    public RunHandle? TryBegin(string serverId, CancellationToken external)
    {
        ArgumentNullException.ThrowIfNull(serverId);
        if (IsStopping)
        {
            return null;
        }

        var id = Interlocked.Increment(ref _next);
        var handle = new RunHandle(this, id, serverId, external);
        _runs[id] = handle;
        if (IsStopping)
        {
            handle.Dispose();
            return null;
        }

        return handle;
    }

    public async Task DrainAsync(TimeSpan gracePeriod, CancellationToken cancellationToken)
    {
        Volatile.Write(ref _stopping, 1);
        var running = _runs.Values.ToList();
        if (running.Count == 0)
        {
            return;
        }

        LogWaiting(running.Count, gracePeriod);
        var all = Task.WhenAll(running.Select(r => r.Completion));
        if (await Completes(all, gracePeriod, cancellationToken).ConfigureAwait(false))
        {
            return;
        }

        var remaining = _runs.Values.ToList();
        LogCancelling(remaining.Count, string.Join(", ", remaining.Select(r => r.ServerId)));
        foreach (var run in remaining)
        {
            run.Cancel();
        }

        if (!await Completes(Task.WhenAll(remaining.Select(r => r.Completion)), CancellationWait, CancellationToken.None).ConfigureAwait(false))
        {
            LogAbandoned(_runs.Count);
        }
    }

    private static async Task<bool> Completes(Task task, TimeSpan timeout, CancellationToken cancellationToken)
    {
        try
        {
            await task.WaitAsync(timeout, cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (TimeoutException)
        {
            return false;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Waiting up to {GracePeriod} for {Count} running backup(s) to finish before shutting down.")]
    private partial void LogWaiting(int count, TimeSpan gracePeriod);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Cancelling {Count} backup(s) that did not finish within the shutdown grace period: {Servers}.")]
    private partial void LogCancelling(int count, string servers);

    [LoggerMessage(Level = LogLevel.Error, Message = "{Count} backup(s) did not stop after cancellation; shutting down anyway.")]
    private partial void LogAbandoned(int count);

    public sealed class RunHandle : IDisposable
    {
        private readonly BackupRunTracker _owner;
        private readonly long _id;
        private readonly CancellationTokenSource _cancellation;
        private readonly TaskCompletionSource _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal RunHandle(BackupRunTracker owner, long id, string serverId, CancellationToken external)
        {
            _owner = owner;
            _id = id;
            ServerId = serverId;
            _cancellation = CancellationTokenSource.CreateLinkedTokenSource(external);
        }

        public string ServerId { get; }

        public CancellationToken Token => _cancellation.Token;

        internal Task Completion => _completion.Task;

        internal void Cancel()
        {
            try
            {
                _cancellation.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
        }

        public void Dispose()
        {
            _owner._runs.TryRemove(_id, out _);
            _completion.TrySetResult();
            _cancellation.Dispose();
        }
    }
}
