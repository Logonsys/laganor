using System.Text.Json.Nodes;
using Azure.Core.Pipeline;
using Azure.Storage;
using Azure.Storage.Blobs;
using Azure.Storage.Sas;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Configurations;
using DotNet.Testcontainers.Containers;
using Laganor.Core.Storage;
using Xunit;

namespace Laganor.Storage.AzureBlob.Tests;

[CollectionDefinition(Name)]
public sealed class AzuriteTestGroup : ICollectionFixture<AzuriteFixture>
{
    public const string Name = "Azurite";
}

public sealed class AzuriteFixture : IAsyncLifetime
{
    public const string Image = "mcr.microsoft.com/azure-storage/azurite:3.38.0";
    public const string ContainerLabel = "laganor.tests";
    public const string AccountName = "devstoreaccount1";
    public const string AccountKey = "Eby8vdM02xNOcqFlqUwJPLlmEtlCDXJ1OUzFT50uSRZ6IFsuFq2UVErCz4I6tq/K1SZFPTOtr/KBHBeksoGMGw==";
    public const int BlobPort = 10000;

    private IContainer? _container;

    public Uri ServiceUrl { get; private set; } = new(Urls.Http("localhost"));

    public BlobServiceClient Admin { get; private set; } = null!;

    public async ValueTask InitializeAsync()
    {
        TestcontainersSettings.ResourceReaperEnabled = false;
        _container = new ContainerBuilder(Image)
            .WithName($"laganor-azurite-{Guid.NewGuid():N}"[..28])
            .WithLabel(ContainerLabel, "azurite")
            .WithPortBinding(BlobPort, assignRandomHostPort: true)
            .WithCommand("azurite-blob", "--blobHost", "0.0.0.0", "--blobPort", "10000", "--skipApiVersionCheck", "--inMemoryPersistence")
            .WithWaitStrategy(Wait.ForUnixContainer().UntilMessageIsLogged("successfully listens"))
            .Build();
        await _container.StartAsync().ConfigureAwait(false);
        ServiceUrl = new UriBuilder(Uri.UriSchemeHttp, _container.Hostname, _container.GetMappedPublicPort(BlobPort), AccountName).Uri;
        Admin = new BlobServiceClient(ServiceUrl, new StorageSharedKeyCredential(AccountName, AccountKey));
    }

    public async ValueTask DisposeAsync()
    {
        if (_container is not null)
        {
            await _container.DisposeAsync().ConfigureAwait(false);
        }
    }

    public async Task<string> CreateContainerAsync()
    {
        var name = "t" + Guid.NewGuid().ToString("N");
        await Admin.GetBlobContainerClient(name).CreateAsync(cancellationToken: TestContext.Current.CancellationToken).ConfigureAwait(false);
        return name;
    }

    public JsonObject Settings(string container, string authentication = "shared-key", Action<JsonObject>? change = null)
    {
        var settings = new JsonObject
        {
            [AzureBlobSettings.ServiceUrlSetting] = ServiceUrl.ToString(),
            [AzureBlobSettings.AllowInsecureHttpSetting] = true,
            [AzureBlobSettings.AccountNameSetting] = AccountName,
            [AzureBlobSettings.ContainerSetting] = container,
            [AzureBlobSettings.AuthenticationSetting] = authentication,
        };
        change?.Invoke(settings);
        return settings;
    }

    public static string ContainerSas(string container, BlobContainerSasPermissions permissions = BlobContainerSasPermissions.Read | BlobContainerSasPermissions.Add
        | BlobContainerSasPermissions.Create | BlobContainerSasPermissions.Write | BlobContainerSasPermissions.Delete | BlobContainerSasPermissions.List)
        => new BlobSasBuilder(permissions, DateTimeOffset.UtcNow.AddDays(1)) { BlobContainerName = container }
            .ToSasQueryParameters(new StorageSharedKeyCredential(AccountName, AccountKey))
            .ToString();

    internal static TestSecrets SharedKeySecrets(string key = AccountKey) => new TestSecrets().With(AzureBlobClients.AccountKeySecret, key);

    public static AzureBlobBackupStorage Storage(
        JsonObject settings,
        IStorageSecretSource? secrets = null,
        TimeProvider? time = null,
        HttpPipelinePolicy? policy = null)
    {
        var provider = new AzureBlobStorageProvider(
            time ?? TimeProvider.System,
            policy is null ? null : options => options.AddPolicy(policy, Azure.Core.HttpPipelinePosition.PerRetry));
        var target = new StorageTarget { Id = "azurite", Name = "Azurite", Kind = AzureBlobStorageProvider.ProviderKind, Settings = settings };
        return (AzureBlobBackupStorage)provider.Create(target, secrets ?? SharedKeySecrets());
    }
}
