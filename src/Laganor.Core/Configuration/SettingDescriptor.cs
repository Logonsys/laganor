namespace Laganor.Core.Configuration;

public enum SettingType
{
    Text,
    Boolean,
    WholeNumber,
    Choice,
    Path,
    Url,
}

public sealed record SettingDescriptor(string Name, SettingType Type)
{
    public bool Required { get; init; }

    public string? Default { get; init; }

    public IReadOnlyList<string> AllowedValues { get; init; } = [];

    public long? Minimum { get; init; }

    public long? Maximum { get; init; }

    public bool RestoreOption { get; init; }
}
