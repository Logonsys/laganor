namespace Laganor.Core.Configuration;

public interface IBootstrapValues
{
    string? Read(string key);
}

public sealed class BootstrapValues : IBootstrapValues
{
    private readonly Func<string, string?> _get;

    public BootstrapValues(Func<string, string?> get)
    {
        ArgumentNullException.ThrowIfNull(get);
        _get = get;
    }

    public static BootstrapValues Empty { get; } = new(_ => null);

    public string? Read(string key)
    {
        ArgumentNullException.ThrowIfNull(key);
        return _get(key) is { } value && !string.IsNullOrWhiteSpace(value) ? value.Trim() : null;
    }
}
