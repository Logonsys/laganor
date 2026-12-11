using Laganor.Core.Configuration;

namespace Laganor.Core.Restore;

public sealed record RestoreRequest
{
    public required ServerProfile SourceServer { get; init; }

    public required string ArtifactId { get; init; }

    public string? PreferredTargetId { get; init; }

    public string? OutputPath { get; init; }

    public bool Verify { get; init; } = true;

    public bool KeepCompressed { get; init; }

    public ServerProfile? RestoreTarget { get; init; }

    public string? NewDatabaseName { get; init; }
}

public enum VerificationOutcome
{
    NotRequested,
    Passed,
    Failed,
    Unsupported,
}

public sealed record RestoreCopyAttempt(string TargetId, bool Succeeded, string? FailureCode = null, string? Detail = null);

public sealed record RestoreResult(
    string BackupPath,
    VerificationOutcome Verification,
    string? VerifyErrorDetail,
    string? RestoredDatabase)
{
    public bool Verified => Verification == VerificationOutcome.Passed;

    public string? UsedTargetId { get; init; }

    public IReadOnlyList<RestoreCopyAttempt> Attempts { get; init; } = [];
}

public enum RestorePhase
{
    Downloading,
    Decrypting,
    Verifying,
    Restoring,
    Done,
}

public sealed record RestoreProgress(RestorePhase Phase, long Completed = 0, long Total = 0)
{
    public string? TargetId { get; init; }
}
