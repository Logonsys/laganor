using System.Text;

namespace Laganor.Cli;

internal static class CliProgram
{
    public static async Task<int> Main(string[] args)
    {
        var utf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        var output = Console.IsOutputRedirected
            ? new StreamWriter(Console.OpenStandardOutput(), utf8) { AutoFlush = true }
            : Console.Out;
        var error = Console.IsErrorRedirected
            ? new StreamWriter(Console.OpenStandardError(), utf8) { AutoFlush = true }
            : Console.Error;

        using var cancellation = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            cancellation.Cancel();
        };

        var application = new CliApplication(output, error, new ConsolePassphraseReader(error), Environment.GetEnvironmentVariable);
        var exitCode = await application.RunAsync(args, cancellation.Token).ConfigureAwait(false);
        await output.FlushAsync().ConfigureAwait(false);
        await error.FlushAsync().ConfigureAwait(false);
        return exitCode;
    }
}
