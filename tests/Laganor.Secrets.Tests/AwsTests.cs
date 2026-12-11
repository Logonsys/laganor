using System.Text;
using System.Text.Json.Nodes;
using Amazon.KeyManagementService;
using Amazon.KeyManagementService.Model;
using Amazon.Runtime;
using Amazon.SecretsManager;
using Amazon.SecretsManager.Model;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Configurations;
using DotNet.Testcontainers.Containers;
using Laganor.Core.Secrets;
using Laganor.Core.Secrets.External;
using Laganor.Secrets.Aws;
using Microsoft.Extensions.Options;
using Xunit;

namespace Laganor.Secrets.Tests;

public sealed class MotoFixture : IAsyncLifetime
{
    public const string Image = "motoserver/moto:5.2.6";
    public const int Port = 5000;
    public const string Region = "eu-central-1";
    public const string AccessKeyId = "AKIALAGANORTESTS0001";
    public const string SecretAccessKey = "laganor-tests-secret-access-key";

    private IContainer? _container;

    public string Endpoint { get; private set; } = "";

    public async ValueTask InitializeAsync()
    {
        TestcontainersSettings.ResourceReaperEnabled = false;
        _container = new ContainerBuilder(Image)
            .WithName(Containers.Name("moto"))
            .WithLabel(Containers.Label, "moto")
            .WithPortBinding(Port, assignRandomHostPort: true)
            .WithWaitStrategy(Wait.ForUnixContainer().UntilHttpRequestIsSucceeded(r => r.ForPort(Port).ForPath("/moto-api/")))
            .Build();
        await _container.StartAsync().ConfigureAwait(false);
        Endpoint = Containers.Http("127.0.0.1", _container.GetMappedPublicPort(Port));
    }

    public async ValueTask DisposeAsync()
    {
        if (_container is not null)
        {
            await _container.DisposeAsync().ConfigureAwait(false);
        }
    }

    public AmazonKeyManagementServiceClient Kms()
        => new(new BasicAWSCredentials(AccessKeyId, SecretAccessKey), AwsKmsVaultKeyProtector.ConfigFor(new AwsKmsOptions { ServiceUrl = Endpoint, Region = Region }));

    public AmazonSecretsManagerClient SecretsManager()
        => new(new BasicAWSCredentials(AccessKeyId, SecretAccessKey), new AmazonSecretsManagerConfig { ServiceURL = Endpoint, AuthenticationRegion = Region });
}

[Trait("Category", "Integration")]
public sealed class AwsTests(MotoFixture moto) : IClassFixture<MotoFixture>, IDisposable
{
    private readonly TestFolder _folder = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _folder.Dispose();

    [Fact]
    public async Task TheVaultKeyIsWrappedWithAKmsKeyAndAnUnreachableKmsKeepsTheVaultClosed()
    {
        using var admin = moto.Kms();
        var key = (await admin.CreateKeyAsync(new CreateKeyRequest { Description = "laganor vault key" }, Ct)).KeyMetadata.Arn;
        var options = Options.Create(new AwsKmsOptions { KeyId = key, Region = MotoFixture.Region, ServiceUrl = moto.Endpoint });

        using (var protector = new AwsKmsVaultKeyProtector(_folder.Paths, new OpenHardening(), TimeProvider.System, VaultOptions.WithCache(0), options, moto.Kms()))
        {
            var store = Store(protector);
            store.Initialize();
            store.SetString("db-password-crm", "Wrapped-By-Kms");
            Assert.Equal(key, protector.RecordedKeyReference(VaultKeySlot.Current));
        }

        using var reopened = new AwsKmsVaultKeyProtector(_folder.Paths, new OpenHardening(), TimeProvider.System, VaultOptions.WithCache(0), options, moto.Kms());
        var again = Store(reopened);
        Assert.Equal("Wrapped-By-Kms", again.GetString("db-password-crm"));

        again.RotateKey();
        Assert.Equal("Wrapped-By-Kms", again.GetString("db-password-crm"));

        var unreachable = Options.Create(new AwsKmsOptions { KeyId = key, Region = MotoFixture.Region, ServiceUrl = Containers.Http("127.0.0.1", 1) });
        using var closed = new AwsKmsVaultKeyProtector(_folder.Paths, new OpenHardening(), TimeProvider.System, VaultOptions.WithCache(0), unreachable, Unreachable());
        var error = Assert.Throws<SecretVaultException>(() => Store(closed).GetString("db-password-crm"));
        Assert.Equal(SecretVaultErrors.KeyUnavailable, error.Code);
        Assert.Equal(SecretVaultErrors.KeyUnavailable, Store(closed).GetStatus().ErrorCode);
    }

    private static AmazonKeyManagementServiceClient Unreachable()
        => new(
            new BasicAWSCredentials(MotoFixture.AccessKeyId, MotoFixture.SecretAccessKey),
            new AmazonKeyManagementServiceConfig { ServiceURL = Containers.Http("127.0.0.1", 1), AuthenticationRegion = MotoFixture.Region, MaxErrorRetry = 0 });

    [Fact]
    public async Task AWrappedKeyThatWasAlteredIsRefusedByKms()
    {
        using var admin = moto.Kms();
        var key = (await admin.CreateKeyAsync(new CreateKeyRequest(), Ct)).KeyMetadata.Arn;
        var options = Options.Create(new AwsKmsOptions { KeyId = key, Region = MotoFixture.Region, ServiceUrl = moto.Endpoint });
        using var protector = new AwsKmsVaultKeyProtector(_folder.Paths, new OpenHardening(), TimeProvider.System, VaultOptions.WithCache(0), options, moto.Kms());
        var store = Store(protector);
        store.Initialize();

        var bytes = await File.ReadAllBytesAsync(protector.BlobPath, Ct);
        bytes[^3] ^= 0x55;
        await File.WriteAllBytesAsync(protector.BlobPath, bytes, Ct);

        var error = Assert.Throws<SecretVaultException>(() => protector.LoadKey(VaultKeySlot.Current));
        Assert.Contains(error.Code, new[] { SecretVaultErrors.KeyUnwrapFailed, SecretVaultErrors.KeyUnavailable });
    }

    [Fact]
    public async Task SecretsManagerSecretsAreReadWithTheirVersionAndMissingOnesAreReported()
    {
        using var admin = moto.SecretsManager();
        var name = "laganor/crm-" + Guid.NewGuid().ToString("N")[..8];
        await admin.CreateSecretAsync(new CreateSecretRequest { Name = name, SecretString = "{\"username\":\"backup\",\"password\":\"Aws-Value-1\"}" }, Ct);
        var binary = "laganor/key-" + Guid.NewGuid().ToString("N")[..8];
        await admin.CreateSecretAsync(new CreateSecretRequest { Name = binary, SecretBinary = new MemoryStream(Encoding.UTF8.GetBytes("Binary-Value")) }, Ct);

        using var provider = new AwsSecretsManagerProvider();
        var source = new SecretSource
        {
            Id = "aws",
            Name = "aws",
            Kind = AwsSecretsManagerProvider.ProviderKind,
            Settings = new JsonObject
            {
                [AwsSecretsManagerProvider.RegionSetting] = MotoFixture.Region,
                [AwsSecretsManagerProvider.EndpointSetting] = moto.Endpoint,
                [AwsSecretsManagerProvider.AuthSetting] = AwsSecretsManagerProvider.KeysAuth,
                [AwsSecretsManagerProvider.AccessKeyIdSetting] = MotoFixture.AccessKeyId,
            },
        };
        Assert.Empty(new SecretSourceProviderRegistry([provider]).Validate(source));
        var credentials = new GivenCredentials(new() { [AwsSecretsManagerProvider.SecretAccessKeySecret] = MotoFixture.SecretAccessKey });

        var fetched = await provider.FetchAsync(source, name, credentials, Ct);
        Assert.Equal("Aws-Value-1", Encoding.UTF8.GetString(ExternalSecretResolver.SelectField(fetched.Value, "password")));
        Assert.False(string.IsNullOrEmpty(fetched.Version));
        Assert.Equal("Binary-Value", Text.Of(await provider.FetchAsync(source, binary, credentials, Ct)));

        var missing = await Assert.ThrowsAsync<SecretSourceException>(() => provider.FetchAsync(source, "laganor/none", credentials, Ct));
        Assert.Equal(SecretSourceErrors.NotFound, missing.Code);

        await admin.PutSecretValueAsync(new PutSecretValueRequest { SecretId = name, SecretString = "{\"password\":\"Aws-Value-2\"}" }, Ct);
        var directory = new OneSource(source);
        var vault = new MemorySecrets();
        vault.SetString(SecretSourceSecretNames.For("aws", AwsSecretsManagerProvider.SecretAccessKeySecret), MotoFixture.SecretAccessKey);
        using var resolver = new ExternalSecretResolver(directory, new SecretSourceProviderRegistry([provider]), vault, TimeProvider.System);
        var store = new ReferencingSecretStore(vault, directory, () => resolver);
        store.SetReference(new ExternalSecretReference("db-password-crm", "aws", name, "password"));
        Assert.Equal("Aws-Value-2", store.GetString("db-password-crm"));
        Assert.False(vault.Exists("db-password-crm"));

        await admin.DeleteSecretAsync(new DeleteSecretRequest { SecretId = name, ForceDeleteWithoutRecovery = true }, Ct);
        var gone = await resolver.RefreshAsync(directory.FindReference("db-password-crm")!, force: true, Ct);
        Assert.False(gone.Available);
        Assert.Equal(SecretSourceErrors.NotFound, gone.ErrorCode);
    }

    [Fact]
    public async Task AnUnreachableEndpointIsTransient()
    {
        using var provider = new AwsSecretsManagerProvider();
        var source = new SecretSource
        {
            Id = "aws-down",
            Name = "aws-down",
            Kind = AwsSecretsManagerProvider.ProviderKind,
            Settings = new JsonObject
            {
                [AwsSecretsManagerProvider.RegionSetting] = MotoFixture.Region,
                [AwsSecretsManagerProvider.EndpointSetting] = Containers.Http("127.0.0.1", 1),
                [AwsSecretsManagerProvider.AuthSetting] = AwsSecretsManagerProvider.KeysAuth,
                [AwsSecretsManagerProvider.AccessKeyIdSetting] = MotoFixture.AccessKeyId,
            },
        };
        var credentials = new GivenCredentials(new() { [AwsSecretsManagerProvider.SecretAccessKeySecret] = MotoFixture.SecretAccessKey });

        var error = await Assert.ThrowsAsync<SecretSourceException>(() => provider.FetchAsync(source, "laganor/x", credentials, Ct));

        Assert.Equal(SecretSourceErrors.Unreachable, error.Code);
        Assert.False(error.IsAuthoritative);
    }

    private VaultSecretStore Store(IVaultKeyProtector protector)
        => new(_folder.Paths.VaultPath, protector, new OpenHardening(), TimeProvider.System, TimeSpan.FromSeconds(10));
}
