namespace Laganor.Core.Engines;

public sealed record ProvisionResult(
    bool LoginCreated,
    IReadOnlyList<string> Granted,
    IReadOnlyList<ProvisionFailure> Failed)
{
    public bool Success => Failed.Count == 0;
}

public sealed record ProvisionFailure(string Database, string ErrorDetail);
