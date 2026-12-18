using System.Globalization;
using System.Runtime.Versioning;
using Laganor.Core.Platform;

namespace Laganor.Platform.Unix;

[UnsupportedOSPlatform("windows")]
public sealed class UnixDataDirectoryHardening : IDataDirectoryHardening
{
    public const UnixFileMode DirectoryMode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
    public const UnixFileMode PrivateFileMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;

    private const UnixFileMode GroupAndOther =
        UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.GroupExecute
        | UnixFileMode.OtherRead | UnixFileMode.OtherWrite | UnixFileMode.OtherExecute;

    public const UnixFileMode RootMode =
        UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
        | UnixFileMode.GroupRead | UnixFileMode.GroupExecute
        | UnixFileMode.OtherRead | UnixFileMode.OtherExecute;

    private const uint RootUserId = 0;

    public void CreateRoot(string directory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        CreateRootDirectory(Path.GetFullPath(directory));
    }

    public void Apply(string directory, IReadOnlyCollection<string>? additionalPrincipals = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        if (additionalPrincipals is { Count: > 0 })
        {
            throw new NotSupportedException(
                "On Unix the private directory is owner-only and cannot grant other accounts; run Laganor commands as the service account instead.");
        }

        var full = Path.GetFullPath(directory);
        if (!Directory.Exists(full))
        {
            if (Path.GetDirectoryName(full) is { } parent && !Directory.Exists(parent))
            {
                CreateRootDirectory(parent);
            }

            Directory.CreateDirectory(full, DirectoryMode);
        }
        else if (UnixNative.TryGetOwnerWithStatx(full, out var owner) && owner != UnixNative.EffectiveUserId())
        {
            throw new DataDirectoryException(
                DataDirectoryErrors.ForeignOwner,
                $"The directory {full} is owned by uid {owner.ToString(CultureInfo.InvariantCulture)}, not by the account Laganor runs as; its permissions will not be changed.");
        }

        try
        {
            File.SetUnixFileMode(full, DirectoryMode);
        }
        catch (UnauthorizedAccessException ex)
        {
            throw new DataDirectoryException(
                DataDirectoryErrors.ForeignOwner,
                $"The directory {full} belongs to another account than the one Laganor runs as; its permissions will not be changed.",
                ex);
        }
    }

    internal static void CreateRootDirectory(string full)
    {
        if (Directory.Exists(full))
        {
            return;
        }

        if (Path.GetDirectoryName(full) is { } parent)
        {
            Directory.CreateDirectory(parent);
        }

        Directory.CreateDirectory(full, RootMode);
        File.SetUnixFileMode(full, RootMode);
    }

    public HardeningReport Check(string directory, IReadOnlyCollection<string>? additionalPrincipals = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);

        var full = Path.GetFullPath(directory);
        if (!Directory.Exists(full))
        {
            return Missing(full);
        }

        var findings = new List<HardeningFinding>();
        try
        {
            InspectEntry(full, findings);
            foreach (var file in new DirectoryInfo(full).EnumerateFiles())
            {
                if (file.LinkTarget is null && (file.UnixFileMode & GroupAndOther) != 0)
                {
                    findings.Add(ModeTooOpen(file.FullName, file.UnixFileMode));
                }
            }
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
            findings.Add(CheckFailed(full, ex.GetType().Name));
        }

        return new HardeningReport(full, findings);
    }

    public HardeningReport CheckPrivateFile(string path, IReadOnlyCollection<string>? additionalPrincipals = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);

        var full = Path.GetFullPath(path);
        if (!File.Exists(full))
        {
            return Missing(full);
        }

        var findings = new List<HardeningFinding>();
        try
        {
            InspectEntry(full, findings);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
            findings.Add(CheckFailed(full, ex.GetType().Name));
        }

        return new HardeningReport(full, findings);
    }

    public FileStream CreatePrivateFile(string path, FileMode mode, FileAccess access, FileShare share)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);

        var options = new FileStreamOptions { Mode = mode, Access = access, Share = share };
        if (mode is FileMode.CreateNew or FileMode.Create or FileMode.OpenOrCreate)
        {
            options.UnixCreateMode = PrivateFileMode;
        }

        return new FileStream(Path.GetFullPath(path), options);
    }

    private static void InspectEntry(string path, List<HardeningFinding> findings)
    {
        var mode = File.GetUnixFileMode(path);
        if ((mode & GroupAndOther) != 0)
        {
            findings.Add(ModeTooOpen(path, mode));
        }

        var expected = UnixNative.EffectiveUserId();
        if (UnixNative.TryGetOwnerWithStatx(path, out var owner))
        {
            if (owner != expected)
            {
                findings.Add(HardeningFinding.Create(
                    HardeningFindings.WrongOwner,
                    (HardeningFindings.PathArgument, path),
                    (HardeningFindings.OwnerArgument, owner.ToString(CultureInfo.InvariantCulture)),
                    (HardeningFindings.ExpectedOwnerArgument, expected.ToString(CultureInfo.InvariantCulture))));
            }

            return;
        }

        if (expected == RootUserId)
        {
            findings.Add(CheckFailed(path, "owner-undeterminable"));
            return;
        }

        try
        {
            File.SetUnixFileMode(path, mode);
        }
        catch (UnauthorizedAccessException)
        {
            findings.Add(HardeningFinding.Create(
                HardeningFindings.WrongOwner,
                (HardeningFindings.PathArgument, path),
                (HardeningFindings.ExpectedOwnerArgument, expected.ToString(CultureInfo.InvariantCulture))));
        }
    }

    private static HardeningFinding ModeTooOpen(string path, UnixFileMode mode)
        => HardeningFinding.Create(
            HardeningFindings.ModeTooOpen,
            (HardeningFindings.PathArgument, path),
            (HardeningFindings.ModeArgument, Convert.ToString((int)mode, 8)));

    private static HardeningFinding CheckFailed(string path, string reason)
        => HardeningFinding.Create(
            HardeningFindings.CheckFailed,
            (HardeningFindings.PathArgument, path),
            (HardeningFindings.ReasonArgument, reason));

    private static HardeningReport Missing(string path)
        => new(path, [HardeningFinding.Create(HardeningFindings.PathMissing, (HardeningFindings.PathArgument, path))]);
}
