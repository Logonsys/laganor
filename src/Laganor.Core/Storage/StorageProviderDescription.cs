namespace Laganor.Core.Storage;

public enum StorageFieldKind
{
    Text,
    Path,
    Url,
    Number,
    Secret,
    SecretText,
    Switch,
    Choice,
    HostKey,
    Authorization,
}

public sealed record StorageField(string Name, StorageFieldKind Kind)
{
    public bool Required { get; init; }

    public string? Default { get; init; }

    public IReadOnlyList<string> Choices { get; init; } = [];

    public bool Monospace { get; init; } = true;

    public bool Advanced { get; init; }

    public string? VisibleWhen { get; init; }

    public bool IsSecret => Kind is StorageFieldKind.Secret or StorageFieldKind.SecretText;

    public bool IsVisible(Func<string, string?> value)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (VisibleWhen is null)
        {
            return true;
        }

        var cut = VisibleWhen.IndexOf('=', StringComparison.Ordinal);
        if (cut <= 0)
        {
            return true;
        }

        var current = value(VisibleWhen[..cut]);
        return VisibleWhen[(cut + 1)..].Split('|').Contains(current ?? "", StringComparer.Ordinal);
    }
}

public enum StorageLockKind
{
    None,
    ObjectLock,
    ImmutabilityPolicy,
}

public sealed record StorageProtectionDescription
{
    public static StorageProtectionDescription None { get; } = new();

    public StorageLockKind Kind { get; init; } = StorageLockKind.None;

    public string? ModeSetting { get; init; }

    public string OffMode { get; init; } = "none";

    public IReadOnlyList<string> Modes { get; init; } = [];

    public string? DaysSetting { get; init; }

    public int MaxDays { get; init; }

    public IReadOnlyList<int> SuggestedDays { get; init; } = [];
}

public sealed record StorageTransferDescription
{
    public string? ParallelUploadsSetting { get; init; }

    public IReadOnlyList<int> ParallelUploadChoices { get; init; } = [];

    public int? DefaultParallelUploads { get; init; }

    public string? StorageClassSetting { get; init; }

    public IReadOnlyList<string> StorageClasses { get; init; } = [];
}

public sealed record StorageProviderDescription
{
    public int DisplayOrder { get; init; } = 1000;

    public IReadOnlyList<StorageField> Fields { get; init; } = [];

    public StorageProtectionDescription Protection { get; init; } = StorageProtectionDescription.None;

    public StorageTransferDescription Transfer { get; init; } = new();

    public bool VerifiesHostKey { get; init; }

    public static StorageProviderDescription Basic(IStorageProvider provider)
    {
        ArgumentNullException.ThrowIfNull(provider);
        return new StorageProviderDescription
        {
            Fields =
            [
                .. provider.Settings.Select(s => new StorageField(s.Name, s.Type switch
                {
                    Configuration.SettingType.Boolean => StorageFieldKind.Switch,
                    Configuration.SettingType.WholeNumber => StorageFieldKind.Number,
                    Configuration.SettingType.Choice => StorageFieldKind.Choice,
                    Configuration.SettingType.Path => StorageFieldKind.Path,
                    Configuration.SettingType.Url => StorageFieldKind.Url,
                    _ => StorageFieldKind.Text,
                })
                {
                    Required = s.Required,
                    Default = s.Default,
                    Choices = s.AllowedValues,
                }),
                .. provider.SecretNames.Select(n => new StorageField(n, StorageFieldKind.Secret)),
            ],
        };
    }
}

public sealed record StorageAccessPolicy(string MediaType, string FileName, string Content)
{
    public string? Scope { get; init; }

    public IReadOnlyList<string> Notes { get; init; } = [];
}

public sealed record StorageAccessContext(string? ServiceAccount);

public interface IStorageAccessPolicySource
{
    StorageAccessPolicy DescribeAccess(StorageTarget target, StorageAccessContext context);
}

public sealed record HostKeyInfo(string Algorithm, string Fingerprint, int KeyLength);

public interface IStorageHostKeyScanner
{
    Task<HostKeyInfo> ScanHostKeyAsync(StorageTarget target, CancellationToken cancellationToken = default);
}
