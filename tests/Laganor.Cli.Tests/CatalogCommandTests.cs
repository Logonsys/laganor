using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Laganor.Core;
using Laganor.Core.Auditing;
using Laganor.Core.Catalog;
using Laganor.Core.Crypto;
using Laganor.Core.Platform;
using Laganor.Core.Secrets;
using Laganor.Core.Storage;
using Laganor.Persistence;
using Laganor.Persistence.Audit;
using Laganor.Persistence.Initialization;
using Laganor.Persistence.Targets;
using Laganor.Platform;
using Laganor.Storage.FileSystem;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Laganor.Cli.Tests;

public sealed class CatalogCommandTests : IAsyncLifetime
{
    private const string Passphrase = "escrow passphrase for the manifest test";

    private readonly string _root = Path.Combine(Path.GetTempPath(), "laganor-tests", Guid.NewGuid().ToString("N"));
    private ServiceProvider? _provider;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private string Home => Path.Combine(_root, "home");

    private string TargetRoot => Path.Combine(_root, "nas");

    private IReadOnlyDictionary<string, string> Environment => new Dictionary<string, string>
    {
        ["LAGANOR_HOME"] = Home,
        ["LAGANOR_SECRETS__PROTECTOR"] = "keyfile",
    };

    private ServiceProvider Provider => _provider ?? throw new InvalidOperationException("Not initialised.");

    public async ValueTask InitializeAsync()
    {
        Directory.CreateDirectory(TargetRoot);
        var services = new ServiceCollection();
        services.AddSingleton(new AppPaths(Home));
        services.AddLaganorCore();
        services.AddLaganorPlatform();
        services.AddLaganorPersistence();
        services.AddLaganorFileSystemStorage();
        services.Configure<SecretVaultOptions>(o => o.Protector = VaultProtectorIds.KeyFile);
        _provider = services.BuildServiceProvider();
        _provider.GetRequiredService<DataDirectoryLayout>().EnsurePrivateDirectory();
        _provider.GetRequiredService<ISecretVault>().Initialize();
        await _provider.GetRequiredService<IDatabaseInitializer>().InitializeAsync(Ct);
        _provider.GetRequiredService<IKeyring>().CreateFirstKey();
        await _provider.GetRequiredService<IStorageTargetRepository>().CreateAsync(
            new StorageTarget
            {
                Id = "nas",
                Name = "NAS",
                Kind = FileSystemStorageProvider.ProviderKind,
                Settings = new JsonObject { [FileSystemStorageProvider.RootSetting] = TargetRoot },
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

    private async Task<BackupManifest> StoreArtifactAsync(string unit, DateTimeOffset started)
    {
        var encryptor = Provider.GetRequiredService<IBackupEncryptor>();
        var keyId = encryptor.ActiveKeyId!.Value;
        var plaintext = RandomNumberGenerator.GetBytes(150_000);
        var artifactId = ArtifactKeys.NewArtifactId(started);
        var folder = ArtifactKeys.Folder("erp", unit, artifactId);
        var dataKey = ArtifactKeys.DataKey(folder, $"{unit}.bak", encrypted: true);
        await using var storage = Provider.GetRequiredService<IStorageProviderRegistry>().Create(
            (await Provider.GetRequiredService<IStorageTargetStore>().GetAsync("nas", Ct))!);
        var transfer = new TransferReadStream(encryptor.OpenEncryptingStream(new MemoryStream(plaintext), keyId, BackupCipher.MinChunkSize));
        StoredObject stored;
        await using (transfer)
        {
            stored = await storage.PutAsync(dataKey, transfer, cancellationToken: Ct);
        }

        var plainHash = Convert.ToHexString(SHA256.HashData(plaintext));
        var dataHash = Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(Path.Combine(TargetRoot, dataKey), Ct)));
        Assert.Equal(transfer.BytesRead, stored.SizeBytes);
        var manifest = new BackupManifest
        {
            ArtifactId = artifactId,
            ProductVersion = ProductInfo.Version,
            EngineId = "sqlserver",
            SourceId = "erp",
            Unit = unit,
            StartedUtc = started,
            FinishedUtc = started.AddMinutes(1),
            TargetId = "nas",
            CreatedUtc = started.AddMinutes(2),
            PlaintextSize = plaintext.Length,
            PlaintextSha256 = plainHash,
            CiphertextSize = stored.SizeBytes,
            CiphertextSha256 = dataHash,
            DataObjectKey = dataKey,
            Encryption = new ManifestEncryption { KeyId = keyId.ToString(), ChunkSize = BackupCipher.MinChunkSize },
            Parts =
            [
                new ManifestPart
                {
                    Name = $"{unit}.bak",
                    Key = dataKey,
                    PlaintextSize = plaintext.Length,
                    PlaintextSha256 = plainHash,
                    CiphertextSize = stored.SizeBytes,
                    CiphertextSha256 = dataHash,
                },
            ],
        };
        var encrypted = await encryptor.EncryptBytesAsync(ManifestSerializer.Serialize(manifest), keyId, BackupCipher.MinChunkSize, Ct);
        await storage.PutAsync(ArtifactKeys.ManifestKey(folder, encrypted: true), new MemoryStream(encrypted), cancellationToken: Ct);
        return manifest;
    }

    [Fact]
    public async Task RebuildRecordsEveryArtifactOfTheTargetAndAuditsIt()
    {
        var sales = await StoreArtifactAsync("Sales", new DateTimeOffset(2026, 11, 30, 1, 0, 0, TimeSpan.Zero));
        await StoreArtifactAsync("Hr", new DateTimeOffset(2026, 11, 30, 2, 0, 0, TimeSpan.Zero));

        var result = await Cli.RunAsync(["local", "catalog", "rebuild", "--target", "nas"], environment: Environment, cancellationToken: Ct);

        Assert.Equal(0, result.ExitCode);
        Assert.Contains("Catalog rebuilt from storage target nas: 4 objects listed, 2 manifests read, 2 artifacts, 2 committed copies, 0 copies with missing data.", result.Output, StringComparison.Ordinal);
        Assert.Equal("", result.Error);
        var catalog = Provider.GetRequiredService<IBackupCatalog>();
        var artifact = await catalog.GetArtifactAsync(sales.ArtifactId, Ct);
        Assert.NotNull(artifact);
        Assert.True(sales.ToArtifact().Equivalent(artifact));
        Assert.Equal(CopyState.Committed, Assert.Single(await catalog.GetCopiesAsync(sales.ArtifactId, Ct)).State);
        var audit = Assert.Single((await Provider.GetRequiredService<IAuditLog>().QueryAsync(new AuditQuery { Action = AuditActions.CatalogRebuilt }, Ct)).Items);
        Assert.StartsWith("local:", audit.Actor.Name, StringComparison.Ordinal);
        Assert.Equal("nas", audit.TargetId);
    }

    [Fact]
    public async Task ObjectsThatCannotBeUsedAreListedWithTheirCode()
    {
        var sales = await StoreArtifactAsync("Sales", new DateTimeOffset(2026, 11, 30, 1, 0, 0, TimeSpan.Zero));
        var manifestPath = Path.Combine(TargetRoot, ArtifactKeys.ManifestKey(StorageKey.ParentOf(sales.DataObjectKey!), encrypted: true));
        var bytes = await File.ReadAllBytesAsync(manifestPath, Ct);
        bytes[^3] ^= 0x10;
        await File.WriteAllBytesAsync(manifestPath, bytes, Ct);

        var result = await Cli.RunAsync(["local", "catalog", "rebuild", "--target", "nas"], environment: Environment, cancellationToken: Ct);

        Assert.Equal(18, result.ExitCode);
        Assert.Contains("0 manifests read", result.Output, StringComparison.Ordinal);
        Assert.Contains($"manifest.json.enc: not used ({BackupEncryptionErrors.Corrupted})", result.Error, StringComparison.Ordinal);
        Assert.Contains("1 objects could not be used", result.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AnUnknownTargetIsATypedFailureInBothLanguages()
    {
        var english = await Cli.RunAsync(["local", "catalog", "rebuild", "--target", "ghost"], environment: Environment, cancellationToken: Ct);
        var turkish = await Cli.RunAsync(["local", "catalog", "rebuild", "--target", "ghost"], language: "tr", environment: Environment, cancellationToken: Ct);

        Assert.Equal(16, english.ExitCode);
        Assert.Contains("There is no storage target with this id.", english.Error, StringComparison.Ordinal);
        Assert.Equal(16, turkish.ExitCode);
        Assert.Contains("Bu kimlikte bir depolama hedefi yok.", turkish.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task UsageErrorsAndHelpAreHandled()
    {
        var help = await Cli.RunAsync(["local", "catalog", "rebuild", "--help"], cancellationToken: Ct);
        var missing = await Cli.RunAsync(["local", "catalog", "rebuild"], cancellationToken: Ct);
        var unknown = await Cli.RunAsync(["local", "catalog", "wipe"], cancellationToken: Ct);
        var usage = await Cli.RunAsync(["local", "--help"], cancellationToken: Ct);

        Assert.Equal(0, help.ExitCode);
        Assert.Contains("laganor local catalog rebuild --target <id>", help.Output, StringComparison.Ordinal);
        Assert.Contains("16   no storage target with this id", help.Output, StringComparison.Ordinal);
        Assert.Equal(2, missing.ExitCode);
        Assert.Contains("--target", missing.Error, StringComparison.Ordinal);
        Assert.Equal(2, unknown.ExitCode);
        Assert.Contains("laganor local catalog rebuild --target <id>", usage.Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheOfflineDecryptCommandOpensAManifestWithTheEscrowDocument()
    {
        var sales = await StoreArtifactAsync("Sales", new DateTimeOffset(2026, 11, 30, 1, 0, 0, TimeSpan.Zero));
        var keyring = Provider.GetRequiredService<IKeyring>();
        var escrow = Path.Combine(_root, "escrow.json");
        var passphrase = Path.Combine(_root, "passphrase.txt");
        await File.WriteAllTextAsync(escrow, keyring.ExportForEscrow(keyring.List()[0].Id, Passphrase, KeyEscrow.MinIterations), Ct);
        await File.WriteAllTextAsync(passphrase, Passphrase, Ct);
        var manifestPath = Path.Combine(TargetRoot, ArtifactKeys.ManifestKey(StorageKey.ParentOf(sales.DataObjectKey!), encrypted: true));
        var output = Path.Combine(_root, "manifest.json");

        var result = await Cli.RunAsync(
            ["decrypt", "--in", manifestPath, "--out", output, "--escrow", escrow, "--passphrase-file", passphrase],
            cancellationToken: Ct);

        Assert.Equal(0, result.ExitCode);
        var decrypted = ManifestSerializer.Parse(await File.ReadAllBytesAsync(output, Ct));
        Assert.Equal(sales.ArtifactId, decrypted.ArtifactId);
        Assert.Equal(sales.Parts[0], decrypted.Parts[0]);
    }
}
