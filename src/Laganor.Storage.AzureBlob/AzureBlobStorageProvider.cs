using Azure.Storage.Blobs;
using Laganor.Core.Configuration;
using Laganor.Core.Storage;

namespace Laganor.Storage.AzureBlob;

public sealed class AzureBlobStorageProvider : IStorageProvider, IStorageAccessPolicySource
{
    public const string ProviderKind = "azure-blob";

    private readonly TimeProvider _time;
    private readonly Action<BlobClientOptions>? _configure;

    public AzureBlobStorageProvider(TimeProvider time)
        : this(time, null)
    {
    }

    internal AzureBlobStorageProvider(TimeProvider time, Action<BlobClientOptions>? configure)
    {
        ArgumentNullException.ThrowIfNull(time);
        _time = time;
        _configure = configure;
    }

    public string Kind => ProviderKind;

    public StorageReadCost ReadCostOf(StorageTarget target)
    {
        ArgumentNullException.ThrowIfNull(target);
        return string.Equals(target.GetString(AzureBlobSettings.AccessTierSetting), "archive", StringComparison.Ordinal)
            ? StorageReadCost.Offline
            : StorageReadCost.Metered;
    }

    public StorageCapabilities Capabilities { get; } = AzureBlobBackupStorage.CapabilitiesFor(immutability: true);

    public IReadOnlyList<SettingDescriptor> Settings { get; } = AzureBlobSettings.Descriptors();

    public IReadOnlyList<string> SecretNames { get; } =
        [AzureBlobClients.AccountKeySecret, AzureBlobClients.SasTokenSecret, AzureBlobClients.ClientSecretSecret];

    public StorageProviderDescription Description { get; } = new()
    {
        DisplayOrder = 30,
        Fields =
        [
            new StorageField(AzureBlobSettings.AccountNameSetting, StorageFieldKind.Text) { Required = true },
            new StorageField(AzureBlobSettings.ContainerSetting, StorageFieldKind.Text) { Required = true },
            new StorageField(AzureBlobSettings.PrefixSetting, StorageFieldKind.Text),
            new StorageField(AzureBlobSettings.AuthenticationSetting, StorageFieldKind.Choice)
            {
                Required = true,
                Default = "shared-key",
                Choices = ["shared-key", "sas", "managed-identity", "client-secret", "workload-identity"],
                Monospace = false,
            },
            new StorageField(AzureBlobSettings.TenantIdSetting, StorageFieldKind.Text) { Required = true, VisibleWhen = "authentication=client-secret|workload-identity" },
            new StorageField(AzureBlobSettings.ClientIdSetting, StorageFieldKind.Text) { VisibleWhen = "authentication=managed-identity|client-secret|workload-identity" },
            new StorageField(AzureBlobClients.AccountKeySecret, StorageFieldKind.Secret) { Required = true, VisibleWhen = "authentication=shared-key" },
            new StorageField(AzureBlobClients.SasTokenSecret, StorageFieldKind.Secret) { Required = true, VisibleWhen = "authentication=sas" },
            new StorageField(AzureBlobClients.ClientSecretSecret, StorageFieldKind.Secret) { Required = true, VisibleWhen = "authentication=client-secret" },
            new StorageField(AzureBlobSettings.ServiceUrlSetting, StorageFieldKind.Url) { Advanced = true },
        ],
        Protection = new StorageProtectionDescription
        {
            Kind = StorageLockKind.ImmutabilityPolicy,
            ModeSetting = AzureBlobSettings.ImmutabilitySetting,
            Modes = ["locked", "unlocked"],
            DaysSetting = AzureBlobSettings.ImmutabilityDaysSetting,
            MaxDays = AzureBlobSettings.MaxImmutabilityDays,
            SuggestedDays = [30, 14, 90, 365],
        },
        Transfer = new StorageTransferDescription
        {
            ParallelUploadsSetting = AzureBlobSettings.UploadConcurrencySetting,
            ParallelUploadChoices = [4, 1, 8],
            DefaultParallelUploads = AzureBlobSettings.DefaultUploadConcurrency,
            StorageClassSetting = AzureBlobSettings.AccessTierSetting,
            StorageClasses = ["", "hot", "cool", "cold"],
        },
    };

    public StorageAccessPolicy DescribeAccess(StorageTarget target, StorageAccessContext context)
    {
        ArgumentNullException.ThrowIfNull(target);
        var settings = AzureBlobSettings.Parse(target.Settings, out var diagnostics);
        if (settings is null)
        {
            var first = diagnostics[0];
            throw new StorageException(StorageErrorKind.Permanent, first.Code, $"Storage target '{target.Id}' has invalid Azure Blob Storage settings ({first.Code} at {first.Field}).");
        }

        return AzureBlobAccessPolicy.Describe(settings);
    }

    public IReadOnlyList<StorageDiagnostic> Validate(StorageTarget target)
    {
        ArgumentNullException.ThrowIfNull(target);
        return AzureBlobSettings.Validate(target.Settings);
    }

    public IBackupStorage Create(StorageTarget target, IStorageSecretSource secrets)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(secrets);
        var settings = AzureBlobSettings.Parse(target.Settings, out var diagnostics);
        if (settings is null)
        {
            var first = diagnostics[0];
            throw new StorageException(
                StorageErrorKind.Permanent,
                first.Code,
                $"Storage target '{target.Id}' has invalid Azure Blob Storage settings ({first.Code} at {first.Field}).");
        }

        return new AzureBlobBackupStorage(AzureBlobClients.Service(settings, secrets, _configure), settings, _time)
        {
            SasToken = settings.Authentication == AzureBlobAuthentication.Sas ? AzureBlobClients.SasToken(secrets) : null,
        };
    }
}
