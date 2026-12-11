using System.ComponentModel;
using System.Diagnostics;

namespace Laganor.Platform.Staging;

public sealed record CommandResult(int ExitCode, string Output, string Error);

public interface ICommandRunner
{
    Task<CommandResult> RunAsync(
        string program,
        IReadOnlyList<string> arguments,
        IReadOnlyDictionary<string, string>? environment,
        CancellationToken cancellationToken);
}

public sealed class ProcessCommandRunner : ICommandRunner
{
    public static readonly TimeSpan Timeout = TimeSpan.FromMinutes(2);

    public async Task<CommandResult> RunAsync(
        string program,
        IReadOnlyList<string> arguments,
        IReadOnlyDictionary<string, string>? environment,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(program);
        ArgumentNullException.ThrowIfNull(arguments);
        var start = new ProcessStartInfo(Resolve(program))
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            CreateNoWindow = true,
        };
        foreach (var argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }

        if (environment is not null)
        {
            foreach (var (name, value) in environment)
            {
                start.Environment[name] = value;
            }
        }

        using var process = new Process { StartInfo = start };
        try
        {
            process.Start();
        }
        catch (Win32Exception ex)
        {
            throw new FileNotFoundException($"The program '{program}' could not be started.", program, ex);
        }

        process.StandardInput.Close();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(Timeout);
        var output = process.StandardOutput.ReadToEndAsync(timeout.Token);
        var error = process.StandardError.ReadToEndAsync(timeout.Token);
        try
        {
            await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            process.Kill(entireProcessTree: true);
            throw;
        }

        return new CommandResult(process.ExitCode, await output.ConfigureAwait(false), await error.ConfigureAwait(false));
    }

    public static string Resolve(string program)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(program);
        if (!OperatingSystem.IsWindows() || program.IndexOfAny(['\\', '/', ':']) >= 0)
        {
            return program;
        }

        var file = Path.HasExtension(program) ? program : program + ".exe";
        var system = Environment.SystemDirectory;
        string[] candidates = [Path.Combine(system, file), Path.Combine(system, "WindowsPowerShell", "v1.0", file)];
        return candidates.FirstOrDefault(File.Exists) ?? program;
    }
}
