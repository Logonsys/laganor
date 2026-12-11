namespace Laganor.Core.Engines;

public enum BackupKind
{
    Full,
    Differential,
    Incremental,
    Log,
}

public enum BackupUnit
{
    Database,
    Instance,
    Globals,
}

public sealed record BackupMethod(BackupKind Kind, BackupUnit Unit, string ArtifactExtension);

public sealed record UnsupportedBackupKind(BackupKind Kind, string ReasonCode);

public sealed record KindEligibility(BackupKind Kind, string Code);

public sealed record EngineCapabilities
{
    public required IReadOnlyList<BackupMethod> BackupMethods { get; init; }

    public bool RequiresSharedStaging { get; init; }

    public bool SupportsNativeVerify { get; init; }

    public bool SupportsProvisioning { get; init; }

    public bool SupportsCopyOnly { get; init; }

    public bool SupportsDirectWrite { get; init; }

    public IReadOnlyList<UnsupportedBackupKind> UnsupportedKinds { get; init; } = [];

    public IReadOnlyList<KindEligibility> Eligibility { get; init; } = [];

    public Restore.RestoreCapabilities? Restore { get; init; }

    public IReadOnlyList<string> ArtifactExtensions
        => [.. BackupMethods.Select(m => m.ArtifactExtension).Distinct(StringComparer.Ordinal)];

    public BackupMethod? FindMethod(BackupKind kind, BackupUnit unit)
        => BackupMethods.FirstOrDefault(m => m.Kind == kind && m.Unit == unit);

    public bool Supports(BackupKind kind, BackupUnit unit) => FindMethod(kind, unit) is not null;

    public string? UnsupportedReason(BackupKind kind)
        => Supports(kind, BackupUnit.Database) || Supports(kind, BackupUnit.Instance)
            ? null
            : UnsupportedKinds.FirstOrDefault(u => u.Kind == kind)?.ReasonCode ?? EngineErrorCodes.BackupKindNotDeclared;

    public string? EligibilityCode(BackupKind kind) => Eligibility.FirstOrDefault(e => e.Kind == kind)?.Code;
}
