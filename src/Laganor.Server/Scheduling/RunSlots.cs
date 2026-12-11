using Laganor.Core.Configuration;
using Microsoft.Extensions.Options;

namespace Laganor.Server.Scheduling;

public sealed class RunSlots
{
    private readonly IOptionsMonitor<LaganorOptions> _options;
    private readonly Lock _gate = new();
    private readonly Dictionary<string, int> _perSource = new(StringComparer.Ordinal);
    private readonly LinkedList<Waiter> _waiters = new();
    private int _total;

    public RunSlots(IOptionsMonitor<LaganorOptions> options)
    {
        ArgumentNullException.ThrowIfNull(options);
        _options = options;
    }

    public int Running
    {
        get
        {
            lock (_gate)
            {
                return _total;
            }
        }
    }

    public int Waiting
    {
        get
        {
            lock (_gate)
            {
                return _waiters.Count;
            }
        }
    }

    public int RunningFor(string sourceId)
    {
        lock (_gate)
        {
            return _perSource.GetValueOrDefault(sourceId);
        }
    }

    public async Task<IDisposable> EnterAsync(string sourceId, Action? queued, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(sourceId);
        Waiter waiter;
        lock (_gate)
        {
            if (_waiters.Count == 0 && HasRoom(sourceId))
            {
                Take(sourceId);
                return new Slot(this, sourceId);
            }

            waiter = new Waiter(sourceId);
            waiter.Node = _waiters.AddLast(waiter);
        }

        queued?.Invoke();

        using (cancellationToken.Register(() => Abandon(waiter)))
        {
            await waiter.Granted.Task.ConfigureAwait(false);
        }

        return new Slot(this, sourceId);
    }

    public void Rebalance()
    {
        lock (_gate)
        {
            GrantWaiting();
        }
    }

    private void Abandon(Waiter waiter)
    {
        lock (_gate)
        {
            if (waiter.Node?.List is null)
            {
                return;
            }

            _waiters.Remove(waiter.Node);
            waiter.Granted.TrySetCanceled();
        }
    }

    private bool HasRoom(string sourceId)
    {
        var schedule = _options.CurrentValue.Schedule;
        var overall = Math.Max(1, schedule.MaxConcurrentRuns);
        var perSource = Math.Max(1, schedule.MaxConcurrentRunsPerSource);
        return _total < overall && _perSource.GetValueOrDefault(sourceId) < perSource;
    }

    private void Take(string sourceId)
    {
        _total++;
        _perSource[sourceId] = _perSource.GetValueOrDefault(sourceId) + 1;
    }

    private void Release(string sourceId)
    {
        lock (_gate)
        {
            _total--;
            var left = _perSource.GetValueOrDefault(sourceId) - 1;
            if (left <= 0)
            {
                _perSource.Remove(sourceId);
            }
            else
            {
                _perSource[sourceId] = left;
            }

            GrantWaiting();
        }
    }

    private void GrantWaiting()
    {
        var node = _waiters.First;
        while (node is not null)
        {
            var next = node.Next;
            if (HasRoom(node.Value.SourceId))
            {
                _waiters.Remove(node);
                Take(node.Value.SourceId);
                node.Value.Granted.TrySetResult();
            }

            node = next;
        }
    }

    private sealed class Waiter(string sourceId)
    {
        public string SourceId { get; } = sourceId;

        public TaskCompletionSource Granted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public LinkedListNode<Waiter>? Node { get; set; }
    }

    private sealed class Slot(RunSlots owner, string sourceId) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                owner.Release(sourceId);
            }
        }
    }
}
