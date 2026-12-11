namespace Laganor.Core.Engines;

public sealed class EngineOperationException : Exception
{
    public EngineOperationException()
    {
    }

    public EngineOperationException(string message)
        : base(message)
    {
    }

    public EngineOperationException(string message, Exception innerException)
        : base(message, innerException)
    {
    }

    public EngineOperationException(string code, string message, Exception? innerException = null)
        : base(message, innerException)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(code);
        Code = code;
    }

    public string Code { get; } = EngineErrorCodes.Unspecified;
}
