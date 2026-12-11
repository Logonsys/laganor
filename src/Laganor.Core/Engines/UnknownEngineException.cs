namespace Laganor.Core.Engines;

public sealed class UnknownEngineException : Exception
{
    public UnknownEngineException()
    {
    }

    public UnknownEngineException(string message)
        : base(message)
    {
    }

    public UnknownEngineException(string message, Exception innerException)
        : base(message, innerException)
    {
    }

    public UnknownEngineException(string? engineId, IReadOnlyCollection<string> registeredEngineIds)
        : base(Describe(engineId, registeredEngineIds))
    {
        EngineId = engineId;
    }

    public string? EngineId { get; }

    private static string Describe(string? engineId, IReadOnlyCollection<string> registeredEngineIds)
    {
        ArgumentNullException.ThrowIfNull(registeredEngineIds);
        var registered = registeredEngineIds.Count == 0 ? "none" : string.Join(", ", registeredEngineIds);
        return string.IsNullOrWhiteSpace(engineId)
            ? $"The server profile does not name a database engine. Registered engines: {registered}."
            : $"Database engine '{engineId}' is not registered. Registered engines: {registered}.";
    }
}
