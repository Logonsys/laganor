namespace Laganor.Core.Engines;

public sealed record DatabaseInfo(string Name, long SizeBytes, bool IsOnline, bool IsSystem, string? State = null)
{
    public BackupUnit Unit { get; init; } = BackupUnit.Database;

    public string? Detail { get; init; }

    public IReadOnlyDictionary<BackupKind, string> Ineligible { get; init; } = new Dictionary<BackupKind, string>();

    public string? IneligibleReason(BackupKind kind) => Ineligible.TryGetValue(kind, out var reason) ? reason : null;

    public string? SkipCode { get; init; }
}
