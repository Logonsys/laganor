using System.Text.Json.Nodes;
using Laganor.Core.Secrets;
using Laganor.Core.Secrets.External;
using Laganor.Secrets.Google;
using Microsoft.Extensions.Options;
using Xunit;

namespace Laganor.Secrets.Tests;

[Trait("Category", "Integration")]
public sealed class GoogleTests : IDisposable
{
    public const string KeyVariable = "LAGANOR_TEST_GCP_KMS_KEY";
    public const string ProjectVariable = "LAGANOR_TEST_GCP_PROJECT";
    public const string SecretVariable = "LAGANOR_TEST_GCP_SECRET";

    private readonly TestFolder _folder = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _folder.Dispose();

    [Fact]
    public void TheVaultKeyIsWrappedWithCloudKms()
    {
        var key = Environment.GetEnvironmentVariable(KeyVariable);
        if (string.IsNullOrWhiteSpace(key))
        {
            Assert.Skip($"Set {KeyVariable} to a Cloud KMS key name and sign in with application default credentials to run this test against Google Cloud.");
        }

        var options = Options.Create(new GcpKmsOptions { KeyName = key });
        using (var protector = new GcpKmsVaultKeyProtector(_folder.Paths, new OpenHardening(), TimeProvider.System, VaultOptions.WithCache(0), options))
        {
            var store = new VaultSecretStore(_folder.Paths.VaultPath, protector, new OpenHardening(), TimeProvider.System, TimeSpan.FromSeconds(10));
            store.Initialize();
            store.SetString("db-password-crm", "Wrapped-By-Cloud-Kms");
        }

        using var reopened = new GcpKmsVaultKeyProtector(_folder.Paths, new OpenHardening(), TimeProvider.System, VaultOptions.WithCache(0), options);
        var again = new VaultSecretStore(_folder.Paths.VaultPath, reopened, new OpenHardening(), TimeProvider.System, TimeSpan.FromSeconds(10));
        Assert.Equal("Wrapped-By-Cloud-Kms", again.GetString("db-password-crm"));
        again.RotateKey();
        Assert.Equal("Wrapped-By-Cloud-Kms", again.GetString("db-password-crm"));
    }

    [Fact]
    public async Task SecretManagerSecretsAreReadAndAMissingOneIsReported()
    {
        var project = Environment.GetEnvironmentVariable(ProjectVariable);
        var secret = Environment.GetEnvironmentVariable(SecretVariable);
        if (string.IsNullOrWhiteSpace(project) || string.IsNullOrWhiteSpace(secret))
        {
            Assert.Skip($"Set {ProjectVariable} and {SecretVariable} (an existing secret with an enabled version) and sign in with application default credentials to run this test against Google Cloud.");
        }

        var provider = new GoogleSecretManagerProvider();
        var source = new SecretSource
        {
            Id = "google",
            Name = "google",
            Kind = GoogleSecretManagerProvider.ProviderKind,
            Settings = new JsonObject { [GoogleSecretManagerProvider.ProjectSetting] = project },
        };
        var credentials = new GivenCredentials([]);

        var fetched = await provider.FetchAsync(source, secret, credentials, Ct);
        Assert.NotEmpty(fetched.Value);
        Assert.False(string.IsNullOrEmpty(fetched.Version));

        var missing = await Assert.ThrowsAsync<SecretSourceException>(() => provider.FetchAsync(source, "laganor-missing-" + Guid.NewGuid().ToString("N")[..8], credentials, Ct));
        Assert.True(missing.Code is SecretSourceErrors.NotFound or SecretSourceErrors.Denied, missing.Code);
    }
}

public sealed class GoogleValidationTests
{
    [Fact]
    public void PathsAndProjectsAreValidatedWithoutAnAccount()
    {
        var provider = new GoogleSecretManagerProvider();

        Assert.Null(provider.ValidatePath("crm-password"));
        Assert.Null(provider.ValidatePath("crm-password/3"));
        Assert.NotNull(provider.ValidatePath("crm password"));
        Assert.NotNull(provider.ValidatePath("a/b/c"));
        Assert.NotEmpty(provider.Validate(new SecretSource { Id = "g", Name = "g", Kind = GoogleSecretManagerProvider.ProviderKind, Settings = new JsonObject { [GoogleSecretManagerProvider.ProjectSetting] = "Not A Project" } }));
    }
}
