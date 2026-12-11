using System.Globalization;
using System.Runtime.Versioning;
using Laganor.Core.Platform;
using Laganor.Platform.Internal;

namespace Laganor.Platform.Unix;

[UnsupportedOSPlatform("windows")]
public sealed class UnixStagingDirectoryPermissions : IStagingDirectoryPermissions
{
    public const UnixFileMode DirectoryMode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;

    public void Prepare(string directory, IReadOnlyCollection<string>? additionalPrincipals = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);

        var full = Path.GetFullPath(directory);
        if (Directory.Exists(full))
        {
            return;
        }

        if (Path.GetDirectoryName(full) is { } parent && !Directory.Exists(parent))
        {
            UnixDataDirectoryHardening.CreateRootDirectory(parent);
        }

        Directory.CreateDirectory(full, DirectoryMode);
    }

    public StagingDirectoryReport Check(string directory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);

        var full = Path.GetFullPath(directory);
        if (!Directory.Exists(full))
        {
            return StagingDirectoryReport.Missing(full);
        }

        UnixFileMode mode;
        try
        {
            mode = File.GetUnixFileMode(full);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
            return StagingProbe.Failed(full, ex);
        }

        var owner = UnixNative.TryGetOwnerWithStatx(full, out var uid) ? uid.ToString(CultureInfo.InvariantCulture) : "unknown";
        var access = new List<StagingAccessEntry>
        {
            new($"owner:{owner}", Triplet(mode, UnixFileMode.UserRead, UnixFileMode.UserWrite, UnixFileMode.UserExecute)),
            new("group", Triplet(mode, UnixFileMode.GroupRead, UnixFileMode.GroupWrite, UnixFileMode.GroupExecute)),
            new("other", Triplet(mode, UnixFileMode.OtherRead, UnixFileMode.OtherWrite, UnixFileMode.OtherExecute)),
        };
        return StagingProbe.Report(full, inheritsPermissions: false, access);
    }

    private static string Triplet(UnixFileMode mode, UnixFileMode read, UnixFileMode write, UnixFileMode execute)
        => string.Concat(
            (mode & read) != 0 ? "r" : "-",
            (mode & write) != 0 ? "w" : "-",
            (mode & execute) != 0 ? "x" : "-");
}
