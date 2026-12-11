using System.Collections.Concurrent;
using System.Text;
using System.Text.Json.Nodes;
using Amazon.Runtime;
using Amazon.S3;
using Amazon.S3.Model;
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
using Laganor.Storage.S3;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Laganor.Engines.SqlServer.IntegrationTests;

[Collection(SqlServerTestGroup.Name)]
[Trait("Category", "Integration")]
public sealed class S3EndToEndTests(SqlServerFixture fixture) : IAsyncLifetime
{
    public const string MinioImage = "pgsty/minio:RELEASE.2026-08-04T00-00-00Z";
    private const string AccessKeyId = "laganor-e2e";
    private const string TargetId = "minio";
    private const string Bucket = "laganor-e2e";

    private readonly string _root = Path.Combine(fixture.RootDirectory, "s3-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly string _secretKey = "Sk-" + Guid.NewGuid().ToString("N");
    private IContainer? _minio;
    private ServiceProvider? _provider;
    private Uri _endpoint = new("http:" + "/" + "/localhost");

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private ServiceProvider Services => _provider ?? throw new InvalidOperationException("Not initialised.");

    public async ValueTask InitializeAsync()
    {
        _minio = new ContainerBuilder(MinioImage)
            .WithName("laganor-it-minio-" + Guid.NewGuid().ToString("N")[..8])
            .WithLabel(SqlServerFixture.ContainerLabel, "minio")
            .WithEnvironment("MINIO_ROOT_USER", AccessKeyId)
            .WithEnvironment("MINIO_ROOT_PASSWORD", _secretKey)
            .WithCommand("server", "/data")
            .WithPortBinding(9000, assignRandomHostPort: true)
            .WithWaitStrategy(Wait.ForUnixContainer().UntilHttpRequestIsSucceeded(r => r.ForPort(9000).ForPath("/minio/health/ready")))
            .Build();
        await _minio.StartAsync(Token);
        _endpoint = new Uri($"http:{"/"}{"/"}{_minio.Hostname}:{_minio.GetMappedPublicPort(9000)}/");
        using (var admin = AdminClient())
        {
            await admin.PutBucketAsync(new PutBucketRequest { BucketName = Bucket, ObjectLockEnabledForBucket = true }, Token);
        }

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
        services.AddLaganorS3Storage();
        _provider = services.BuildServiceProvider();
        await Services.GetRequiredService<IDatabaseInitializer>().InitializeAsync(Token);
        Services.GetRequiredService<IKeyring>().CreateFirstKey();
        var targets = Services.GetRequiredService<IStorageTargetRepository>();
        await targets.CreateAsync(
            new StorageTarget
            {
                Id = TargetId,
                Name = "MinIO",
                Kind = S3StorageProvider.ProviderKind,
                Settings = new JsonObject
                {
                    [S3Settings.EndpointSetting] = _endpoint.ToString(),
                    [S3Settings.BucketSetting] = Bucket,
                    [S3Settings.PrefixSetting] = "laganor",
                    [S3Settings.AccessKeyIdSetting] = AccessKeyId,
                    [S3Settings.PartSizeMiBSetting] = 5,
                    [S3Settings.ObjectLockModeSetting] = "governance",
                    [S3Settings.ObjectLockDaysSetting] = 1,
                },
            },
            cancellationToken: Token);
        await targets.SetSecretAsync(TargetId, S3Settings.SecretAccessKeySecret, Encoding.UTF8.GetBytes(_secretKey), cancellationToken: Token);
    }

    public async ValueTask DisposeAsync()
    {
        if (_provider is not null)
        {
            await _provider.DisposeAsync();
        }

        if (_minio is not null)
        {
            await _minio.DisposeAsync();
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
    public async Task BackupToS3RebuildTheCatalogFromTheBucketAloneAndRestore()
    {
        var server = fixture.AdminProfile(SqlServerFixture.SmallDatabase);
        server.StorageTargets = [TargetId];
        var catalog = Services.GetRequiredService<IBackupCatalog>();
        var started = DateTimeOffset.UtcNow;

        var report = await Services.GetRequiredService<IBackupOrchestrator>().RunAsync(server, cancellationToken: Token);

        Assert.False(report.AnyFailed, report.FailureDetail ?? string.Join("; ", report.Results.Select(r => r.ErrorDetail)));
        var result = Assert.Single(report.Results);
        var copy = Assert.Single(result.Copies);
        Assert.Equal(TargetId, copy.TargetId);
        Assert.False(File.Exists(result.BackupPath));
        using (var admin = AdminClient())
        {
            foreach (var key in new[] { copy.DataObjectKey!, copy.ManifestKey! })
            {
                var retention = await admin.GetObjectRetentionAsync(new GetObjectRetentionRequest { BucketName = Bucket, Key = "laganor/" + key }, Token);
                Assert.Equal("GOVERNANCE", retention.Retention.Mode.Value);
                Assert.InRange(new DateTimeOffset(retention.Retention.RetainUntilDate!.Value.ToUniversalTime(), TimeSpan.Zero), started.AddDays(1).AddMinutes(-1), started.AddDays(1).AddMinutes(10));
            }
        }

        var copiesBefore = await SnapshotCopiesAsync(catalog);
        var catalogCopy = Assert.Single(copiesBefore);
        Assert.NotNull(catalogCopy.RetainUntilUtc);
        Assert.InRange(catalogCopy.RetainUntilUtc.Value, started.AddDays(1).AddMinutes(-1), started.AddDays(1).AddMinutes(10));
        var artifactsBefore = await SnapshotArtifactsAsync(catalog);
        WipeCatalog();
        Assert.Empty(await SnapshotCopiesAsync(catalog));

        var rebuilt = await Services.GetRequiredService<ICatalogMaintenance>().RebuildAsync(TargetId, cancellationToken: Token);

        Assert.Equal(1, rebuilt.CopiesCommitted);
        Assert.Empty(rebuilt.Problems);
        var artifactsAfter = await SnapshotArtifactsAsync(catalog);
        Assert.True(Assert.Single(artifactsBefore).Equivalent(Assert.Single(artifactsAfter)));
        var copyAfter = Assert.Single(await SnapshotCopiesAsync(catalog));
        Assert.True((catalogCopy with { RetainUntilUtc = null }).Equivalent(copyAfter with { RetainUntilUtc = null }), $"{catalogCopy} != {copyAfter}");

        const string restoredName = "LaganorSmall_FromS3";
        try
        {
            var restored = await Services.GetRequiredService<IRestoreService>().RestoreAsync(
                new Laganor.Core.Restore.RestoreRequest
                {
                    SourceServer = server,
                    ArtifactId = result.ArtifactId!,
                    RestoreTarget = server,
                    NewDatabaseName = restoredName,
                },
                cancellationToken: Token);

            Assert.Equal(TargetId, restored.UsedTargetId);
            Assert.True(restored.Verified);
            Assert.Equal(SqlServerFixture.KnownRowName, await fixture.ScalarAsync("SELECT Name FROM dbo.Items WHERE Id = 42;", restoredName, Token));
        }
        finally
        {
            await fixture.DropDatabaseIfExistsAsync(restoredName);
        }
    }

    private AmazonS3Client AdminClient()
        => new(
            new BasicAWSCredentials(AccessKeyId, _secretKey),
            new AmazonS3Config
            {
                ServiceURL = _endpoint.GetLeftPart(UriPartial.Authority),
                ForcePathStyle = true,
                AuthenticationRegion = S3Settings.DefaultRegion,
                UseHttp = true,
                RequestChecksumCalculation = RequestChecksumCalculation.WHEN_REQUIRED,
                ResponseChecksumValidation = ResponseChecksumValidation.WHEN_REQUIRED,
            });

    private static async Task<List<CatalogArtifact>> SnapshotArtifactsAsync(IBackupCatalog catalog)
        => [.. (await catalog.ListAsync(new CatalogQuery(), Token)).Select(e => e.Artifact).DistinctBy(a => a.ArtifactId).OrderBy(a => a.ArtifactId, StringComparer.Ordinal)];

    private static async Task<List<CatalogCopy>> SnapshotCopiesAsync(IBackupCatalog catalog)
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
