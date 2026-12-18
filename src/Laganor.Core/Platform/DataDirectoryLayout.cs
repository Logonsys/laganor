namespace Laganor.Core.Platform;

public sealed record DataDirectoryReport(HardeningReport Private, StagingDirectoryReport Staging);

public sealed class DataDirectoryLayout
{
    private readonly AppPaths _paths;
    private readonly IDataDirectoryHardening _hardening;
    private readonly IStagingDirectoryPermissions _staging;

    public DataDirectoryLayout(AppPaths paths, IDataDirectoryHardening hardening, IStagingDirectoryPermissions staging)
    {
        ArgumentNullException.ThrowIfNull(paths);
        ArgumentNullException.ThrowIfNull(hardening);
        ArgumentNullException.ThrowIfNull(staging);

        _paths = paths;
        _hardening = hardening;
        _staging = staging;
    }

    public void EnsureRoot()
    {
        if (!Directory.Exists(_paths.RootDirectory))
        {
            _hardening.CreateRoot(_paths.RootDirectory);
        }
    }

    public void Prepare(IReadOnlyCollection<string>? additionalPrincipals = null)
    {
        EnsureRoot();
        _hardening.Apply(_paths.PrivateDirectory, additionalPrincipals);
        _staging.Prepare(_paths.StagingDirectory, additionalPrincipals);
    }

    public void PrepareConsoleAddress(string url, bool overwrite, IReadOnlyCollection<string>? additionalPrincipals = null)
    {
        EnsureRoot();
        var path = _paths.ConsoleAddressPath;
        if ((overwrite || !File.Exists(path)) && !Configuration.ConsoleAddressFile.TryWrite(_paths, url))
        {
            throw new DataDirectoryException(DataDirectoryErrors.Inaccessible, $"The file {path} cannot be written.");
        }

        if (additionalPrincipals is { Count: > 0 })
        {
            _hardening.AllowWrite(path, additionalPrincipals);
        }
    }

    public void EnsurePrivateDirectory()
    {
        if (!Directory.Exists(_paths.PrivateDirectory))
        {
            EnsureRoot();
            _hardening.Apply(_paths.PrivateDirectory);
            return;
        }

        RequireTrustedOwner();
    }

    public HardeningReport RequireTrustedOwner(IReadOnlyCollection<string>? additionalPrincipals = null)
    {
        var report = _hardening.Check(_paths.PrivateDirectory, additionalPrincipals);
        if (report.Findings.FirstOrDefault(f => f.Code == HardeningFindings.WrongOwner) is { } finding)
        {
            var owner = finding.Arguments.GetValueOrDefault(HardeningFindings.OwnerArgument, "unknown");
            throw new DataDirectoryException(
                DataDirectoryErrors.ForeignOwner,
                $"The private directory {report.Path} is owned by {owner}, which is not one of Laganor's accounts; it will not be used. Remove it or give it to SYSTEM, Administrators or the service account.");
        }

        if (report.Findings.FirstOrDefault(f => f.Code == HardeningFindings.CheckFailed) is { } failed)
        {
            throw new DataDirectoryException(
                DataDirectoryErrors.Inaccessible,
                $"The private directory {report.Path} cannot be inspected ({failed.Arguments.GetValueOrDefault(HardeningFindings.ReasonArgument, "unknown")}); run Laganor as an account that has access to it.");
        }

        return report;
    }

    public DataDirectoryReport Check(IReadOnlyCollection<string>? additionalPrincipals = null)
        => new(_hardening.Check(_paths.PrivateDirectory, additionalPrincipals), _staging.Check(_paths.StagingDirectory));
}
