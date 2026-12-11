using System.Text.Json.Nodes;
using Laganor.Core.Storage;
using Laganor.Persistence;
using Laganor.Persistence.Targets;
using Laganor.Storage.AzureBlob;
using Xunit;

namespace Laganor.Server.Tests;

public sealed class AzureBlobCompositionTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task TheServerComposesTheAzureBlobProviderAndValidatesItsTargets()
    {
        await using var factory = new LaganorFactory();
        (await factory.CompleteSetupAsync()).Dispose();
        var registry = factory.Service<IStorageProviderRegistry>();
        var repository = factory.Service<IStorageTargetRepository>();

        await repository.CreateAsync(Target("azure", new JsonObject
        {
            [AzureBlobSettings.AccountNameSetting] = "laganortest",
            [AzureBlobSettings.ContainerSetting] = "backups",
            [AzureBlobSettings.AuthenticationSetting] = "managed-identity",
        }), "admin", Ct);
        var refused = await Assert.ThrowsAsync<PersistenceValidationException>(() => repository.CreateAsync(Target("bad", new JsonObject
        {
            [AzureBlobSettings.AccountNameSetting] = "laganortest",
            [AzureBlobSettings.AuthenticationSetting] = "shared-key",
        }), "admin", Ct));

        Assert.IsType<AzureBlobStorageProvider>(registry.Resolve(AzureBlobStorageProvider.ProviderKind));
        Assert.NotNull(await factory.Service<IStorageTargetStore>().GetAsync("azure", Ct));
        Assert.Contains(refused.Errors, e => e.Code == AzureBlobCodes.ContainerRequired);
    }

    private static StorageTarget Target(string id, JsonObject settings)
        => new() { Id = id, Name = id, Kind = AzureBlobStorageProvider.ProviderKind, Settings = settings };
}
