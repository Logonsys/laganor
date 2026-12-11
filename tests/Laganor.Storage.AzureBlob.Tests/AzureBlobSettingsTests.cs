using System.Text.Json.Nodes;
using Azure.Identity;
using Laganor.Core.Secrets;
using Laganor.Core.Storage;
using Xunit;

namespace Laganor.Storage.AzureBlob.Tests;

public sealed class AzureBlobSettingsTests
{
    private static readonly AzureBlobStorageProvider _provider = new(TimeProvider.System);

    [Fact]
    public void MinimalSharedKeySettingsAreValidAndUseThePublicCloudEndpoint()
    {
        var settings = AzureBlobSettings.Parse(Mock.Settings(), out var diagnostics);

        Assert.Empty(diagnostics);
        Assert.NotNull(settings);
        Assert.Equal(new Uri(Urls.Https("laganortest.blob.core.windows.net/")), settings.ServiceUri);
        Assert.Equal(AzureBlobAuthentication.SharedKey, settings.Authentication);
        Assert.Equal("", settings.Prefix);
        Assert.Null(settings.AccessTier);
        Assert.Equal(AzureBlobImmutability.None, settings.Immutability);
    }

    [Fact]
    public void DefaultsGiveAThirtyTwoMebibyteMemoryBound()
    {
        var settings = AzureBlobSettings.Parse(Mock.Settings(), out _)!;

        Assert.Equal(8 * 1024 * 1024, settings.BlockSizeBytes);
        Assert.Equal(4, settings.UploadConcurrency);
        Assert.Equal(TimeSpan.FromMinutes(5), settings.RequestTimeout);
        Assert.Equal(32L * 1024 * 1024, settings.MemoryBoundBytes);
    }

    [Theory]
    [InlineData("core.chinacloudapi.cn", "laganortest.blob.core.chinacloudapi.cn/")]
    [InlineData("core.usgovcloudapi.net", "laganortest.blob.core.usgovcloudapi.net/")]
    public void SovereignCloudsUseTheirEndpointSuffixAndAuthorityHost(string suffix, string host)
    {
        var expected = Urls.Https(host);
        var settings = AzureBlobSettings.Parse(
            Mock.Settings("managed-identity", s => s[AzureBlobSettings.EndpointSuffixSetting] = suffix), out var diagnostics);

        Assert.Empty(diagnostics);
        Assert.Equal(new Uri(expected), settings!.ServiceUri);
        Assert.Equal(
            suffix.EndsWith(".cn", StringComparison.Ordinal) ? AzureAuthorityHosts.AzureChina : AzureAuthorityHosts.AzureGovernment,
            AzureBlobClients.AuthorityHostFor(settings));
    }

    [Fact]
    public void AnExplicitAuthorityHostWins()
    {
        var settings = AzureBlobSettings.Parse(
            Mock.Settings("client-secret", s =>
            {
                s[AzureBlobSettings.TenantIdSetting] = "contoso.onmicrosoft.com";
                s[AzureBlobSettings.ClientIdSetting] = "6b0a2d1e-5f4c-4e3b-9a8d-7c6b5a4f3e2d";
                s[AzureBlobSettings.AuthorityHostSetting] = Urls.Https("login.example.test/");
            }),
            out var diagnostics);

        Assert.Empty(diagnostics);
        Assert.Equal(new Uri(Urls.Https("login.example.test/")), AzureBlobClients.AuthorityHostFor(settings!));
    }

    [Fact]
    public void ACustomDomainServiceUrlNeedsNoAccountNameExceptForSharedKey()
    {
        var sas = AzureBlobSettings.Parse(
            Mock.Settings("sas", s =>
            {
                s.Remove(AzureBlobSettings.AccountNameSetting);
                s[AzureBlobSettings.ServiceUrlSetting] = Urls.Https("backups.example.test/");
            }),
            out var sasDiagnostics);
        AzureBlobSettings.Parse(
            Mock.Settings("shared-key", s =>
            {
                s.Remove(AzureBlobSettings.AccountNameSetting);
                s[AzureBlobSettings.ServiceUrlSetting] = Urls.Https("backups.example.test/");
            }),
            out var sharedKeyDiagnostics);

        Assert.Empty(sasDiagnostics);
        Assert.Equal(new Uri(Urls.Https("backups.example.test/")), sas!.ServiceUri);
        Assert.Equal(new StorageDiagnostic(AzureBlobCodes.AccountRequired, "settings.accountName"), Assert.Single(sharedKeyDiagnostics));
    }

    [Fact]
    public void PlainHttpIsOnlyAcceptedWhenAllowedExplicitly()
    {
        var url = Urls.Http("127.0.0.1:10000/devstoreaccount1");

        var refused = Validate(Mock.Settings(change: s => s[AzureBlobSettings.ServiceUrlSetting] = url));
        var allowed = Validate(Mock.Settings(change: s =>
        {
            s[AzureBlobSettings.ServiceUrlSetting] = url;
            s[AzureBlobSettings.AllowInsecureHttpSetting] = true;
        }));

        Assert.Equal(new StorageDiagnostic(AzureBlobCodes.InsecureEndpoint, "settings.serviceUrl"), Assert.Single(refused));
        Assert.Empty(allowed);
    }

    [Theory]
    [InlineData("laganortest.blob.core.windows.net/?sv=2025-11-05&sig=abc")]
    [InlineData("user:pass@laganortest.blob.core.windows.net/")]
    public void AServiceUrlCarryingCredentialsIsRefused(string rest)
    {
        var url = Urls.Https(rest);
        var diagnostics = Validate(Mock.Settings(change: s => s[AzureBlobSettings.ServiceUrlSetting] = url));

        Assert.Contains(new StorageDiagnostic(AzureBlobCodes.ServiceUrlHasCredentials, "settings.serviceUrl"), diagnostics);
    }

    [Theory]
    [InlineData("ftp", "example.test/")]
    [InlineData("", "not a url")]
    [InlineData("https", "example.test/#fragment")]
    public void AnInvalidServiceUrlIsRefused(string scheme, string rest)
    {
        var url = scheme.Length == 0 ? rest : scheme + Uri.SchemeDelimiter + rest;
        var diagnostics = Validate(Mock.Settings(change: s => s[AzureBlobSettings.ServiceUrlSetting] = url));

        Assert.Contains(new StorageDiagnostic(AzureBlobCodes.ServiceUrlInvalid, "settings.serviceUrl"), diagnostics);
    }

    [Fact]
    public void AConnectionStringIsNeverAcceptedAsASetting()
    {
        var settings = Mock.Settings(change: s => s["connectionString"] = "DefaultEndpointsProtocol=https;AccountName=x;AccountKey=eA==");
        var target = new StorageTarget { Id = "azure", Name = "Azure", Kind = AzureBlobStorageProvider.ProviderKind, Settings = settings };
        var registry = new StorageProviderRegistry([_provider], new NoSecrets());

        Assert.Contains(new StorageDiagnostic(AzureBlobCodes.ConnectionStringNotAllowed, "settings.connectionString"), _provider.Validate(target));
        Assert.Contains(new StorageDiagnostic(StorageErrorCodes.SecretValueNotAllowed, "settings.connectionString"), registry.Validate(target));
    }

    [Theory]
    [InlineData("accountKey")]
    [InlineData("sasToken")]
    [InlineData("clientSecret")]
    public void SecretsCannotBeStoredAsSettings(string name)
    {
        var target = new StorageTarget
        {
            Id = "azure",
            Name = "Azure",
            Kind = AzureBlobStorageProvider.ProviderKind,
            Settings = Mock.Settings(change: s => s[name] = "value"),
        };
        var registry = new StorageProviderRegistry([_provider], new NoSecrets());

        var diagnostics = registry.Validate(target);

        Assert.Contains(new StorageDiagnostic(StorageErrorCodes.SecretValueNotAllowed, $"settings.{name}"), diagnostics);
        Assert.Contains(new StorageDiagnostic(AzureBlobCodes.UnknownSetting, $"settings.{name}"), diagnostics);
    }

    [Fact]
    public void TheProviderDeclaresItsKindSecretsAndCapabilities()
    {
        var registry = new StorageProviderRegistry([_provider], new NoSecrets());

        Assert.Same(_provider, registry.Resolve("azure-blob"));
        Assert.Equal(["account-key", "sas-token", "client-secret"], _provider.SecretNames);
        Assert.True(_provider.Capabilities.AtomicPublish);
        Assert.True(_provider.Capabilities.SupportsImmutability);
        Assert.True(_provider.Capabilities.SupportsRangedReads);
        Assert.True(_provider.Capabilities.StronglyConsistentListing);
        Assert.False(_provider.Capabilities.ReportsChecksum);
        Assert.Null(_provider.Capabilities.ChecksumAlgorithm);
        Assert.Equal(50_000L * 1024 * 1024 * 1024, _provider.Capabilities.MaxObjectSizeBytes);
    }

    [Fact]
    public void RequiredSettingsAreReportedWithTheirFields()
    {
        var diagnostics = Validate([]);

        Assert.Contains(new StorageDiagnostic(AzureBlobCodes.AccountRequired, "settings.accountName"), diagnostics);
        Assert.Contains(new StorageDiagnostic(AzureBlobCodes.ContainerRequired, "settings.container"), diagnostics);
        Assert.Contains(new StorageDiagnostic(AzureBlobCodes.AuthenticationRequired, "settings.authentication"), diagnostics);
    }

    [Fact]
    public void UnknownSettingsAreRefused()
    {
        var diagnostics = Validate(Mock.Settings(change: s => s["region"] = "westeurope"));

        Assert.Equal(new StorageDiagnostic(AzureBlobCodes.UnknownSetting, "settings.region"), Assert.Single(diagnostics));
    }

    [Fact]
    public void AValueOfTheWrongTypeIsRefused()
    {
        var diagnostics = Validate(Mock.Settings(change: s => s[AzureBlobSettings.ContainerSetting] = 42));

        Assert.Equal(new StorageDiagnostic(AzureBlobCodes.SettingInvalid, "settings.container"), Assert.Single(diagnostics));
    }

    [Theory]
    [InlineData("ab")]
    [InlineData("Backups")]
    [InlineData("-backups")]
    [InlineData("backups-")]
    [InlineData("back--ups")]
    [InlineData("back_ups")]
    public void InvalidContainerNamesAreRefused(string container)
    {
        var diagnostics = Validate(Mock.Settings(change: s => s[AzureBlobSettings.ContainerSetting] = container));

        Assert.Equal(new StorageDiagnostic(AzureBlobCodes.ContainerInvalid, "settings.container"), Assert.Single(diagnostics));
    }

    [Theory]
    [InlineData("$root")]
    [InlineData("abc")]
    [InlineData("laganor-backups-2026")]
    public void ValidContainerNamesAreAccepted(string container)
        => Assert.Empty(Validate(Mock.Settings(change: s => s[AzureBlobSettings.ContainerSetting] = container)));

    [Theory]
    [InlineData("AB")]
    [InlineData("ab")]
    [InlineData("toolongaccountnamexxxxxxx")]
    [InlineData("under_score")]
    public void InvalidAccountNamesAreRefused(string account)
    {
        var diagnostics = Validate(Mock.Settings(change: s => s[AzureBlobSettings.AccountNameSetting] = account));

        Assert.Equal(new StorageDiagnostic(AzureBlobCodes.AccountInvalid, "settings.accountName"), Assert.Single(diagnostics));
    }

    [Theory]
    [InlineData("site-a", "site-a")]
    [InlineData("site-a/", "site-a")]
    [InlineData("tenants/erp", "tenants/erp")]
    public void ThePrefixIsNormalized(string prefix, string expected)
    {
        var settings = AzureBlobSettings.Parse(Mock.Settings(change: s => s[AzureBlobSettings.PrefixSetting] = prefix), out var diagnostics);

        Assert.Empty(diagnostics);
        Assert.Equal(expected, settings!.Prefix);
    }

    [Theory]
    [InlineData("/absolute")]
    [InlineData("a/../b")]
    [InlineData("a/" + "/b")]
    [InlineData("dot./b")]
    [InlineData("/")]
    public void InvalidPrefixesAreRefused(string prefix)
    {
        var diagnostics = Validate(Mock.Settings(change: s => s[AzureBlobSettings.PrefixSetting] = prefix));

        Assert.Equal(new StorageDiagnostic(AzureBlobCodes.PrefixInvalid, "settings.prefix"), Assert.Single(diagnostics));
    }

    [Fact]
    public void AnUnknownAuthenticationMethodIsRefused()
    {
        var diagnostics = Validate(Mock.Settings("connection-string"));

        Assert.Equal(new StorageDiagnostic(AzureBlobCodes.AuthenticationInvalid, "settings.authentication"), Assert.Single(diagnostics));
    }

    [Theory]
    [InlineData("workload-identity")]
    [InlineData("client-secret")]
    public void EntraApplicationSignInNeedsTenantAndClient(string authentication)
    {
        var diagnostics = Validate(Mock.Settings(authentication));

        Assert.Contains(new StorageDiagnostic(AzureBlobCodes.TenantRequired, "settings.tenantId"), diagnostics);
        Assert.Contains(new StorageDiagnostic(AzureBlobCodes.ClientIdRequired, "settings.clientId"), diagnostics);
    }

    [Fact]
    public void ManagedIdentityAcceptsAnOptionalUserAssignedClientId()
    {
        Assert.Empty(Validate(Mock.Settings("managed-identity")));
        Assert.Empty(Validate(Mock.Settings("managed-identity", s => s[AzureBlobSettings.ClientIdSetting] = "6b0a2d1e-5f4c-4e3b-9a8d-7c6b5a4f3e2d")));
    }

    [Theory]
    [InlineData(AzureBlobSettings.TenantIdSetting, "not a tenant", AzureBlobCodes.TenantInvalid)]
    [InlineData(AzureBlobSettings.ClientIdSetting, "not-a-guid", AzureBlobCodes.ClientIdInvalid)]
    public void InvalidEntraIdentifiersAreRefused(string setting, string value, string code)
    {
        var diagnostics = Validate(Mock.Settings("client-secret", s =>
        {
            s[AzureBlobSettings.TenantIdSetting] = "72f988bf-86f1-41af-91ab-2d7cd011db47";
            s[AzureBlobSettings.ClientIdSetting] = "6b0a2d1e-5f4c-4e3b-9a8d-7c6b5a4f3e2d";
            s[setting] = value;
        }));

        Assert.Equal(new StorageDiagnostic(code, $"settings.{setting}"), Assert.Single(diagnostics));
    }

    [Fact]
    public void EntraIdentifiersDoNotApplyToKeyBasedMethods()
    {
        var diagnostics = Validate(Mock.Settings("sas", s => s[AzureBlobSettings.TenantIdSetting] = "72f988bf-86f1-41af-91ab-2d7cd011db47"));

        Assert.Equal(new StorageDiagnostic(AzureBlobCodes.ClientIdNotApplicable, "settings.tenantId"), Assert.Single(diagnostics));
    }

    [Theory]
    [InlineData("hot", AzureBlobAccessTier.Hot)]
    [InlineData("cool", AzureBlobAccessTier.Cool)]
    [InlineData("cold", AzureBlobAccessTier.Cold)]
    [InlineData("archive", AzureBlobAccessTier.Archive)]
    public void AccessTiersAreRead(string value, AzureBlobAccessTier expected)
    {
        var settings = AzureBlobSettings.Parse(Mock.Settings(change: s => s[AzureBlobSettings.AccessTierSetting] = value), out _);

        Assert.Equal(expected, settings!.AccessTier);
        Assert.Equal(value, AzureBlobSettings.AccessTierName(expected));
    }

    [Theory]
    [InlineData(AzureBlobSettings.AccessTierSetting, "premium", AzureBlobCodes.AccessTierInvalid)]
    [InlineData(AzureBlobSettings.BlockSizeBytesSetting, 1024, AzureBlobCodes.BlockSizeInvalid)]
    [InlineData(AzureBlobSettings.BlockSizeBytesSetting, 268435457L, AzureBlobCodes.BlockSizeInvalid)]
    [InlineData(AzureBlobSettings.BlockSizeBytesSetting, 1.5, AzureBlobCodes.BlockSizeInvalid)]
    [InlineData(AzureBlobSettings.UploadConcurrencySetting, 0, AzureBlobCodes.UploadConcurrencyInvalid)]
    [InlineData(AzureBlobSettings.UploadConcurrencySetting, 33, AzureBlobCodes.UploadConcurrencyInvalid)]
    [InlineData(AzureBlobSettings.RequestTimeoutSecondsSetting, 4, AzureBlobCodes.RequestTimeoutInvalid)]
    [InlineData(AzureBlobSettings.RequestTimeoutSecondsSetting, 3601, AzureBlobCodes.RequestTimeoutInvalid)]
    [InlineData(AzureBlobSettings.ImmutabilitySetting, "forever", AzureBlobCodes.ImmutabilityInvalid)]
    [InlineData(AzureBlobSettings.ImmutabilityDaysSetting, 7, AzureBlobCodes.ImmutabilityDaysInvalid)]
    [InlineData(AzureBlobSettings.EncryptionScopeSetting, "my-scope", AzureBlobCodes.EncryptionScopeInvalid)]
    [InlineData(AzureBlobSettings.EndpointSuffixSetting, "-bad-", AzureBlobCodes.EndpointSuffixInvalid)]
    [InlineData(AzureBlobSettings.AuthorityHostSetting, "http:login.example.test", AzureBlobCodes.AuthorityHostInvalid)]
    [InlineData(AzureBlobSettings.AllowInsecureHttpSetting, "yes", AzureBlobCodes.SettingInvalid)]
    public void OutOfRangeValuesAreRefused(string setting, object value, string code)
    {
        var diagnostics = Validate(Mock.Settings(change: s => s[setting] = JsonValue.Create(value)));

        Assert.Equal(new StorageDiagnostic(code, $"settings.{setting}"), Assert.Single(diagnostics));
    }

    [Fact]
    public void TuningValuesAreRead()
    {
        var settings = AzureBlobSettings.Parse(
            Mock.Settings(change: s =>
            {
                s[AzureBlobSettings.BlockSizeBytesSetting] = 16 * 1024 * 1024;
                s[AzureBlobSettings.UploadConcurrencySetting] = 8;
                s[AzureBlobSettings.RequestTimeoutSecondsSetting] = 60;
                s[AzureBlobSettings.EncryptionScopeSetting] = "laganorscope";
            }),
            out var diagnostics);

        Assert.Empty(diagnostics);
        Assert.Equal(16 * 1024 * 1024, settings!.BlockSizeBytes);
        Assert.Equal(8, settings.UploadConcurrency);
        Assert.Equal(TimeSpan.FromMinutes(1), settings.RequestTimeout);
        Assert.Equal("laganorscope", settings.EncryptionScope);
        Assert.Equal(128L * 1024 * 1024, settings.MemoryBoundBytes);
    }

    [Theory]
    [InlineData("unlocked", AzureBlobImmutability.Unlocked)]
    [InlineData("locked", AzureBlobImmutability.Locked)]
    public void ImmutabilityNeedsADuration(string mode, AzureBlobImmutability expected)
    {
        var missing = Validate(Mock.Settings(change: s => s[AzureBlobSettings.ImmutabilitySetting] = mode));
        var settings = AzureBlobSettings.Parse(
            Mock.Settings(change: s =>
            {
                s[AzureBlobSettings.ImmutabilitySetting] = mode;
                s[AzureBlobSettings.ImmutabilityDaysSetting] = 30;
            }),
            out var diagnostics);

        Assert.Equal(new StorageDiagnostic(AzureBlobCodes.ImmutabilityDaysRequired, "settings.immutabilityDays"), Assert.Single(missing));
        Assert.Empty(diagnostics);
        Assert.Equal(expected, settings!.Immutability);
        Assert.Equal(30, settings.ImmutabilityDays);
        Assert.Equal(mode, AzureBlobSettings.ImmutabilityName(expected));
    }

    [Fact]
    public void CreatingAStorageWithoutItsSecretFailsWithoutNamingAValue()
    {
        var target = new StorageTarget { Id = "azure", Name = "Azure", Kind = AzureBlobStorageProvider.ProviderKind, Settings = Mock.Settings() };

        var ex = Assert.Throws<StorageException>(() => _provider.Create(target, new TestSecrets()));

        Assert.Equal(StorageErrorKind.Authentication, ex.Kind);
        Assert.Equal(StorageErrorCodes.SecretMissing, ex.Code);
        Assert.Contains("account-key", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AMalformedAccountKeyIsRefusedWithoutEchoingIt()
    {
        var target = new StorageTarget { Id = "azure", Name = "Azure", Kind = AzureBlobStorageProvider.ProviderKind, Settings = Mock.Settings() };

        var ex = Assert.Throws<StorageException>(() => _provider.Create(target, new TestSecrets().With("account-key", "not base64 at all!")));

        Assert.Equal(StorageErrorKind.Authentication, ex.Kind);
        Assert.DoesNotContain("not base64", ex.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void InvalidSettingsCannotCreateAStorage()
    {
        var target = new StorageTarget { Id = "azure", Name = "Azure", Kind = AzureBlobStorageProvider.ProviderKind, Settings = [] };

        var ex = Assert.Throws<StorageException>(() => _provider.Create(target, Mock.Secrets()));

        Assert.Equal(StorageErrorKind.Permanent, ex.Kind);
        Assert.StartsWith("azure-blob.", ex.Code, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("managed-identity", typeof(ManagedIdentityCredential))]
    [InlineData("workload-identity", typeof(WorkloadIdentityCredential))]
    [InlineData("client-secret", typeof(ClientSecretCredential))]
    public void EntraMethodsBuildTheMatchingCredential(string authentication, Type expected)
    {
        var settings = AzureBlobSettings.Parse(
            Mock.Settings(authentication, s =>
            {
                if (authentication != "managed-identity")
                {
                    s[AzureBlobSettings.TenantIdSetting] = "72f988bf-86f1-41af-91ab-2d7cd011db47";
                    s[AzureBlobSettings.ClientIdSetting] = "6b0a2d1e-5f4c-4e3b-9a8d-7c6b5a4f3e2d";
                }
            }),
            out _)!;
        var secrets = new TestSecrets().With(AzureBlobClients.ClientSecretSecret, "client-secret-value");

        var credential = authentication == "workload-identity"
            ? WithFederatedTokenFile(() => AzureBlobClients.TokenCredential(settings, secrets))
            : AzureBlobClients.TokenCredential(settings, secrets);

        Assert.IsType(expected, credential);
    }

    [Fact]
    public void ClientSecretSignInNeedsTheSecret()
    {
        var settings = AzureBlobSettings.Parse(
            Mock.Settings("client-secret", s =>
            {
                s[AzureBlobSettings.TenantIdSetting] = "72f988bf-86f1-41af-91ab-2d7cd011db47";
                s[AzureBlobSettings.ClientIdSetting] = "6b0a2d1e-5f4c-4e3b-9a8d-7c6b5a4f3e2d";
            }),
            out _)!;

        var ex = Assert.Throws<StorageException>(() => AzureBlobClients.TokenCredential(settings, new TestSecrets()));

        Assert.Equal(StorageErrorCodes.SecretMissing, ex.Code);
        Assert.Contains("client-secret", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ASasTokenIsAcceptedWithOrWithoutTheLeadingQuestionMark()
    {
        Assert.Equal("sv=1&sig=x", AzureBlobClients.SasToken(new TestSecrets().With("sas-token", "?sv=1&sig=x")));
        Assert.Equal("sv=1&sig=x", AzureBlobClients.SasToken(new TestSecrets().With("sas-token", " sv=1&sig=x ")));
    }

    private static IReadOnlyList<StorageDiagnostic> Validate(JsonObject settings) => AzureBlobSettings.Validate(settings);

    private static T WithFederatedTokenFile<T>(Func<T> action)
    {
        var file = Path.GetTempFileName();
        var previous = Environment.GetEnvironmentVariable("AZURE_FEDERATED_TOKEN_FILE");
        try
        {
            Environment.SetEnvironmentVariable("AZURE_FEDERATED_TOKEN_FILE", file);
            return action();
        }
        finally
        {
            Environment.SetEnvironmentVariable("AZURE_FEDERATED_TOKEN_FILE", previous);
            File.Delete(file);
        }
    }

    private sealed class NoSecrets : ISecretStore
    {
        public byte[]? GetBytes(string name) => null;

        public void SetBytes(string name, byte[] value)
        {
        }

        public string? GetString(string name) => null;

        public void SetString(string name, string value)
        {
        }

        public bool Exists(string name) => false;

        public void Delete(string name)
        {
        }

        public void Update(string name, SecretTransform transform)
        {
        }

        public void Move(string sourceName, string targetName)
        {
        }

        public IReadOnlyList<string> Names() => [];
    }
}
