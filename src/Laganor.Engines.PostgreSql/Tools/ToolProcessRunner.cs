using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using Laganor.Core.Engines;

namespace Laganor.Engines.PostgreSql.Tools;

public sealed record ToolInvocation(string FileName, IReadOnlyList<string> Arguments)
{
    public string? WorkingDirectory { get; init; }

    public IReadOnlyDictionary<string, string> Environment { get; init; } = new Dictionary<string, string>(StringComparer.Ordinal);

    public TimeSpan? Timeout { get; init; }

    public Action<string>? StandardOutputLine { get; init; }

    public Action<string>? StandardErrorLine { get; init; }

    public Func<CancellationToken, Task>? WhileRunning { get; init; }

    public Action<int>? Started { get; init; }

    public TimeSpan? OutputDrain { get; init; }
}

public sealed record ToolResult(int ExitCode, IReadOnlyList<string> ErrorLines, bool TimedOut)
{
    public bool Succeeded => ExitCode == 0 && !TimedOut;

    public string ErrorText => string.Join(Environment.NewLine, ErrorLines);
}

public interface IToolProcessRunner
{
    Task<ToolResult> RunAsync(ToolInvocation invocation, CancellationToken cancellationToken = default);
}

public sealed class ToolProcessRunner : IToolProcessRunner
{
    public const int MaxErrorLines = 200;
    public static readonly TimeSpan KillWait = TimeSpan.FromSeconds(30);
    public static readonly TimeSpan ExitPoll = TimeSpan.FromMilliseconds(100);

    private static readonly string[] _clearedPrefixes = ["PG"];

    public async Task<ToolResult> RunAsync(ToolInvocation invocation, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(invocation);
        cancellationToken.ThrowIfCancellationRequested();

        using var process = new Process { StartInfo = CreateStartInfo(invocation), EnableRaisingEvents = true };
        var errors = new Queue<string>();
        var outputDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var errorDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        process.OutputDataReceived += (_, e) =>
        {
            if (e.Data is null)
            {
                outputDone.TrySetResult();
                return;
            }

            invocation.StandardOutputLine?.Invoke(e.Data);
        };
        process.ErrorDataReceived += (_, e) =>
        {
            if (e.Data is null)
            {
                errorDone.TrySetResult();
                return;
            }

            lock (errors)
            {
                errors.Enqueue(e.Data);
                if (errors.Count > MaxErrorLines)
                {
                    errors.Dequeue();
                }
            }

            invocation.StandardErrorLine?.Invoke(e.Data);
        };

        try
        {
            process.Start();
        }
        catch (Win32Exception ex)
        {
            throw new EngineOperationException(
                PostgreSqlErrorCodes.ClientToolsNotFound,
                $"The PostgreSQL client tool '{invocation.FileName}' could not be started: {ex.Message}",
                ex);
        }

        invocation.Started?.Invoke(process.Id);
        process.StandardInput.Close();
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();

        using var timeout = invocation.Timeout is { } limit && limit > TimeSpan.Zero
            ? new CancellationTokenSource(limit)
            : new CancellationTokenSource();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
        Task? watcher = null;
        using var watcherStop = new CancellationTokenSource();
        if (invocation.WhileRunning is { } whileRunning)
        {
            watcher = Task.Run(() => whileRunning(watcherStop.Token), CancellationToken.None);
        }

        var timedOut = false;
        try
        {
            if (invocation.OutputDrain is null)
            {
                await process.WaitForExitAsync(linked.Token).ConfigureAwait(false);
            }
            else
            {
                while (!process.HasExited)
                {
                    await Task.Delay(ExitPoll, linked.Token).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException)
        {
            Terminate(process);
            if (cancellationToken.IsCancellationRequested)
            {
                await StopWatcherAsync(watcher, watcherStop).ConfigureAwait(false);
                throw new OperationCanceledException("The PostgreSQL client tool was cancelled.", null, cancellationToken);
            }

            timedOut = true;
        }

        await Task.WhenAny(Task.WhenAll(outputDone.Task, errorDone.Task), Task.Delay(invocation.OutputDrain ?? KillWait, CancellationToken.None)).ConfigureAwait(false);
        await StopWatcherAsync(watcher, watcherStop).ConfigureAwait(false);

        string[] lines;
        lock (errors)
        {
            lines = [.. errors];
        }

        return new ToolResult(timedOut ? -1 : process.ExitCode, lines, timedOut);
    }

    public static ProcessStartInfo CreateStartInfo(ToolInvocation invocation)
    {
        ArgumentNullException.ThrowIfNull(invocation);
        var info = new ProcessStartInfo(invocation.FileName)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        if (!string.IsNullOrEmpty(invocation.WorkingDirectory))
        {
            info.WorkingDirectory = invocation.WorkingDirectory;
        }

        foreach (var argument in invocation.Arguments)
        {
            info.ArgumentList.Add(argument);
        }

        foreach (var name in info.Environment.Keys.ToList())
        {
            if (_clearedPrefixes.Any(prefix => name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)))
            {
                info.Environment.Remove(name);
            }
        }

        foreach (var (name, value) in invocation.Environment)
        {
            info.Environment[name] = value;
        }

        return info;
    }

    private static void Terminate(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch (InvalidOperationException)
        {
        }
        catch (Win32Exception)
        {
        }

        try
        {
            process.WaitForExit(KillWait);
        }
        catch (InvalidOperationException)
        {
        }
    }

    private static async Task StopWatcherAsync(Task? watcher, CancellationTokenSource stop)
    {
        if (watcher is null)
        {
            return;
        }

        await stop.CancelAsync().ConfigureAwait(false);
        try
        {
            await watcher.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
    }
}
