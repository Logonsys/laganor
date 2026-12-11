using System.Text.Json.Nodes;
using Azure.Core;
using Azure.Core.Pipeline;
using Azure.Security.KeyVault.Keys;
using Azure.Security.KeyVault.Keys.Cryptography;
using Azure.Security.KeyVault.Secrets;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Configurations;
using DotNet.Testcontainers.Containers;
using Laganor.Core.Secrets;
using Laganor.Core.Secrets.External;
using Laganor.Secrets.Azure;
using Microsoft.Extensions.Options;
using Xunit;

namespace Laganor.Secrets.Tests;

public sealed class LowkeyVaultFixture : IAsyncLifetime
{
    public const string Image = "nagyesta/lowkey-vault:7.4.30";
    public const int Port = 8443;

    private IContainer? _container;

    public Uri VaultUri { get; private set; } = new(Containers.Https("localhost", Port));

    public TokenCredential Credential { get; } = new StaticToken();

    public async ValueTask InitializeAsync()
    {
        TestcontainersSettings.ResourceReaperEnabled = false;
        _container = new ContainerBuilder(Image)
            .WithName(Containers.Name("lowkey"))
            .WithLabel(Containers.Label, "lowkey-vault")
            .WithEnvironment("LOWKEY_ARGS", "--LOWKEY_VAULT_RELAXED_PORTS=true")
            .WithPortBinding(Port, assignRandomHostPort: true)
            .WithWaitStrategy(Wait.ForUnixContainer().UntilMessageIsLogged("Started LowkeyVaultApp"))
            .Build();
        await _container.StartAsync().ConfigureAwait(false);
        VaultUri = new Uri(Containers.Https("localhost", _container.GetMappedPublicPort(Port)));
    }

    public async ValueTask DisposeAsync()
    {
        if (_container is not null)
        {
            await _container.DisposeAsync().ConfigureAwait(false);
        }
    }

    public static HttpClientTransport TrustingTransport()
        => new(new HttpClientHandler { ServerCertificateCustomValidationCallback = HttpClientHandler.DangerousAcceptAnyServerCertificateValidator });

    public KeyClient Keys() => new(VaultUri, Credential, KeyOptions());

    public SecretClient Secrets() => new(VaultUri, Credential, SecretOptions());

    public static SecretClientOptions SecretOptions() => new() { DisableChallengeResourceVerification = true, Transport = TrustingTransport() };

    public static KeyClientOptions KeyOptions() => new() { DisableChallengeResourceVerification = true, Transport = TrustingTransport() };

    public static CryptographyClientOptions CryptoOptions() => new() { DisableChallengeResourceVerification = true, Transport = TrustingTransport() };

    private sealed class StaticToken : TokenCredential
    {
        public override AccessToken GetToken(TokenRequestContext requestContext, CancellationToken cancellationToken)
            => new("lowkey-vault-test-token", DateTimeOffset.UtcNow.AddHours(1));

        public override ValueTask<AccessToken> GetTokenAsync(TokenRequestContext requestContext, CancellationToken cancellationToken)
            => ValueTask.FromResult(GetToken(requestContext, cancellationToken));
    }
}

[Trait("Category", "Integration")]
public sealed class AzureTests(LowkeyVaultFixture lowkey) : IClassFixture<LowkeyVaultFixture>, IDisposable
{
    private readonly TestFolder _folder = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _folder.Dispose();

    [Fact]
    public async Task TheVaultKeyIsWrappedWithAKeyVaultKeyAndTheExactKeyVersionIsKept()
    {
        var key = (await lowkey.Keys().CreateRsaKeyAsync(Key("laganor-" + Guid.NewGuid().ToString("N")[..8]), Ct)).Value;
        var unversioned = new Uri(lowkey.VaultUri, "/keys/" + key.Name);
        var options = Options.Create(new AzureKeyVaultOptions { KeyId = unversioned.AbsoluteUri });

        using (var protector = Protector(options))
        {
            var store = Store(protector);
            store.Initialize();
            store.SetString("db-password-crm", "Wrapped-By-Key-Vault");
        }

        await lowkey.Keys().RotateKeyAsync(key.Name, Ct);

        using var reopened = Protector(options);
        var again = Store(reopened);
        Assert.Equal("Wrapped-By-Key-Vault", again.GetString("db-password-crm"));

        again.RotateKey();
        Assert.Equal("Wrapped-By-Key-Vault", again.GetString("db-password-crm"));

        var bytes = await File.ReadAllBytesAsync(reopened.BlobPath, Ct);
        bytes[^5] ^= 0x33;
        await File.WriteAllBytesAsync(reopened.BlobPath, bytes, Ct);
        var error = Assert.Throws<SecretVaultException>(() => reopened.LoadKey(VaultKeySlot.Current));
        Assert.Contains(error.Code, new[] { SecretVaultErrors.KeyUnwrapFailed, SecretVaultErrors.KeyUnavailable });
    }

    [Fact]
    public async Task KeyVaultSecretsAreReadByNameOrVersionAndDisabledOrMissingOnesAreReported()
    {
        var admin = lowkey.Secrets();
        var name = "crm-" + Guid.NewGuid().ToString("N")[..8];
        var first = (await admin.SetSecretAsync(name, "Azure-Value-1", Ct)).Value;
        var second = (await admin.SetSecretAsync(name, "Azure-Value-2", Ct)).Value;
        var provider = new AzureKeyVaultSecretsProvider((vault, credential) => new SecretClient(vault, credential, LowkeyVaultFixture.SecretOptions()))
        {
            CredentialOverride = (_, _) => lowkey.Credential,
        };
        var source = new SecretSource
        {
            Id = "azure",
            Name = "azure",
            Kind = AzureKeyVaultSecretsProvider.ProviderKind,
            Settings = new JsonObject { [AzureKeyVaultSecretsProvider.VaultUrlSetting] = lowkey.VaultUri.AbsoluteUri },
        };
        Assert.Empty(new SecretSourceProviderRegistry([provider]).Validate(source));
        var credentials = new GivenCredentials([]);

        var latest = await provider.FetchAsync(source, name, credentials, Ct);
        Assert.Equal("Azure-Value-2", Text.Of(latest));
        Assert.Equal(second.Properties.Version, latest.Version);
        Assert.Equal("Azure-Value-1", Text.Of(await provider.FetchAsync(source, name + "/" + first.Properties.Version, credentials, Ct)));

        var missing = await Assert.ThrowsAsync<SecretSourceException>(() => provider.FetchAsync(source, "none-" + name, credentials, Ct));
        Assert.Equal(SecretSourceErrors.NotFound, missing.Code);

        second.Properties.Enabled = false;
        await admin.UpdateSecretPropertiesAsync(second.Properties, Ct);
        var disabled = await Assert.ThrowsAsync<SecretSourceException>(() => provider.FetchAsync(source, name + "/" + second.Properties.Version, credentials, Ct));
        Assert.True(disabled.IsAuthoritative);

        Assert.NotNull(provider.ValidatePath("bad name"));
        Assert.NotNull(provider.ValidatePath("a/b/c"));
        Assert.Contains(provider.Validate(new SecretSource
        {
            Id = "plain",
            Name = "plain",
            Kind = AzureKeyVaultSecretsProvider.ProviderKind,
            Settings = new JsonObject { [AzureKeyVaultSecretsProvider.VaultUrlSetting] = Containers.Http("corp.vault.azure.net", 80) },
        }), d => d.Code == SecretSourceErrors.InsecureAddress);
    }

    private static CreateRsaKeyOptions Key(string name)
    {
        var options = new CreateRsaKeyOptions(name) { KeySize = 2048 };
        options.KeyOperations.Add(KeyOperation.WrapKey);
        options.KeyOperations.Add(KeyOperation.UnwrapKey);
        options.KeyOperations.Add(KeyOperation.Encrypt);
        options.KeyOperations.Add(KeyOperation.Decrypt);
        return options;
    }

    private AzureKeyVaultVaultKeyProtector Protector(IOptions<AzureKeyVaultOptions> options)
        => new(_folder.Paths, new OpenHardening(), TimeProvider.System, VaultOptions.WithCache(0), options, lowkey.Credential, LowkeyVaultFixture.CryptoOptions, LowkeyVaultFixture.KeyOptions);

    private VaultSecretStore Store(IVaultKeyProtector protector)
        => new(_folder.Paths.VaultPath, protector, new OpenHardening(), TimeProvider.System, TimeSpan.FromSeconds(10));
}
