using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Configurations;
using DotNet.Testcontainers.Containers;
using Laganor.Core.Storage;
using Laganor.Storage.Contract;
using Xunit;

namespace Laganor.Storage.S3.Tests;

[CollectionDefinition(Name)]
public sealed class GarageTestGroup : ICollectionFixture<GarageFixture>
{
    public const string Name = "Garage";
}

public sealed class GarageFixture : IAsyncLifetime
{
    public const string Image = "dxflrs/garage:v2.5.0";
    public const string Bucket = "laganor-contract";
    public const int S3Port = 3900;

    private IContainer? _container;

    public string AccessKeyId { get; } = "GK" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(12));

    public string SecretKey { get; } = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));

    public Uri Endpoint { get; private set; } = new("http:" + "/" + "/localhost");

    public async ValueTask InitializeAsync()
    {
        TestcontainersSettings.ResourceReaperEnabled = false;
        var config = string.Join(
            "\n",
            "metadata_dir = \"/var/lib/garage/meta\"",
            "data_dir = \"/var/lib/garage/data\"",
            "db_engine = \"sqlite\"",
            "replication_factor = 1",
            "rpc_bind_addr = \"[::]:3901\"",
            "rpc_public_addr = \"127.0.0.1:3901\"",
            $"rpc_secret = \"{Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32))}\"",
            "[s3_api]",
            "s3_region = \"garage\"",
            "api_bind_addr = \"[::]:3900\"",
            "root_domain = \".s3.garage.localhost\"",
            "");
        _container = new ContainerBuilder(Image)
            .WithName("laganor-it-garage-" + Guid.NewGuid().ToString("N")[..8])
            .WithLabel(MinioFixture.ContainerLabel, "garage")
            .WithResourceMapping(Encoding.UTF8.GetBytes(config), FilePath.Of("/etc/garage.toml"))
            .WithPortBinding(S3Port, assignRandomHostPort: true)
            .Build();
        await _container.StartAsync().ConfigureAwait(false);
        Endpoint = new Uri($"http:{"/"}{"/"}{_container.Hostname}:{_container.GetMappedPublicPort(S3Port)}/");

        var nodeId = (await RetryAsync("node", "id", "-q").ConfigureAwait(false)).Trim().Split('@')[0];
        await RetryAsync("status").ConfigureAwait(false);
        await RunAsync("layout", "assign", "-z", "dc1", "-c", "1G", nodeId).ConfigureAwait(false);
        await RunAsync("layout", "apply", "--version", "1").ConfigureAwait(false);
        await RunAsync("key", "import", "--yes", "-n", "laganor", AccessKeyId, SecretKey).ConfigureAwait(false);
        await RunAsync("bucket", "create", Bucket).ConfigureAwait(false);
        await RunAsync("bucket", "allow", "--read", "--write", "--owner", Bucket, "--key", AccessKeyId).ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        if (_container is not null)
        {
            await _container.DisposeAsync().ConfigureAwait(false);
        }
    }

    public IBackupStorage Create(string prefix, string checksumMode = "sha256", int objectLockDays = 0)
    {
        var settings = new JsonObject
        {
            [S3Settings.EndpointSetting] = Endpoint.ToString(),
            [S3Settings.RegionSetting] = "garage",
            [S3Settings.BucketSetting] = Bucket,
            [S3Settings.PrefixSetting] = prefix,
            [S3Settings.AccessKeyIdSetting] = AccessKeyId,
            [S3Settings.PartSizeMiBSetting] = S3Settings.MinPartSizeMiB,
            [S3Settings.ChecksumModeSetting] = checksumMode,
        };
        if (objectLockDays > 0)
        {
            settings[S3Settings.ObjectLockModeSetting] = "governance";
            settings[S3Settings.ObjectLockDaysSetting] = objectLockDays;
        }

        return new S3StorageProvider(TimeProvider.System).Create(
            MinioFixture.Target(settings, "garage"),
            new S3StorageProviderTests.Secrets { [S3Settings.SecretAccessKeySecret] = SecretKey });
    }

    private async Task<string> RetryAsync(params string[] arguments)
    {
        var error = "";
        for (var attempt = 0; attempt < 50; attempt++)
        {
            var result = await _container!.ExecAsync(["/garage", .. arguments]).ConfigureAwait(false);
            if (result.ExitCode == 0)
            {
                return result.Stdout;
            }

            error = result.Stderr;
            await Task.Delay(200).ConfigureAwait(false);
        }

        throw new InvalidOperationException($"garage {string.Join(' ', arguments)} failed: {error}");
    }

    private async Task RunAsync(params string[] arguments)
    {
        var result = await _container!.ExecAsync(["/garage", .. arguments]).ConfigureAwait(false);
        if (result.ExitCode != 0)
        {
            throw new InvalidOperationException($"garage {string.Join(' ', arguments)} failed: {result.Stderr}");
        }
    }
}

[Collection(GarageTestGroup.Name)]
[Trait("Category", "Integration")]
public sealed class GarageContractTests(GarageFixture garage) : StorageContractTests
{
    protected override Task<IBackupStorage> CreateStorageAsync()
        => Task.FromResult(garage.Create("contract-" + Guid.NewGuid().ToString("N")[..8]));
}

[Collection(GarageTestGroup.Name)]
[Trait("Category", "Integration")]
public sealed class GarageMd5ContractTests(GarageFixture garage) : StorageContractTests
{
    protected override Task<IBackupStorage> CreateStorageAsync()
        => Task.FromResult(garage.Create("md5-" + Guid.NewGuid().ToString("N")[..8], "md5"));
}

[Collection(GarageTestGroup.Name)]
[Trait("Category", "Integration")]
public sealed class GarageDifferenceTests(GarageFixture garage)
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task TheProbeSucceedsAndReportsWhatGarageSupports()
    {
        var storage = garage.Create("probe-" + Guid.NewGuid().ToString("N")[..8]);
        await using (storage)
        {
            var probe = await storage.ProbeAsync(Token);

            Assert.True(probe.Succeeded, $"{probe.ErrorCode} {probe.Detail}");
            Assert.Contains("versioning Off; object lock unknown", probe.Detail, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task ObjectLockSettingsAreRefusedBecauseGarageDoesNotImplementObjectLock()
    {
        var storage = garage.Create("lock-" + Guid.NewGuid().ToString("N")[..8], objectLockDays: 1);
        await using (storage)
        {
            var probe = await storage.ProbeAsync(Token);
            var put = await Assert.ThrowsAsync<StorageException>(() => storage.PutAsync("locked", new MemoryStream([1]), cancellationToken: Token));

            Assert.Equal(S3Codes.ObjectLockNotEnabled, probe.ErrorCode);
            Assert.Equal(S3Codes.ObjectLockNotEnabled, put.Code);
        }
    }

    [Fact]
    public async Task ASinglePutReportsTheFullObjectSha256()
    {
        var data = TestData.Bytes(70_000);
        var storage = garage.Create("sum-" + Guid.NewGuid().ToString("N")[..8]);
        await using (storage)
        {
            var stored = await storage.PutAsync("single", new MemoryStream(data), cancellationToken: Token);

            Assert.Equal(Convert.ToHexString(SHA256.HashData(data)), stored.Checksum?.Value);
        }
    }
}
