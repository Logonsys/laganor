namespace Laganor.Core.Engines;

public sealed record ConnectionTestResult(
    bool Success,
    string? ProductVersion = null,
    string? Edition = null,
    string? ErrorDetail = null,
    TimeSpan Elapsed = default)
{
    public string? ProductName { get; init; }

    public string? LoginName { get; init; }
}
