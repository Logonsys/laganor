using System.Runtime.Versioning;
using Laganor.Core;
using Laganor.Core.Platform;
using Laganor.Platform.Unix;

namespace Laganor.Platform.Machine;

[UnsupportedOSPlatform("windows")]
public sealed class UnixMachineFacts : IMachineFacts
{
    private readonly Func<string, bool> _fileExists;
    private readonly Func<string, string?> _readFile;
    private readonly IEnvironmentVariables? _environment;

    public UnixMachineFacts(IEnvironmentVariables? environment = null)
        : this(File.Exists, TryRead, environment)
    {
    }

    public UnixMachineFacts(Func<string, bool> fileExists, Func<string, string?> readFile, IEnvironmentVariables? environment)
    {
        _fileExists = fileExists;
        _readFile = readFile;
        _environment = environment;
    }

    public MachineFacts Describe()
    {
        var uid = UnixNative.EffectiveUserId();
        var container = InContainer();
        var operatingSystem = OperatingSystem.IsMacOS() ? HostOperatingSystem.MacOS : HostOperatingSystem.Linux;
        return new MachineFacts
        {
            HostName = Environment.MachineName,
            Kind = container ? MachineKind.Container : operatingSystem == HostOperatingSystem.MacOS ? MachineKind.MacOS : MachineKind.Linux,
            OperatingSystem = operatingSystem,
            Account = Environment.UserName,
            NetworkAccount = null,
            UserId = (int)uid,
            IsElevated = uid == 0,
        };
    }

    public bool InContainer()
    {
        if (_fileExists("/.dockerenv") || _fileExists("/run/.containerenv"))
        {
            return true;
        }

        if (string.Equals((_environment ?? new ProcessEnvironmentVariables()).GetVariable("DOTNET_RUNNING_IN_CONTAINER"), "true", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var cgroup = _readFile("/proc/1/cgroup") ?? "";
        return cgroup.Contains("docker", StringComparison.Ordinal)
               || cgroup.Contains("kubepods", StringComparison.Ordinal)
               || cgroup.Contains("containerd", StringComparison.Ordinal)
               || cgroup.Contains("libpod", StringComparison.Ordinal);
    }

    private static string? TryRead(string path)
    {
        try
        {
            return File.Exists(path) ? File.ReadAllText(path) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}
