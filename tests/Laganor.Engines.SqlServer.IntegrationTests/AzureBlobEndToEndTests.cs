using System.Collections.Concurrent;
using System.Text;
using System.Text.Json.Nodes;
using Azure.Storage;
using Azure.Storage.Blobs;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;
using Laganor.Core;
using Laganor.Core.Backup;
using Laganor.Core.Catalog;
using Laganor.Core.Configuration;
using Laganor.Core.Crypto;
using Laganor.Core.Notifications;
using Laganor.Core.Restore;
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

namespace Laganor.Engines.SqlServer.IntegrationTests;

[Collection(SqlServerTestGroup.Name)]
[Trait("Category", "Integration")]
public sealed class AzureBlobEndToEndTests(SqlServerFixture fixture) : IAsyncLifetime
{
    private const string AzuriteImage = "mcr.microsoft.com/azure-storage/azurite:3.38.0";
    private const string AccountName = "devstoreaccount1";
    private const string AccountKey = "Eby8vdM02xNOcqFlqUwJPLlmEtlCDXJ1OUzFT50uSRZ6IFsuFq2UVErCz4I6tq/K1SZFPTOtr/KBHBeksoGMGw==";
    private const string BlobContainer = "laganor-e2e";
    private const string Prefix = "site-a";

    private readonly string _root = Path.Combine(fixture.RootDirectory, "azure-" + Guid.NewGuid().ToString("N")[..8]);
    private IContainer? _azurite;
    private ServiceProvider? _provider;
    private Uri _serviceUrl = new UriBuilder(Uri.UriSchemeHttp, "localhost").Uri;

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private ServiceProvider Services => _provider ?? throw new InvalidOperationException("Not initialised.");

    public async ValueTask InitializeAsync()
    {
        _azurite = new ContainerBuilder(AzuriteImage)
            .WithLabel(SqlServerFixture.ContainerLabel, "azurite")
            .WithPortBinding(10000, assignRandomHostPort: true)
            .WithCommand("azurite-blob", "--blobHost", "0.0.0.0", "--blobPort", "10000", "--skipApiVersionCheck", "--inMemoryPersistence")
            .WithWaitStrategy(Wait.ForUnixContainer().UntilMessageIsLogged("successfully listens"))
            .Build();
        await _azurite.StartAsync(Token);
        _serviceUrl = new UriBuilder(Uri.UriSchemeHttp, _azurite.Hostname, _azurite.GetMappedPublicPort(10000), AccountName).Uri;
        await Admin().GetBlobContainerClient(BlobContainer).CreateAsync(cancellationToken: Token);

        Directory.CreateDirectory(_root);
        var secrets = new MemorySecrets();
        secrets.SetString(SqlServerFixture.AdminSecretName, fixture.AdminPassword);
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(new AppPaths(Path.Combine(_root, "home")));
        services.AddSingleton<ISecretStore>(secrets);
        services.AddSingleton<IBackupNotifier, SilentNotifier>();
        services.AddLaganorCore();
        services.AddLaganorPlatform();
        services.AddLaganorPersistence();
        services.AddLaganorSqlServerEngine();
        services.AddLaganorAzureBlobStorage();
        _provider = services.BuildServiceProvider();
        await Services.GetRequiredService<IDatabaseInitializer>().InitializeAsync(Token);
        Services.GetRequiredService<IKeyring>().CreateFirstKey();
        var targets = Services.GetRequiredService<IStorageTargetRepository>();
        await targets.CreateAsync(
            new StorageTarget
            {
                Id = "azure",
                Name = "Azure",
                Kind = AzureBlobStorageProvider.ProviderKind,
                Settings = new JsonObject
                {
                    [AzureBlobSettings.ServiceUrlSetting] = _serviceUrl.ToString(),
                    [AzureBlobSettings.AllowInsecureHttpSetting] = true,
                    [AzureBlobSettings.AccountNameSetting] = AccountName,
                    [AzureBlobSettings.ContainerSetting] = BlobContainer,
                    [AzureBlobSettings.PrefixSetting] = Prefix,
                    [AzureBlobSettings.AuthenticationSetting] = "shared-key",
                    [AzureBlobSettings.BlockSizeBytesSetting] = 256 * 1024,
                    [AzureBlobSettings.UploadConcurrencySetting] = 3,
                },
            },
            cancellationToken: Token);
        await targets.SetSecretAsync("azure", "account-key", Encoding.UTF8.GetBytes(AccountKey), cancellationToken: Token);
    }

    public async ValueTask DisposeAsync()
    {
        if (_provider is not null)
        {
            await _provider.DisposeAsync();
        }

        if (_azurite is not null)
        {
            await _azurite.DisposeAsync();
        }

        SqliteConnection.ClearAllPools();
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    [Fact]
    public async Task BackupToAzureRebuildTheCatalogFromTheContainerAloneAndRestore()
    {
        var server = fixture.AdminProfile(SqlServerFixture.SmallDatabase);
        server.StorageTargets = ["azure"];
        var catalog = Services.GetRequiredService<IBackupCatalog>();

        var report = await Services.GetRequiredService<IBackupOrchestrator>().RunAsync(server, cancellationToken: Token);

        Assert.False(report.AnyFailed, report.FailureDetail ?? string.Join("; ", report.Results.Select(r => r.ErrorDetail)));
        var result = Assert.Single(report.Results);
        var copy = Assert.Single(result.Copies);
        Assert.Equal("azure", copy.TargetId);
        var blobs = new Dictionary<string, long>(StringComparer.Ordinal);
        await foreach (var item in Admin().GetBlobContainerClient(BlobContainer).GetBlobsAsync(cancellationToken: Token))
        {
            blobs[item.Name] = item.Properties.ContentLength ?? 0;
        }

        Assert.Equal(2, blobs.Count);
        Assert.Contains($"{Prefix}/{copy.DataObjectKey}", blobs.Keys);
        Assert.Contains($"{Prefix}/{copy.ManifestKey}", blobs.Keys);
        Assert.True(blobs[$"{Prefix}/{copy.DataObjectKey}"] > 256 * 1024);

        var before = await SnapshotAsync(catalog);
        WipeCatalog();
        Assert.Empty(await SnapshotAsync(catalog));

        var rebuilt = await Services.GetRequiredService<ICatalogMaintenance>().RebuildAsync("azure", cancellationToken: Token);

        Assert.Equal(1, rebuilt.CopiesCommitted);
        Assert.Empty(rebuilt.Problems);
        var after = await SnapshotAsync(catalog);
        Assert.Equal(before.Count, after.Count);
        Assert.All(before.Zip(after), pair => Assert.True(pair.First.Equivalent(pair.Second), $"{pair.First} != {pair.Second}"));

        const string restoredName = "LaganorSmall_FromAzure";
        try
        {
            var restored = await Services.GetRequiredService<IRestoreService>().RestoreAsync(
                new RestoreRequest
                {
                    SourceServer = server,
                    ArtifactId = result.ArtifactId!,
                    RestoreTarget = server,
                    NewDatabaseName = restoredName,
                },
                cancellationToken: Token);

            Assert.Equal("azure", restored.UsedTargetId);
            Assert.True(restored.Verified);
            Assert.Equal(SqlServerFixture.KnownRowName, await fixture.ScalarAsync("SELECT Name FROM dbo.Items WHERE Id = 42;", restoredName, Token));
        }
        finally
        {
            await fixture.DropDatabaseIfExistsAsync(restoredName);
        }
    }

    private BlobServiceClient Admin() => new(_serviceUrl, new StorageSharedKeyCredential(AccountName, AccountKey));

    private static async Task<List<CatalogCopy>> SnapshotAsync(IBackupCatalog catalog)
        => [.. (await catalog.ListAsync(new CatalogQuery(), Token)).Select(e => e.Copy).OrderBy(c => c.ArtifactId, StringComparer.Ordinal)];

    private void WipeCatalog()
    {
        using var connection = new SqliteConnection($"Data Source={Services.GetRequiredService<AppPaths>().DatabasePath};Pooling=False");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM catalog_copies; DELETE FROM catalog_artifacts;";
        command.ExecuteNonQuery();
    }

    private sealed class SilentNotifier : IBackupNotifier
    {
        public Task NotifyAsync(BackupRunReport report, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class MemorySecrets : ISecretStore
    {
        private readonly ConcurrentDictionary<string, byte[]> _values = new(StringComparer.Ordinal);

        public byte[]? GetBytes(string name) => _values.TryGetValue(name, out var value) ? [.. value] : null;

        public void SetBytes(string name, byte[] value) => _values[name] = [.. value];

        public string? GetString(string name) => GetBytes(name) is { } bytes ? Encoding.UTF8.GetString(bytes) : null;

        public void SetString(string name, string value) => SetBytes(name, Encoding.UTF8.GetBytes(value));

        public bool Exists(string name) => _values.ContainsKey(name);

        public void Delete(string name) => _values.TryRemove(name, out _);

        public void Update(string name, SecretTransform transform)
        {
            lock (_values)
            {
                var result = transform(GetBytes(name));
                if (result is null)
                {
                    _values.TryRemove(name, out _);
                }
                else
                {
                    _values[name] = [.. result];
                }
            }
        }

        public void Move(string sourceName, string targetName)
        {
            if (GetBytes(sourceName) is { } value)
            {
                SetBytes(targetName, value);
                Delete(sourceName);
            }
        }

        public IReadOnlyList<string> Names() => [.. _values.Keys];
    }
}
