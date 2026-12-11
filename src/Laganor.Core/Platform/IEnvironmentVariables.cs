namespace Laganor.Core.Platform;

public interface IEnvironmentVariables
{
    string? GetVariable(string name);
}

public sealed class ProcessEnvironmentVariables : IEnvironmentVariables
{
    public string? GetVariable(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        return Environment.GetEnvironmentVariable(name);
    }
}
