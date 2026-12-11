using System.Security.Cryptography;
using Laganor.Core.Platform;

namespace Laganor.Platform.Internal;

internal static class StagingProbe
{
    public const string ProbePrefix = ".laganor-write-probe-";

    public static StagingDirectoryReport Report(string path, bool inheritsPermissions, IReadOnlyList<StagingAccessEntry> access)
    {
        var findings = new List<HardeningFinding>();
        var writable = CanWrite(path, out var reason);
        if (!writable)
        {
            findings.Add(HardeningFinding.Create(
                StagingFindings.NotWritable,
                (StagingFindings.PathArgument, path),
                (StagingFindings.ReasonArgument, reason ?? "unknown")));
        }

        if (inheritsPermissions)
        {
            findings.Add(HardeningFinding.Create(StagingFindings.InheritsPermissions, (StagingFindings.PathArgument, path)));
        }

        return new StagingDirectoryReport(path, Exists: true, writable, inheritsPermissions, access, findings);
    }

    public static StagingDirectoryReport Failed(string path, Exception ex)
        => new(
            path,
            Exists: true,
            Writable: false,
            InheritsPermissions: false,
            [],
            [HardeningFinding.Create(
                StagingFindings.CheckFailed,
                (StagingFindings.PathArgument, path),
                (StagingFindings.ReasonArgument, ex.GetType().Name))]);

    private static bool CanWrite(string directory, out string? reason)
    {
        var probe = Path.Combine(directory, ProbePrefix + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(8)));
        try
        {
            using (new FileStream(probe, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose))
            {
            }

            reason = null;
            return true;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
            reason = ex.GetType().Name;
            return false;
        }
    }
}
