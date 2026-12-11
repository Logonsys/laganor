using Laganor.Core.Storage;
using Laganor.Storage.S3;
using Xunit;

namespace Laganor.Server.Tests;

public sealed class S3CompositionTests
{
    [Fact]
    public async Task TheServerComposesTheS3Provider()
    {
        await using var factory = new LaganorFactory();
        (await factory.CompleteSetupAsync()).Dispose();

        var registry = factory.Service<IStorageProviderRegistry>();

        Assert.IsType<S3StorageProvider>(registry.Resolve(S3StorageProvider.ProviderKind));
    }
}
