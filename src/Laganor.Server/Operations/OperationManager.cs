using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using Laganor.Persistence.Audit;
using Laganor.Server.Api;
using Laganor.Server.Identity;

namespace Laganor.Server.Operations;

public enum OperationKind
{
    Backup,
    Restore,
    GlobalsRestore,
    Verify,
    Retention,
    Sweep,
    Rebuild,
    Preflight,
    Probe,
    Download,
    Copy,
    Drill,
}

public enum OperationState
{
    Running,
    Succeeded,
    Failed,
    Cancelled,
    CompletedWithErrors,
}

public static class OperationEventTypes
{
    public const string State = "state";
    public const string Progress = "progress";
    public const string Check = "check";
    public const string Copy = "copy";
    public const string Completed = "completed";
}

public sealed record OperationScope(string? SourceId = null, string? TargetId = null, string? ArtifactId = null, string? JobId = null, string? JobName = null);

public sealed record OperationEvent(long Id, string Type, DateTimeOffset OccurredUtc, JsonNode? Data);

public sealed class Operation : IDisposable
{
    private readonly List<OperationEvent> _events = [];
    private readonly Lock _gate = new();
    private readonly CancellationTokenSource _cancellation;
    private TaskCompletionSource _changed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private JsonNode? _progress;

    internal Operation(string id, OperationKind kind, OperationScope scope, AuditActor actor, DateTimeOffset createdUtc, string? exclusiveKey)
    {
        Id = id;
        Kind = kind;
        Scope = scope;
        Actor = actor;
        CreatedUtc = createdUtc;
        ExclusiveKey = exclusiveKey;
        _cancellation = new CancellationTokenSource();
    }

    public string Id { get; }

    public OperationKind Kind { get; }

    public OperationScope Scope { get; }

    public AuditActor Actor { get; }

    public DateTimeOffset CreatedUtc { get; }

    public DateTimeOffset? FinishedUtc { get; private set; }

    public OperationState State { get; private set; } = OperationState.Running;

    public string? ErrorCode { get; private set; }

    public JsonNode? Result { get; private set; }

    public bool CancelRequested { get; private set; }

    public long? RunId { get; internal set; }

    public JsonNode? Progress
    {
        get
        {
            lock (_gate)
            {
                return _progress?.DeepClone();
            }
        }
    }

    internal string? ExclusiveKey { get; }

    internal CancellationToken Token => _cancellation.Token;

    public bool IsFinished => State != OperationState.Running;

    public IReadOnlyList<OperationEvent> EventsAfter(long lastId)
    {
        lock (_gate)
        {
            return [.. _events.Where(e => e.Id > lastId)];
        }
    }

    public async Task WaitForChangeAsync(TimeSpan timeout, CancellationToken cancellationToken)
    {
        Task changed;
        lock (_gate)
        {
            changed = _changed.Task;
        }

        try
        {
            await changed.WaitAsync(timeout, cancellationToken).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
        }
    }

    internal void Append(string type, DateTimeOffset now, JsonNode? data)
    {
        lock (_gate)
        {
            _events.Add(new OperationEvent(_events.Count + 1, type, now, data));
            if (type is OperationEventTypes.Progress or OperationEventTypes.Copy && data is not null)
            {
                _progress = data.DeepClone();
            }

            Signal();
        }
    }

    internal bool RequestCancel()
    {
        lock (_gate)
        {
            if (IsFinished)
            {
                return false;
            }

            CancelRequested = true;
        }

        try
        {
            _cancellation.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }

        return true;
    }

    internal void Finish(OperationState state, string? errorCode, JsonNode? result, DateTimeOffset now, JsonNode? completion)
    {
        lock (_gate)
        {
            State = state;
            ErrorCode = errorCode;
            Result = result;
            FinishedUtc = now;
            _events.Add(new OperationEvent(_events.Count + 1, OperationEventTypes.Completed, now, completion));
            Signal();
        }

        Dispose();
    }

    public void Dispose() => _cancellation.Dispose();

    private void Signal()
    {
        var previous = _changed;
        _changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        previous.TrySetResult();
    }
}

public sealed class OperationContext
{
    private readonly OperationManager _owner;

    internal OperationContext(OperationManager owner, Operation operation)
    {
        _owner = owner;
        Operation = operation;
    }

    public Operation Operation { get; }

    public CancellationToken Token => Operation.Token;

    internal OperationState? EndState { get; private set; }

    internal string? EndCode { get; private set; }

    public void EndAs(OperationState state, string? errorCode)
    {
        if (state == OperationState.Running)
        {
            throw new ArgumentOutOfRangeException(nameof(state), state, "An operation cannot end as running.");
        }

        EndState = state;
        EndCode = errorCode;
    }

    public void Emit(string type, object data)
    {
        ArgumentNullException.ThrowIfNull(type);
        Operation.Append(type, _owner.Now, JsonSerializer.SerializeToNode(data, data.GetType(), ApiJson.Options));
    }
}

public sealed partial class OperationManager : IHostedService
{
    public const int MaxRetainedFinished = 500;

    private readonly ConcurrentDictionary<string, Operation> _operations = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, string> _exclusive = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, Task> _running = new(StringComparer.Ordinal);
    private readonly TimeProvider _time;
    private readonly AuditWriter _audit;
    private readonly ILogger<OperationManager> _logger;

    public OperationManager(TimeProvider time, AuditWriter audit, ILogger<OperationManager> logger)
    {
        ArgumentNullException.ThrowIfNull(time);
        ArgumentNullException.ThrowIfNull(audit);
        ArgumentNullException.ThrowIfNull(logger);
        _time = time;
        _audit = audit;
        _logger = logger;
    }

    internal DateTimeOffset Now => _time.GetUtcNow();

    public bool IsActive(string exclusiveKey) => _exclusive.ContainsKey(exclusiveKey);

    public Operation? Get(string id) => _operations.GetValueOrDefault(id);

    public IReadOnlyList<Operation> List()
        => [.. _operations.Values.OrderByDescending(o => o.CreatedUtc).ThenByDescending(o => o.Id, StringComparer.Ordinal)];

    public Operation Start(
        OperationKind kind,
        OperationScope scope,
        AuditActor actor,
        string? exclusiveKey,
        string conflictCode,
        Func<OperationContext, Task<object?>> work)
    {
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentNullException.ThrowIfNull(actor);
        ArgumentNullException.ThrowIfNull(work);

        var operation = new Operation("op-" + Guid.NewGuid().ToString("N"), kind, scope, actor, Now, exclusiveKey);
        if (exclusiveKey is not null && !_exclusive.TryAdd(exclusiveKey, operation.Id))
        {
            throw new ApiException(StatusCodes.Status409Conflict, conflictCode);
        }

        _operations[operation.Id] = operation;
        Trim();
        operation.Append(OperationEventTypes.State, Now, new JsonObject { ["state"] = "running" });
        _running[operation.Id] = Task.Run(() => RunAsync(operation, work));
        return operation;
    }

    public bool Cancel(Operation operation)
    {
        ArgumentNullException.ThrowIfNull(operation);
        return operation.RequestCancel();
    }

    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        foreach (var operation in _operations.Values)
        {
            operation.RequestCancel();
        }

        try
        {
            await Task.WhenAll(_running.Values).WaitAsync(TimeSpan.FromSeconds(30), cancellationToken).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            LogAbandoned(_running.Count);
        }
        catch (OperationCanceledException)
        {
            LogAbandoned(_running.Count);
        }
    }

    private async Task RunAsync(Operation operation, Func<OperationContext, Task<object?>> work)
    {
        var context = new OperationContext(this, operation);
        OperationState state;
        string? errorCode = null;
        JsonNode? result = null;
        try
        {
            var value = await work(context).ConfigureAwait(false);
            result = value is null ? null : JsonSerializer.SerializeToNode(value, value.GetType(), ApiJson.Options);
            state = context.EndState ?? (operation.CancelRequested ? OperationState.Cancelled : OperationState.Succeeded);
            errorCode = context.EndCode;
        }
        catch (OperationCanceledException)
        {
            state = OperationState.Cancelled;
        }
        catch (OperationFailedException ex)
        {
            state = OperationState.Failed;
            errorCode = ex.Code;
            result = ex.Result is null ? null : JsonSerializer.SerializeToNode(ex.Result, ex.Result.GetType(), ApiJson.Options);
        }
        catch (Exception ex)
        {
            state = OperationState.Failed;
            errorCode = DomainErrors.CodeOf(ex);
            if (errorCode == ApiCodes.InternalError)
            {
                LogFailed(ex, operation.Id, operation.Kind);
            }
        }

        if (operation.ExclusiveKey is { } key)
        {
            _exclusive.TryRemove(key, out _);
        }

        var completion = new JsonObject
        {
            ["state"] = JsonValue.Create(JsonNamingPolicy.KebabCaseLower.ConvertName(state.ToString())),
            ["errorCode"] = errorCode,
            ["result"] = result?.DeepClone(),
        };
        operation.Finish(state, errorCode, result, Now, completion);
        _running.TryRemove(operation.Id, out _);
        await RecordAsync(operation).ConfigureAwait(false);
    }

    private async Task RecordAsync(Operation operation)
    {
        try
        {
            await _audit.WriteAsync(
                    null,
                    "operation.finished",
                    operation.State == OperationState.Succeeded ? AuditOutcome.Success : AuditOutcome.Failure,
                    operation.Actor,
                    "operation",
                    operation.Id,
                    new JsonObject
                    {
                        ["kind"] = JsonNamingPolicy.KebabCaseLower.ConvertName(operation.Kind.ToString()),
                        ["state"] = JsonNamingPolicy.KebabCaseLower.ConvertName(operation.State.ToString()),
                        ["error"] = operation.ErrorCode,
                        ["sourceId"] = operation.Scope.SourceId,
                        ["targetId"] = operation.Scope.TargetId,
                        ["artifactId"] = operation.Scope.ArtifactId,
                    })
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            LogAuditFailed(ex, operation.Id);
        }
    }

    private void Trim()
    {
        var finished = _operations.Values.Where(o => o.IsFinished).OrderBy(o => o.FinishedUtc).ToList();
        foreach (var operation in finished.Take(Math.Max(0, finished.Count - MaxRetainedFinished)))
        {
            _operations.TryRemove(operation.Id, out _);
        }
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "Operation {Operation} ({Kind}) failed.")]
    private partial void LogFailed(Exception exception, string operation, OperationKind kind);

    [LoggerMessage(Level = LogLevel.Error, Message = "Recording the audit entry of operation {Operation} failed.")]
    private partial void LogAuditFailed(Exception exception, string operation);

    [LoggerMessage(Level = LogLevel.Warning, Message = "{Count} operation(s) did not stop in time during shutdown.")]
    private partial void LogAbandoned(int count);
}

public sealed class OperationFailedException : Exception
{
    public OperationFailedException()
    {
    }

    public OperationFailedException(string message)
        : base(message)
    {
    }

    public OperationFailedException(string message, Exception innerException)
        : base(message, innerException)
    {
    }

    public OperationFailedException(string code, object? result)
        : base($"The operation failed with {code}.")
    {
        Code = code;
        Result = result;
    }

    public string Code { get; } = ApiCodes.InternalError;

    public object? Result { get; }
}

internal sealed class SyncProgress<T>(Action<T> report) : IProgress<T>
{
    public void Report(T value) => report(value);
}
