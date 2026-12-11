using System.ComponentModel;
using System.Diagnostics;
using System.Text;

namespace Laganor.Engines.MySql;

public sealed record ToolRunResult(int ExitCode, IReadOnlyList<string> ErrorLines, bool TimedOut)
{
    public string ErrorText => string.Join(Environment.NewLine, ErrorLines);
}

public static class ToolProcess
{
    public const int MaxErrorLines = 200;
    public const int MaxErrorLineLength = 2000;

    private static readonly string[] _clearedVariables =
    [
        "MYSQL_PWD",
        "MYSQL_HOST",
        "MYSQL_TCP_PORT",
        "MYSQL_UNIX_PORT",
        "MYSQL_HOME",
        "MYSQL_HISTFILE",
        "MYSQL_TEST_LOGIN_FILE",
        "MARIADB_HOME",
        "MYSQL_PS1",
    ];

    public static async Task<string?> CaptureAsync(
        string path,
        IReadOnlyList<string> arguments,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        var output = new MemoryStream();
        try
        {
            var result = await RunAsync(
                    path,
                    arguments,
                    writeInput: null,
                    readOutput: (stream, token) => stream.CopyToAsync(output, token),
                    timeout,
                    cancellationToken)
                .ConfigureAwait(false);
            return result.ExitCode == 0 && !result.TimedOut ? Encoding.UTF8.GetString(output.ToArray()) : null;
        }
        catch (ToolStartException)
        {
            return null;
        }
    }

    public static async Task<ToolRunResult> RunAsync(
        string path,
        IReadOnlyList<string> arguments,
        Func<Stream, CancellationToken, Task>? writeInput,
        Func<Stream, CancellationToken, Task> readOutput,
        TimeSpan? timeout,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentNullException.ThrowIfNull(arguments);
        ArgumentNullException.ThrowIfNull(readOutput);

        var startInfo = new ProcessStartInfo(path)
        {
            UseShellExecute = false,
            RedirectStandardInput = writeInput is not null,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        foreach (var name in _clearedVariables)
        {
            startInfo.Environment.Remove(name);
        }

        using var process = new Process { StartInfo = startInfo };
        try
        {
            process.Start();
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or IOException)
        {
            throw new ToolStartException($"The client tool '{path}' could not be started: {ex.Message}", ex);
        }

        using var timeoutSource = new CancellationTokenSource();
        if (timeout is { } limit)
        {
            timeoutSource.CancelAfter(limit);
        }

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutSource.Token);
        var errors = ReadErrorsAsync(process.StandardError);
        Exception? failure = null;
        using (linked.Token.Register(() => Kill(process)))
        {
            var reading = readOutput(process.StandardOutput.BaseStream, linked.Token);
            var writing = writeInput is null
                ? Task.CompletedTask
                : WriteInputAsync(process, writeInput, linked.Token);
            try
            {
                await Task.WhenAll(reading, writing).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                failure = ex;
                Kill(process);
            }

            await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
        }

        var errorLines = await errors.ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        var timedOut = timeoutSource.IsCancellationRequested;
        if (failure is not null && !timedOut && failure is not OperationCanceledException)
        {
            throw failure;
        }

        return new ToolRunResult(process.ExitCode, errorLines, timedOut);
    }

    private static async Task WriteInputAsync(Process process, Func<Stream, CancellationToken, Task> writeInput, CancellationToken cancellationToken)
    {
        var input = process.StandardInput.BaseStream;
        try
        {
            await writeInput(input, cancellationToken).ConfigureAwait(false);
            await input.FlushAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (IOException) when (process.HasExited)
        {
            return;
        }
        finally
        {
            try
            {
                process.StandardInput.Close();
            }
            catch (IOException ex)
            {
                _ = ex;
            }
        }
    }

    private static async Task<IReadOnlyList<string>> ReadErrorsAsync(StreamReader reader)
    {
        var lines = new List<string>();
        while (await reader.ReadLineAsync(CancellationToken.None).ConfigureAwait(false) is { } line)
        {
            if (lines.Count >= MaxErrorLines || string.IsNullOrWhiteSpace(line))
            {
                continue;
            }

            lines.Add(line.Length > MaxErrorLineLength ? line[..MaxErrorLineLength] : line);
        }

        return lines;
    }

    private static void Kill(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or NotSupportedException)
        {
            _ = ex;
        }
    }
}

public sealed class ToolStartException : Exception
{
    public ToolStartException()
    {
    }

    public ToolStartException(string message)
        : base(message)
    {
    }

    public ToolStartException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
