using System.Text.Json.Nodes;
using Laganor.Core.Configuration;
using Laganor.Core.Diagnostics;
using Laganor.Core.Storage;
using Laganor.Core.Tests.Fakes;
using Laganor.Storage.Contract;
using Xunit;

namespace Laganor.Core.Tests.Storage;

public sealed class StorageProviderRegistryTests
{
    private readonly InMemorySecretStore _secrets = new();

    [Fact]
    public void ProvidersAreResolvedByKind()
    {
        var memory = new InMemoryStorageProvider();
        var registry = new StorageProviderRegistry([memory], _secrets);

        Assert.Same(memory, registry.Resolve("memory"));
        Assert.Same(memory, Assert.Single(registry.Providers));
        Assert.False(registry.TryResolve("s3", out _));
        var ex = Assert.Throws<StorageException>(() => registry.Resolve("s3"));
        Assert.Equal(StorageErrorCodes.UnknownProvider, ex.Code);
    }

    [Theory]
    [InlineData("core")]
    [InlineData("storage")]
    [InlineData("Upper")]
    [InlineData("-dash")]
    [InlineData("")]
    public void InvalidProviderKindsAreRejectedAtStartUp(string kind)
        => Assert.Throws<ArgumentException>(() => new StorageProviderRegistry([new NamedProvider(kind, [])], _secrets));

    [Fact]
    public void DuplicateKindsAndInvalidSecretNamesAreRejected()
    {
        Assert.Throws<ArgumentException>(() => new StorageProviderRegistry([new NamedProvider("x", []), new NamedProvider("x", [])], _secrets));
        Assert.Throws<ArgumentException>(() => new StorageProviderRegistry([new NamedProvider("x", ["Bad Name"])], _secrets));
    }

    [Fact]
    public void ValidationCombinesCoreRulesAndProviderDiagnostics()
    {
        var registry = new StorageProviderRegistry([new InMemoryStorageProvider()], _secrets);
        var target = InMemoryStorageProvider.Target("nas");

        Assert.Empty(registry.Validate(target));

        target.Id = "Bad Id";
        target.Settings.Remove(InMemoryStorageProvider.BucketSetting);
        target.BandwidthLimitBytesPerSecond = 10;
        target.Retry = new StorageRetryOptions { MaxAttempts = 0 };
        target.Retention = new StorageRetentionPolicy { Days = -1 };
        var codes = registry.Validate(target).Select(d => $"{d.Field}:{d.Code}").ToList();

        Assert.Contains("id:storage.setting-invalid", codes);
        Assert.Contains("bandwidthLimitBytesPerSecond:storage.setting-invalid", codes);
        Assert.Contains("retry:storage.setting-invalid", codes);
        Assert.Contains("retention:storage.setting-invalid", codes);
        Assert.Contains("settings.bucket:memory.bucket-required", codes);
    }

    [Theory]
    [InlineData("password")]
    [InlineData("secretAccessKey")]
    [InlineData("sasToken")]
    [InlineData("accountKey")]
    [InlineData("private_key")]
    [InlineData("connectionString")]
    public void SettingsThatLookLikeSecretsAreRefusedAtAnyDepth(string name)
    {
        var registry = new StorageProviderRegistry([new InMemoryStorageProvider()], _secrets);
        var target = InMemoryStorageProvider.Target("nas");
        target.Settings["nested"] = new JsonObject { ["list"] = new JsonArray(new JsonObject { [name] = "x" }) };

        var diagnostic = Assert.Single(registry.Validate(target), d => d.Code == StorageErrorCodes.SecretValueNotAllowed);

        Assert.Equal($"settings.nested.list[0].{name}", diagnostic.Field);
    }

    [Theory]
    [InlineData("accessKeyId", false)]
    [InlineData("passwordSecretName", false)]
    [InlineData("region", false)]
    [InlineData("apiKey", true)]
    public void SecretLikeNamesAreRecognised(string name, bool expected)
        => Assert.Equal(expected, StorageTargetRules.LooksLikeSecretName(name));

    [Fact]
    public void AnUnknownKindIsADiagnosticAndCreateRefusesInvalidTargets()
    {
        var registry = new StorageProviderRegistry([new InMemoryStorageProvider()], _secrets);
        var target = InMemoryStorageProvider.Target("nas");
        target.Kind = "s3";

        Assert.Contains(registry.Validate(target), d => d.Code == StorageErrorCodes.UnknownProvider);
        Assert.Throws<StorageException>(() => registry.Create(target));
    }

    [Fact]
    public void SecretsAreHandedToTheProviderUnderThePerTargetName()
    {
        var provider = new NamedProvider("x", ["token-value"]);
        var registry = new StorageProviderRegistry([provider], _secrets);
        _secrets.SetString("storage-nas-token-value", "abc");

        registry.Create(new StorageTarget { Id = "nas", Name = "NAS", Kind = "x" });

        Assert.Equal("abc", provider.LastSecret);
        Assert.Equal(["storage-nas-token-value"], StorageSecretNames.AllFor(provider, "nas"));
        Assert.Throws<ArgumentException>(() => StorageSecretNames.For("Bad Id", "token-value"));
    }

    [Fact]
    public async Task SelectionHonoursTheSourceListAndReportsWhyTargetsWereSkipped()
    {
        var registry = new StorageProviderRegistry([new InMemoryStorageProvider()], _secrets);
        var store = new InMemoryTargetStore();
        store.Targets.Add(InMemoryStorageProvider.Target("a"));
        store.Targets.Add(InMemoryStorageProvider.Target("b", enabled: false));
        var broken = InMemoryStorageProvider.Target("c");
        broken.Settings.Clear();
        store.Targets.Add(broken);
        var source = new ServerProfile { Id = "erp" };

        var all = await StorageTargetSelector.SelectAsync(source, store, registry, TestContext.Current.CancellationToken);
        source.StorageTargets = ["b", "missing", "a", "a"];
        var listed = await StorageTargetSelector.SelectAsync(source, store, registry, TestContext.Current.CancellationToken);

        Assert.Equal(["a"], all.Usable.Select(t => t.Id));
        Assert.Equal([new SkippedTarget("c", "memory.bucket-required")], all.Skipped);
        Assert.Equal(["a"], listed.Usable.Select(t => t.Id));
        Assert.Equal(
            [new SkippedTarget("b", StorageErrorCodes.TargetDisabled), new SkippedTarget("missing", StorageErrorCodes.TargetNotFound)],
            listed.Skipped);
    }

    [Fact]
    public async Task WarningsAreReportedButNeitherBlockCreationNorSelection()
    {
        var provider = new NamedProvider("warn", [], new StorageDiagnostic("warn.insecure", "settings.tls", DiagnosticSeverity.Warning));
        var registry = new StorageProviderRegistry([provider], _secrets);
        var target = new StorageTarget { Id = "w", Name = "w", Kind = "warn", Settings = [] };
        var store = new InMemoryTargetStore();
        store.Targets.Add(target);

        var diagnostics = registry.Validate(target);
        await using var storage = registry.Create(target);
        var selection = await StorageTargetSelector.SelectAsync(new ServerProfile { Id = "erp" }, store, registry, TestContext.Current.CancellationToken);

        var warning = Assert.Single(diagnostics);
        Assert.False(warning.IsError);
        Assert.Equal(DiagnosticSeverity.Warning, warning.Severity);
        Assert.Equal(["w"], selection.Usable.Select(t => t.Id));
        Assert.True(new StorageDiagnostic("x.y").IsError);
    }

    private sealed class NamedProvider(string kind, IReadOnlyList<string> secretNames, params StorageDiagnostic[] diagnostics) : IStorageProvider
    {
        public string Kind { get; } = kind;

        public StorageCapabilities Capabilities { get; } = StorageCapabilities.Minimal;

        public IReadOnlyList<string> SecretNames { get; } = secretNames;

        public string? LastSecret { get; private set; }

        public IReadOnlyList<StorageDiagnostic> Validate(StorageTarget target) => diagnostics;

        public IBackupStorage Create(StorageTarget target, IStorageSecretSource secrets)
        {
            LastSecret = SecretNames.Count > 0 ? secrets.GetString(SecretNames[0]) : null;
            return new InMemoryBackupStorage();
        }
    }
}
