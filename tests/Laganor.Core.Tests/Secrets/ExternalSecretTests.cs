using System.Text;
using System.Text.Json.Nodes;
using Laganor.Core.Secrets;
using Laganor.Core.Secrets.External;
using Laganor.Core.Tests.Fakes;
using Xunit;

namespace Laganor.Core.Tests.Secrets;

public sealed class ExternalSecretTests
{
    private static readonly DateTimeOffset _start = new(2026, 12, 4, 9, 0, 0, TimeSpan.Zero);

    private readonly ManualTimeProvider _time = new(_start);
    private readonly InMemorySecretStore _vault = new();
    private readonly MemoryDirectory _directory = new();
    private readonly FakeSource _provider = new();

    private ExternalSecretResolver Resolver() => new(_directory, new SecretSourceProviderRegistry([_provider]), _vault, _time);

    [Fact]
    public void AReferencedSecretIsReadFromTheSourceAndKeptForTheRefreshInterval()
    {
        _directory.AddSource("vault", refreshMinutes: 15, maxStaleHours: 24);
        var reference = _directory.Reference("db-password-crm", "vault", "app/crm", null);
        _provider.Values["app/crm"] = "From-Source-1";
        using var resolver = Resolver();
        var store = new ReferencingSecretStore(_vault, _directory, () => resolver);

        Assert.Equal("From-Source-1", store.GetString("db-password-crm"));
        Assert.Equal("From-Source-1", store.GetString("db-password-crm"));
        Assert.Equal(1, _provider.Calls);
        Assert.False(_vault.Exists("db-password-crm"));

        _provider.Values["app/crm"] = "From-Source-2";
        _time.Advance(TimeSpan.FromMinutes(16));
        Assert.Equal("From-Source-2", store.GetString("db-password-crm"));
        Assert.Equal(2, _provider.Calls);
        Assert.Equal(reference.SecretName, resolver.Statuses().Single().SecretName);
    }

    [Fact]
    public void AnUnreachableSourceKeepsTheLastValueOnlyUntilTheStaleLimit()
    {
        _directory.AddSource("vault", refreshMinutes: 15, maxStaleHours: 2);
        _directory.Reference("db-password-crm", "vault", "app/crm", null);
        _provider.Values["app/crm"] = "From-Source-1";
        using var resolver = Resolver();
        var store = new ReferencingSecretStore(_vault, _directory, () => resolver);
        Assert.Equal("From-Source-1", store.GetString("db-password-crm"));

        _provider.Failure = new SecretSourceException(SecretFetchFailure.Unreachable, SecretSourceErrors.Unreachable, "down");
        _time.Advance(TimeSpan.FromMinutes(30));
        Assert.Equal("From-Source-1", store.GetString("db-password-crm"));
        var stale = resolver.Statuses().Single();
        Assert.True(stale.Available);
        Assert.True(stale.Stale);
        Assert.Equal(SecretSourceErrors.Unreachable, stale.ErrorCode);

        _time.Advance(TimeSpan.FromHours(2));
        var error = Assert.Throws<SecretVaultException>(() => store.GetString("db-password-crm"));
        Assert.Equal(SecretSourceErrors.Unreachable, error.Code);
        Assert.False(resolver.Statuses().Single().Available);
    }

    [Theory]
    [InlineData(SecretFetchFailure.Denied, SecretSourceErrors.Denied)]
    [InlineData(SecretFetchFailure.NotFound, SecretSourceErrors.NotFound)]
    public async Task ARevokedOrDeletedSecretIsDroppedAtOnce(SecretFetchFailure failure, string code)
    {
        _directory.AddSource("vault", refreshMinutes: 1, maxStaleHours: 24);
        var reference = _directory.Reference("db-password-crm", "vault", "app/crm", null);
        _provider.Values["app/crm"] = "From-Source-1";
        using var resolver = Resolver();
        var store = new ReferencingSecretStore(_vault, _directory, () => resolver);
        Assert.Equal("From-Source-1", store.GetString("db-password-crm"));

        _provider.Failure = new SecretSourceException(failure, code, "gone");
        _time.Advance(TimeSpan.FromMinutes(2));
        var status = await resolver.RefreshAsync(reference, force: false, TestContext.Current.CancellationToken);

        Assert.False(status.Available);
        Assert.Equal(code, status.ErrorCode);
        Assert.Equal(code, Assert.Throws<SecretVaultException>(() => store.GetString("db-password-crm")).Code);
    }

    [Fact]
    public void ADisabledOrMissingSourceGivesNoValue()
    {
        _directory.AddSource("vault", refreshMinutes: 15, maxStaleHours: 24, enabled: false);
        _directory.Reference("db-password-crm", "vault", "app/crm", null);
        _directory.Reference("storage-nas-password", "gone", "app/nas", null);
        _provider.Values["app/crm"] = "From-Source-1";
        using var resolver = Resolver();
        var store = new ReferencingSecretStore(_vault, _directory, () => resolver);

        Assert.Equal(SecretSourceErrors.SourceDisabled, Assert.Throws<SecretVaultException>(() => store.GetString("db-password-crm")).Code);
        Assert.Equal(SecretSourceErrors.SourceUnknown, Assert.Throws<SecretVaultException>(() => store.GetString("storage-nas-password")).Code);
        Assert.Equal(0, _provider.Calls);
    }

    [Fact]
    public void AFieldIsTakenFromAJsonSecretAndAMissingFieldIsReported()
    {
        _directory.AddSource("vault", refreshMinutes: 15, maxStaleHours: 24);
        _directory.Reference("db-password-crm", "vault", "app/crm", "password");
        _directory.Reference("db-password-erp", "vault", "app/crm", "missing");
        _provider.Values["app/crm"] = "{\"user\":\"crm\",\"password\":\"Json-Value\",\"port\":5432}";
        using var resolver = Resolver();
        var store = new ReferencingSecretStore(_vault, _directory, () => resolver);

        Assert.Equal("Json-Value", store.GetString("db-password-crm"));
        Assert.Equal(SecretSourceErrors.FieldNotFound, Assert.Throws<SecretVaultException>(() => store.GetString("db-password-erp")).Code);
        Assert.Equal("5432", Encoding.UTF8.GetString(ExternalSecretResolver.SelectField(Encoding.UTF8.GetBytes("{\"port\":5432}"), "port")));
        Assert.Throws<SecretSourceException>(() => ExternalSecretResolver.SelectField(Encoding.UTF8.GetBytes("plain text"), "port"));
    }

    [Fact]
    public void ASourceThatKeepsSeveralValuesNeedsAField()
    {
        _provider.FieldRequired = true;
        _directory.AddSource("vault", refreshMinutes: 15, maxStaleHours: 24);
        _directory.Reference("db-password-crm", "vault", "app/crm", null);
        _provider.Values["app/crm"] = "{\"password\":\"x\"}";
        using var resolver = Resolver();
        var store = new ReferencingSecretStore(_vault, _directory, () => resolver);

        Assert.Equal(SecretSourceErrors.FieldRequired, Assert.Throws<SecretVaultException>(() => store.GetString("db-password-crm")).Code);
        Assert.Equal(0, _provider.Calls);
    }

    [Fact]
    public void WritingAValueReplacesTheReferenceButAReadModifyWriteIsRefused()
    {
        _directory.AddSource("vault", refreshMinutes: 15, maxStaleHours: 24);
        _directory.Reference("db-password-crm", "vault", "app/crm", null);
        _provider.Values["app/crm"] = "From-Source-1";
        using var resolver = Resolver();
        var store = new ReferencingSecretStore(_vault, _directory, () => resolver);

        Assert.True(store.Exists("db-password-crm"));
        Assert.Contains("db-password-crm", store.Names());
        Assert.Equal(SecretSourceErrors.ReadOnly, Assert.Throws<SecretVaultException>(() => store.Update("db-password-crm", c => c)).Code);

        store.SetString("db-password-crm", "Typed-In");

        Assert.Null(_directory.FindReference("db-password-crm"));
        Assert.Equal("Typed-In", store.GetString("db-password-crm"));
    }

    [Fact]
    public void MovingADraftSecretMovesTheReferenceAndNeverCopiesTheValueIntoTheVault()
    {
        _directory.AddSource("vault", refreshMinutes: 15, maxStaleHours: 24);
        _directory.Reference("source-draft-abc", "vault", "app/crm", null);
        _vault.SetString("db-password-crm", "Old-Stored");
        _provider.Values["app/crm"] = "From-Source-1";
        using var resolver = Resolver();
        var store = new ReferencingSecretStore(_vault, _directory, () => resolver);
        Assert.Equal("From-Source-1", store.GetString("source-draft-abc"));

        store.Move("source-draft-abc", "db-password-crm");

        Assert.Null(_directory.FindReference("source-draft-abc"));
        Assert.Equal("app/crm", _directory.FindReference("db-password-crm")?.Path);
        Assert.False(_vault.Exists("db-password-crm"));
        Assert.False(_vault.Exists("source-draft-abc"));
        Assert.Equal("From-Source-1", store.GetString("db-password-crm"));
        Assert.Equal(1, _provider.Calls);
        Assert.Equal("db-password-crm", Assert.Single(resolver.Statuses()).SecretName);
        Assert.True(resolver.Statuses()[0].Available);
    }

    [Fact]
    public void MovingAStoredValueOverAReferencedNameReplacesTheReference()
    {
        _directory.AddSource("vault", refreshMinutes: 15, maxStaleHours: 24);
        _directory.Reference("db-password-crm", "vault", "app/crm", null);
        using var resolver = Resolver();
        var store = new ReferencingSecretStore(_vault, _directory, () => resolver);
        store.SetString("source-draft-abc", "Typed-In");

        store.Move("source-draft-abc", "db-password-crm");

        Assert.Null(_directory.FindReference("db-password-crm"));
        Assert.Equal("Typed-In", store.GetString("db-password-crm"));
    }

    [Fact]
    public void DeletingAReferencedSecretRemovesTheReference()
    {
        _directory.AddSource("vault", refreshMinutes: 15, maxStaleHours: 24);
        _directory.Reference("db-password-crm", "vault", "app/crm", null);
        using var resolver = Resolver();
        var store = new ReferencingSecretStore(_vault, _directory, () => resolver);

        store.Delete("db-password-crm");

        Assert.Null(_directory.FindReference("db-password-crm"));
        Assert.False(store.Exists("db-password-crm"));
    }

    [Theory]
    [InlineData("backup-keyring")]
    [InlineData("audit-chain-key")]
    [InlineData("tls-self-signed")]
    [InlineData("totp-1")]
    [InlineData("secretsrc-vault-token")]
    public void LaganorsOwnSecretsNeverComeFromOutside(string name)
    {
        _directory.AddSource("vault", refreshMinutes: 15, maxStaleHours: 24);
        _directory.Reference(name, "vault", "app/crm", null);
        _vault.SetString(name, "Local");
        _provider.Values["app/crm"] = "From-Source";
        using var resolver = Resolver();
        var store = new ReferencingSecretStore(_vault, _directory, () => resolver);

        Assert.False(ExternalSecretNames.CanReference(name));
        Assert.Equal("Local", store.GetString(name));
        Assert.Equal(0, _provider.Calls);
        Assert.Throws<SecretVaultException>(() => store.SetReference(new ExternalSecretReference(name, "vault", "app/crm", null)));
    }

    [Fact]
    public async Task AProbeReportsTheSizeAndVersionButKeepsNothing()
    {
        _directory.AddSource("vault", refreshMinutes: 15, maxStaleHours: 24);
        _provider.Values["app/crm"] = "Twelve-chars";
        using var resolver = Resolver();

        var found = await resolver.ProbeAsync(_directory.FindSource("vault")!, "app/crm", null, cancellationToken: TestContext.Current.CancellationToken);
        var missing = await resolver.ProbeAsync(_directory.FindSource("vault")!, "app/none", null, cancellationToken: TestContext.Current.CancellationToken);

        Assert.True(found.Found);
        Assert.Equal(12, found.Length);
        Assert.Equal("v1", found.Version);
        Assert.False(missing.Found);
        Assert.Equal(SecretSourceErrors.NotFound, missing.ErrorCode);
        Assert.Empty(resolver.Statuses());
    }

    [Fact]
    public void SourcesAreValidatedAgainstTheirProviderDescription()
    {
        var registry = new SecretSourceProviderRegistry([_provider]);
        var source = new SecretSource
        {
            Id = "vault",
            Name = "Vault",
            Kind = FakeSource.ProviderKind,
            Settings = new JsonObject { ["address"] = "https:" + "/" + "/vault.example", ["token"] = "inline", ["extra"] = "x", ["mode"] = "nope" },
            RefreshMinutes = 0,
        };

        var problems = registry.Validate(source);

        Assert.Contains(problems, p => p.Field == "settings.token" && p.Code == SecretSourceErrors.SecretValueNotAllowed);
        Assert.Contains(problems, p => p.Field == "settings.extra" && p.Code == SecretSourceErrors.SettingInvalid);
        Assert.Contains(problems, p => p.Field == "settings.mode" && p.Code == SecretSourceErrors.SettingInvalid);
        Assert.Contains(problems, p => p.Field == "refreshMinutes" && p.Code == SecretSourceErrors.SettingInvalid);
        Assert.Null(SecretSourceAddresses.Check("https:" + "/" + "/vault.example", "a", required: true));
        Assert.Null(SecretSourceAddresses.Check("http:" + "/" + "/127.0.0.1:8200", "a", required: true));
        Assert.Equal(SecretSourceErrors.InsecureAddress, SecretSourceAddresses.Check("http:" + "/" + "/vault.example", "a", required: true)?.Code);
    }

    private sealed class FakeSource : ISecretSourceProvider
    {
        public const string ProviderKind = "fake-vault";

        public Dictionary<string, string> Values { get; } = new(StringComparer.Ordinal);

        public SecretSourceException? Failure { get; set; }

        public bool FieldRequired { get; set; }

        public int Calls { get; private set; }

        public string Kind => ProviderKind;

        public SecretSourceDescription Description => new()
        {
            FieldRequired = FieldRequired,
            Fields =
            [
                new SecretSourceField("address", SecretSourceFieldKind.Url) { Required = true },
                new SecretSourceField("mode", SecretSourceFieldKind.Choice) { Default = "a", Choices = ["a", "b"] },
                new SecretSourceField("token", SecretSourceFieldKind.Secret) { Required = true },
            ],
        };

        public IReadOnlyList<SecretSourceDiagnostic> Validate(SecretSource source) => [];

        public Task<FetchedSecret> FetchAsync(SecretSource source, string path, ISecretSourceCredentials credentials, CancellationToken cancellationToken = default)
        {
            Calls++;
            if (Failure is { } failure)
            {
                throw failure;
            }

            return Values.TryGetValue(path, out var value)
                ? Task.FromResult(new FetchedSecret(Encoding.UTF8.GetBytes(value), "v" + Calls))
                : throw new SecretSourceException(SecretFetchFailure.NotFound, SecretSourceErrors.NotFound, "none");
        }
    }

    private sealed class MemoryDirectory : IExternalSecretDirectory
    {
        private readonly Dictionary<string, SecretSource> _sources = new(StringComparer.Ordinal);
        private readonly Dictionary<string, ExternalSecretReference> _references = new(StringComparer.Ordinal);

        public void AddSource(string id, int refreshMinutes, int maxStaleHours, bool enabled = true)
            => _sources[id] = new SecretSource
            {
                Id = id,
                Name = id,
                Kind = FakeSource.ProviderKind,
                Enabled = enabled,
                RefreshMinutes = refreshMinutes,
                MaxStaleHours = maxStaleHours,
            };

        public ExternalSecretReference Reference(string name, string sourceId, string path, string? field)
        {
            var reference = new ExternalSecretReference(name, sourceId, path, field);
            _references[name] = reference;
            return reference;
        }

        public ExternalSecretReference? FindReference(string secretName) => _references.GetValueOrDefault(secretName);

        public SecretSource? FindSource(string sourceId) => _sources.GetValueOrDefault(sourceId)?.Clone();

        public IReadOnlyList<ExternalSecretReference> References() => [.. _references.Values];

        public void SetReference(ExternalSecretReference reference) => _references[reference.SecretName] = reference;

        public bool RemoveReference(string secretName) => _references.Remove(secretName);

        public bool MoveReference(string fromSecretName, string toSecretName)
        {
            if (!_references.Remove(fromSecretName, out var reference))
            {
                return false;
            }

            _references[toSecretName] = reference with { SecretName = toSecretName };
            return true;
        }
    }
}
