using Laganor.Core.Configuration;
using Laganor.Core.Platform;
using Laganor.Core.Storage;

namespace Laganor.Storage.FileSystem;

public sealed class FileSystemStorageProvider : IStorageProvider, IStorageAccessPolicySource
{
    public const string ProviderKind = "filesystem";
    public const string RootSetting = "root";
    public const string VerifyReadBackSetting = "verifyReadBack";

    private static readonly string[] _knownSettings = [RootSetting, VerifyReadBackSetting];

    private readonly IStorageFileSystem _platform;
    private readonly TimeProvider _time;

    public FileSystemStorageProvider(IStorageFileSystem platform, TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(platform);
        ArgumentNullException.ThrowIfNull(time);
        _platform = platform;
        _time = time;
    }

    public string Kind => ProviderKind;

    public StorageReadCost ReadCostOf(StorageTarget target) => StorageReadCost.Local;

    public StorageCapabilities Capabilities { get; } = FileSystemBackupStorage.CapabilitiesFor(verifyReadBack: true);

    public IReadOnlyList<string> SecretNames { get; } = [];

    public IReadOnlyList<SettingDescriptor> Settings { get; } =
    [
        new(RootSetting, SettingType.Path) { Required = true },
        new(VerifyReadBackSetting, SettingType.Boolean) { Default = "false" },
    ];

    public StorageProviderDescription Description { get; } = new()
    {
        DisplayOrder = 10,
        Fields =
        [
            new StorageField(RootSetting, StorageFieldKind.Path) { Required = true },
            new StorageField(VerifyReadBackSetting, StorageFieldKind.Switch) { Default = "false" },
        ],
    };

    public StorageAccessPolicy DescribeAccess(StorageTarget target, StorageAccessContext context)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(context);
        return FileSystemAccessPolicy.Describe(target.GetString(RootSetting) ?? "", context.ServiceAccount);
    }

    public IReadOnlyList<StorageDiagnostic> Validate(StorageTarget target)
    {
        ArgumentNullException.ThrowIfNull(target);
        var diagnostics = new List<StorageDiagnostic>();
        foreach (var (name, _) in target.Settings)
        {
            if (!_knownSettings.Contains(name, StringComparer.Ordinal))
            {
                diagnostics.Add(new StorageDiagnostic(FileSystemCodes.UnknownSetting, $"settings.{name}"));
            }
        }

        var root = target.GetString(RootSetting);
        if (string.IsNullOrWhiteSpace(root))
        {
            diagnostics.Add(new StorageDiagnostic(FileSystemCodes.RootRequired, $"settings.{RootSetting}"));
        }
        else if (!IsUsableRoot(root))
        {
            diagnostics.Add(new StorageDiagnostic(FileSystemCodes.RootNotAbsolute, $"settings.{RootSetting}"));
        }

        if (target.Settings.ContainsKey(VerifyReadBackSetting) && target.GetBoolean(VerifyReadBackSetting) is null)
        {
            diagnostics.Add(new StorageDiagnostic(FileSystemCodes.SettingInvalid, $"settings.{VerifyReadBackSetting}"));
        }

        return diagnostics;
    }

    public IBackupStorage Create(StorageTarget target, IStorageSecretSource secrets)
    {
        ArgumentNullException.ThrowIfNull(target);
        if (Validate(target).FirstOrDefault(d => d.IsError) is { } first)
        {
            throw new StorageException(StorageErrorKind.Permanent, first.Code, $"Storage target '{target.Id}' has invalid file system settings.");
        }

        return new FileSystemBackupStorage(
            target.GetString(RootSetting)!,
            new FileSystemStorageOptions { VerifyReadBack = target.GetBoolean(VerifyReadBackSetting) ?? false },
            _platform,
            _time);
    }

    public static bool IsUsableRoot(string root)
    {
        ArgumentNullException.ThrowIfNull(root);
        try
        {
            return Path.IsPathFullyQualified(root) && root.IndexOfAny(['\0', '*', '?', '"', '<', '>', '|']) < 0;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }
}

public sealed record FileSystemStorageOptions
{
    public bool VerifyReadBack { get; init; }

    public TimeSpan PartialFileAge { get; init; } = TimeSpan.FromHours(1);

    public int BufferSize { get; init; } = 1024 * 1024;
}

public static class FileSystemCodes
{
    public const string RootRequired = "filesystem.root-required";
    public const string RootNotAbsolute = "filesystem.root-not-absolute";
    public const string RootMissing = "filesystem.root-missing";
    public const string SettingInvalid = "filesystem.setting-invalid";
    public const string UnknownSetting = "filesystem.unknown-setting";
    public const string UnsupportedKey = "filesystem.unsupported-key";
    public const string EscapesRoot = "filesystem.escapes-root";
    public const string LinkRefused = "filesystem.link-refused";
    public const string CaseCollision = "filesystem.case-collision";
    public const string DiskFull = "filesystem.disk-full";
    public const string PathTooLong = "filesystem.path-too-long";
}
