namespace Laganor.Cli;

internal sealed class CliFailure : Exception
{
    public CliFailure()
    {
    }

    public CliFailure(string message)
        : base(message)
    {
    }

    public CliFailure(string message, Exception innerException)
        : base(message, innerException)
    {
    }

    public CliFailure(int exitCode, string textKey, IReadOnlyList<object?>? arguments = null, Exception? innerException = null)
        : base($"The command failed with exit code {exitCode} ({textKey}).", innerException)
    {
        ExitCode = exitCode;
        TextKey = textKey;
        Arguments = arguments ?? [];
    }

    public int ExitCode { get; } = ExitCodes.Unexpected;

    public string TextKey { get; } = TextKeys.ErrorUnexpected;

    public IReadOnlyList<object?> Arguments { get; } = [];
}
