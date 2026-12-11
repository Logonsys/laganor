using System.Text;
using System.Text.Json.Nodes;
using Laganor.Core.Platform;
using Laganor.Core.Secrets;
using Laganor.Core.Secrets.External;
using Laganor.Secrets.HashiCorp;
using Microsoft.Extensions.Options;
using Xunit;

namespace Laganor.Secrets.Tests;

[Trait("Category", "Integration")]
public sealed class OpenBaoTests(OpenBaoFixture server) : HashiCorpContract(server), IClassFixture<OpenBaoFixture>;

[Trait("Category", "Integration")]
public sealed class HashiCorpVaultTests(HashiCorpVaultFixture server) : HashiCorpContract(server), IClassFixture<HashiCorpVaultFixture>;

public abstract class HashiCorpContract(VaultServerFixture server) : IDisposable
{
    private readonly TestFolder _folder = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose()
    {
        _folder.Dispose();
        GC.SuppressFinalize(this);
    }

    [Fact]
    public async Task TheVaultKeyIsWrappedWithTransitAndTheVaultOpensAgainWithATokenFile()
    {
        var token = await server.ReaderTokenAsync();
        var tokenFile = Path.Combine(_folder.Path, "vault-token");
        await File.WriteAllTextAsync(tokenFile, token + "\n", Ct);
        var options = new HashiCorpTransitOptions { Address = server.Address, KeyName = "laganor", TokenFile = tokenFile };

        using (var protector = Protector(options))
        {
            var store = Store(protector);
            store.Initialize();
            store.SetString("db-password-crm", "Wrapped-By-Transit");
            Assert.Contains("vault:v1:", Encoding.ASCII.GetString(File.ReadAllBytes(protector.BlobPath)), StringComparison.Ordinal);
        }

        using var reopened = Protector(options);
        Assert.Equal("Wrapped-By-Transit", Store(reopened).GetString("db-password-crm"));
        Assert.Equal("transit/laganor", reopened.RecordedKeyReference(VaultKeySlot.Current));
    }

    [Fact]
    public async Task AppRoleCredentialsWrapTheVaultKeyAndARevokedTokenClosesTheVault()
    {
        var secretIdFile = Path.Combine(_folder.Path, "secret-id");
        await File.WriteAllTextAsync(secretIdFile, await server.SecretIdAsync(), Ct);
        using (var protector = Protector(new HashiCorpTransitOptions { Address = server.Address, KeyName = "laganor", RoleId = server.RoleId, SecretIdFile = secretIdFile }))
        {
            var store = Store(protector);
            store.Initialize();
            store.SetString("db-password-crm", "Wrapped-With-AppRole");
            Assert.Equal("Wrapped-With-AppRole", store.GetString("db-password-crm"));
        }

        var token = await server.ReaderTokenAsync();
        var tokenFile = Path.Combine(_folder.Path, "vault-token");
        await File.WriteAllTextAsync(tokenFile, token, Ct);
        using var tokenProtector = Protector(new HashiCorpTransitOptions { Address = server.Address, KeyName = "laganor", TokenFile = tokenFile });
        var reopened = Store(tokenProtector);
        Assert.Equal("Wrapped-With-AppRole", reopened.GetString("db-password-crm"));

        await server.RevokeAsync(token);

        var error = Assert.Throws<SecretVaultException>(() => reopened.GetString("db-password-crm"));
        Assert.Equal(SecretVaultErrors.KeyUnavailable, error.Code);
        Assert.DoesNotContain(token, error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task KeyValueSecretsAreReadByFieldWithTheirVersionAndAMissingOrForbiddenPathIsReported()
    {
        var path = "app/" + Guid.NewGuid().ToString("N")[..8];
        await server.WriteKv2Async(path, new JsonObject { ["password"] = "First-Value" });
        await server.WriteKv2Async(path, new JsonObject { ["password"] = "Second-Value", ["user"] = "backup" });
        await server.WriteKv2Async("other/" + path, new JsonObject { ["password"] = "Not-For-You" });
        var token = await server.ReaderTokenAsync();
        using var provider = new HashiCorpKvProvider(TimeProvider.System);
        var source = Source(new JsonObject { [HashiCorpKvProvider.AddressSetting] = server.Address });
        var credentials = new GivenCredentials(new() { [HashiCorpKvProvider.TokenSecret] = token });

        var fetched = await provider.FetchAsync(source, path, credentials, Ct);
        Assert.Equal("2", fetched.Version);
        Assert.Equal("Second-Value", Encoding.UTF8.GetString(ExternalSecretResolver.SelectField(fetched.Value, "password")));

        var missing = await Assert.ThrowsAsync<SecretSourceException>(() => provider.FetchAsync(source, "app/none-" + path, credentials, Ct));
        Assert.Equal(SecretSourceErrors.NotFound, missing.Code);
        var forbidden = await Assert.ThrowsAsync<SecretSourceException>(() => provider.FetchAsync(source, "other/" + path, credentials, Ct));
        Assert.Equal(SecretSourceErrors.Denied, forbidden.Code);

        await server.DestroyLatestAsync(path);
        var deleted = await Assert.ThrowsAsync<SecretSourceException>(() => provider.FetchAsync(source, path, credentials, Ct));
        Assert.Equal(SecretSourceErrors.NotFound, deleted.Code);

        await server.RevokeAsync(token);
        var revoked = await Assert.ThrowsAsync<SecretSourceException>(() => provider.FetchAsync(source, "app/x", credentials, Ct));
        Assert.Equal(SecretSourceErrors.Denied, revoked.Code);
        Assert.True(revoked.IsAuthoritative);
    }

    [Fact]
    public async Task AVersionOneMountAndAppRoleSignInWorkAndNothingLeaksIntoErrors()
    {
        var path = "app/" + Guid.NewGuid().ToString("N")[..8];
        await server.WriteKv1Async(path, new JsonObject { ["password"] = "Kv1-Value" });
        using var provider = new HashiCorpKvProvider(TimeProvider.System);
        var kv1 = Source(new JsonObject
        {
            [HashiCorpKvProvider.AddressSetting] = server.Address,
            [HashiCorpKvProvider.MountSetting] = "kv1",
            [HashiCorpKvProvider.KvVersionSetting] = HashiCorpKvProvider.KvVersion1,
        });
        var root = new GivenCredentials(new() { [HashiCorpKvProvider.TokenSecret] = VaultServerFixture.RootToken });
        var fetched = await provider.FetchAsync(kv1, path, root, Ct);
        Assert.Null(fetched.Version);
        Assert.Equal("Kv1-Value", Encoding.UTF8.GetString(ExternalSecretResolver.SelectField(fetched.Value, "password")));

        await server.WriteKv2Async(path, new JsonObject { ["password"] = "AppRole-Value" });
        var approle = Source(new JsonObject
        {
            [HashiCorpKvProvider.AddressSetting] = server.Address,
            [HashiCorpKvProvider.AuthSetting] = HashiCorpKvProvider.AppRoleAuth,
            [HashiCorpKvProvider.RoleIdSetting] = server.RoleId,
        }, id: "approle");
        var secretId = await server.SecretIdAsync();
        var read = await provider.FetchAsync(approle, path, new GivenCredentials(new() { [HashiCorpKvProvider.SecretIdSecret] = secretId }), Ct);
        Assert.Equal("AppRole-Value", Encoding.UTF8.GetString(ExternalSecretResolver.SelectField(read.Value, "password")));

        var wrong = await Assert.ThrowsAsync<SecretSourceException>(() =>
            provider.FetchAsync(Source(approle.Settings, id: "approle-wrong"), path, new GivenCredentials(new() { [HashiCorpKvProvider.SecretIdSecret] = "not-the-secret-id" }), Ct));
        Assert.Equal(SecretSourceErrors.Denied, wrong.Code);
        Assert.DoesNotContain("not-the-secret-id", wrong.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task AnUnreachableAddressIsTransientAndAPlainAddressElsewhereIsRefused()
    {
        using var provider = new HashiCorpKvProvider(TimeProvider.System);
        var credentials = new GivenCredentials(new() { [HashiCorpKvProvider.TokenSecret] = VaultServerFixture.RootToken });
        var closed = Source(new JsonObject { [HashiCorpKvProvider.AddressSetting] = Containers.Http("127.0.0.1", 1) });
        var unreachable = await Assert.ThrowsAsync<SecretSourceException>(() => provider.FetchAsync(closed, "app/x", credentials, Ct));
        Assert.Equal(SecretSourceErrors.Unreachable, unreachable.Code);
        Assert.False(unreachable.IsAuthoritative);

        var plain = Source(new JsonObject { [HashiCorpKvProvider.AddressSetting] = Containers.Http("vault.example", 8200) });
        Assert.Contains(provider.Validate(plain), d => d.Code == SecretSourceErrors.InsecureAddress);
        var refused = await Assert.ThrowsAsync<SecretSourceException>(() => provider.FetchAsync(plain, "app/x", credentials, Ct));
        Assert.Equal(SecretSourceErrors.InsecureAddress, refused.Code);
    }

    private static SecretSource Source(JsonObject settings, string id = "corp-vault") => new()
    {
        Id = id,
        Name = id,
        Kind = HashiCorpKvProvider.ProviderKind,
        Settings = (JsonObject)settings.DeepClone(),
    };

    private HashiCorpTransitVaultKeyProtector Protector(HashiCorpTransitOptions options)
        => new(_folder.Paths, new OpenHardening(), TimeProvider.System, new NoVariables(), VaultOptions.WithCache(0), Options.Create(options));

    private VaultSecretStore Store(IVaultKeyProtector protector)
        => new(_folder.Paths.VaultPath, protector, new OpenHardening(), TimeProvider.System, TimeSpan.FromSeconds(10));

    private sealed class NoVariables : IEnvironmentVariables
    {
        public string? GetVariable(string name) => null;
    }
}
