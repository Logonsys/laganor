using Laganor.Core.Preflight;

namespace Laganor.Core.Platform;

public interface IStagingDirectoryPermissions
{
    void Prepare(string directory, IReadOnlyCollection<string>? additionalPrincipals = null);

    StagingDirectoryReport Check(string directory);
}

public static class StagingFindings
{
    public const string PathMissing = "core.staging-path-missing";
    public const string NotWritable = "core.staging-not-writable";
    public const string InheritsPermissions = "core.staging-inherits-permissions";
    public const string CheckFailed = "core.staging-check-failed";

    public const string PathArgument = "path";
    public const string ReasonArgument = "reason";
}

public sealed record StagingAccessEntry(string Principal, string Access);

public sealed record StagingDirectoryReport(
    string Path,
    bool Exists,
    bool Writable,
    bool InheritsPermissions,
    IReadOnlyList<StagingAccessEntry> Access,
    IReadOnlyList<HardeningFinding> Findings)
{
    public CheckStatus Status => Findings.Count == 0 ? CheckStatus.Ok : CheckStatus.Warning;

    public static StagingDirectoryReport Missing(string path)
        => new(
            path,
            Exists: false,
            Writable: false,
            InheritsPermissions: false,
            [],
            [HardeningFinding.Create(StagingFindings.PathMissing, (StagingFindings.PathArgument, path))]);
}
