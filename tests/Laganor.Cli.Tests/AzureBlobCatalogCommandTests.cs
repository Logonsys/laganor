using System.Text.Json.Nodes;
using Laganor.Core;
using Laganor.Core.Platform;
using Laganor.Core.Secrets;
using Laganor.Core.Storage;
using Laganor.Persistence;
using Laganor.Persistence.Initialization;
using Laganor.Persistence.Targets;
using Laganor.Platform;
using Laganor.Storage.AzureBlob;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Laganor.Cli.Tests;

public sealed class AzureBlobCatalogCommandTests : IAsyncLifetime
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "laganor-tests", Guid.NewGuid().ToString("N"));
    private ServiceProvider? _provider;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private string Home => Path.Combine(_root, "home");

    private IReadOnlyDictionary<string, string> Environment => new Dictionary<string, string>
    {
        ["LAGANOR_HOME"] = Home,
        ["LAGANOR_SECRETS__PROTECTOR"] = "keyfile",
    };

    public async ValueTask InitializeAsync()
    {
        var services = new ServiceCollection();
        services.AddSingleton(new AppPaths(Home));
        services.AddLaganorCore();
        services.AddLaganorPlatform();
        services.AddLaganorPersistence();
        services.AddLaganorAzureBlobStorage();
        services.Configure<SecretVaultOptions>(o => o.Protector = VaultProtectorIds.KeyFile);
        _provider = services.BuildServiceProvider();
        _provider.GetRequiredService<DataDirectoryLayout>().EnsurePrivateDirectory();
        _provider.GetRequiredService<ISecretVault>().Initialize();
        await _provider.GetRequiredService<IDatabaseInitializer>().InitializeAsync(Ct);
        await _provider.GetRequiredService<IStorageTargetRepository>().CreateAsync(
            new StorageTarget
            {
                Id = "azure",
                Name = "Azure",
                Kind = AzureBlobStorageProvider.ProviderKind,
                Settings = new JsonObject
                {
                    [AzureBlobSettings.AccountNameSetting] = "laganortest",
                    [AzureBlobSettings.ContainerSetting] = "backups",
                    [AzureBlobSettings.AuthenticationSetting] = "shared-key",
                },
            },
            cancellationToken: Ct);
    }

    public async ValueTask DisposeAsync()
    {
        if (_provider is not null)
        {
            await _provider.DisposeAsync();
        }

        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    [Fact]
    public async Task TheLocalRebuildKnowsTheAzureBlobProvider()
    {
        var result = await Cli.RunAsync(["local", "catalog", "rebuild", "--target", "azure"], environment: Environment, cancellationToken: Ct);

        Assert.Equal(17, result.ExitCode);
        Assert.Contains(StorageErrorCodes.SecretMissing, result.Error, StringComparison.Ordinal);
        Assert.DoesNotContain(StorageErrorCodes.UnknownProvider, result.Error, StringComparison.Ordinal);
    }
}
