using Laganor.Core.Storage;
using Laganor.Storage.Contract;
using Xunit;

namespace Laganor.Storage.AzureBlob.Tests;

[Collection(AzuriteTestGroup.Name)]
[Trait("Category", "Integration")]
public sealed class AzureBlobContractTests(AzuriteFixture azurite) : StorageContractTests
{
    protected override async Task<IBackupStorage> CreateStorageAsync()
    {
        var container = await azurite.CreateContainerAsync();
        return AzuriteFixture.Storage(azurite.Settings(container, change: s => s[AzureBlobSettings.BlockSizeBytesSetting] = 256 * 1024));
    }
}

[Collection(AzuriteTestGroup.Name)]
[Trait("Category", "Integration")]
public sealed class AzureBlobPrefixedSasContractTests(AzuriteFixture azurite) : StorageContractTests
{
    protected override int LargeObjectSize => (3 * 1024 * 1024) + 77;

    protected override async Task<IBackupStorage> CreateStorageAsync()
    {
        var container = await azurite.CreateContainerAsync();
        return AzuriteFixture.Storage(
            azurite.Settings(container, "sas", s =>
            {
                s.Remove(AzureBlobSettings.AccountNameSetting);
                s[AzureBlobSettings.PrefixSetting] = "site-a/laganor";
                s[AzureBlobSettings.UploadConcurrencySetting] = 2;
                s[AzureBlobSettings.BlockSizeBytesSetting] = 1024 * 1024;
            }),
            new TestSecrets().With(AzureBlobClients.SasTokenSecret, AzuriteFixture.ContainerSas(container)));
    }
}
