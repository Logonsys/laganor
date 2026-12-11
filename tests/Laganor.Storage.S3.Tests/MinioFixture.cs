using System.Text.Json.Nodes;
using Amazon.Runtime;
using Amazon.S3;
using Amazon.S3.Model;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Configurations;
using DotNet.Testcontainers.Containers;
using Laganor.Core.Storage;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Laganor.Storage.S3.Tests;

[CollectionDefinition(Name)]
public sealed class MinioTestGroup : ICollectionFixture<MinioFixture>
{
    public const string Name = "Minio";
}

public sealed class MinioFixture : IAsyncLifetime
{
    public const string Image = "pgsty/minio:RELEASE.2026-08-04T00-00-00Z";
    public const string ContainerLabel = "laganor.tests";
    public const string AccessKeyId = "laganor-it";
    public const int Port = 9000;

    private IContainer? _container;

    public string SecretKey { get; } = "Sk-" + Guid.NewGuid().ToString("N");

    public Uri Endpoint { get; private set; } = new("http:" + "/" + "/localhost");

    public async ValueTask InitializeAsync()
    {
        TestcontainersSettings.ResourceReaperEnabled = false;
        _container = new ContainerBuilder(Image)
            .WithName("laganor-it-minio-" + Guid.NewGuid().ToString("N")[..8])
            .WithLabel(ContainerLabel, "minio")
            .WithEnvironment("MINIO_ROOT_USER", AccessKeyId)
            .WithEnvironment("MINIO_ROOT_PASSWORD", SecretKey)
            .WithCommand("server", "/data")
            .WithPortBinding(Port, assignRandomHostPort: true)
            .WithWaitStrategy(Wait.ForUnixContainer().UntilHttpRequestIsSucceeded(r => r.ForPort(Port).ForPath("/minio/health/ready")))
            .Build();
        await _container.StartAsync().ConfigureAwait(false);
        Endpoint = new Uri($"http:{"/"}{"/"}{_container.Hostname}:{_container.GetMappedPublicPort(Port)}/");
    }

    public async ValueTask DisposeAsync()
    {
        if (_container is not null)
        {
            await _container.DisposeAsync().ConfigureAwait(false);
        }
    }

    public AmazonS3Client AdminClient()
        => new(
            new BasicAWSCredentials(AccessKeyId, SecretKey),
            new AmazonS3Config
            {
                ServiceURL = Endpoint.GetLeftPart(UriPartial.Authority),
                ForcePathStyle = true,
                AuthenticationRegion = S3Settings.DefaultRegion,
                UseHttp = true,
                RequestChecksumCalculation = RequestChecksumCalculation.WHEN_REQUIRED,
                ResponseChecksumValidation = ResponseChecksumValidation.WHEN_REQUIRED,
            });

    public async Task<string> CreateBucketAsync(bool versioned = false, bool objectLock = false, int defaultRetentionDays = 0)
    {
        var name = "it-" + Guid.NewGuid().ToString("N")[..20];
        using var admin = AdminClient();
        await admin.PutBucketAsync(new PutBucketRequest { BucketName = name, ObjectLockEnabledForBucket = objectLock }).ConfigureAwait(false);
        if (versioned && !objectLock)
        {
            await admin.PutBucketVersioningAsync(new PutBucketVersioningRequest
            {
                BucketName = name,
                VersioningConfig = new S3BucketVersioningConfig { Status = VersionStatus.Enabled },
            }).ConfigureAwait(false);
        }

        if (defaultRetentionDays > 0)
        {
            await admin.PutObjectLockConfigurationAsync(new PutObjectLockConfigurationRequest
            {
                BucketName = name,
                ObjectLockConfiguration = new ObjectLockConfiguration
                {
                    ObjectLockEnabled = ObjectLockEnabled.Enabled,
                    Rule = new ObjectLockRule { DefaultRetention = new DefaultRetention { Mode = ObjectLockRetentionMode.Governance, Days = defaultRetentionDays } },
                },
            }).ConfigureAwait(false);
        }

        return name;
    }

    public JsonObject Settings(string bucket, string? prefix = null, int partSizeMiB = S3Settings.MinPartSizeMiB)
    {
        var settings = new JsonObject
        {
            [S3Settings.EndpointSetting] = Endpoint.ToString(),
            [S3Settings.BucketSetting] = bucket,
            [S3Settings.AccessKeyIdSetting] = AccessKeyId,
            [S3Settings.PartSizeMiBSetting] = partSizeMiB,
            [S3Settings.UploadConcurrencySetting] = 2,
        };
        if (!string.IsNullOrEmpty(prefix))
        {
            settings[S3Settings.PrefixSetting] = prefix;
        }

        return settings;
    }

    public static StorageTarget Target(JsonObject settings, string id = "minio") => new()
    {
        Id = id,
        Name = id,
        Kind = S3StorageProvider.ProviderKind,
        Settings = settings,
    };

    public IBackupStorage Create(JsonObject settings, TimeProvider? time = null, string? secretKey = null, ILoggerFactory? loggers = null)
        => new S3StorageProvider(time ?? TimeProvider.System, loggers).Create(
            Target(settings),
            new S3StorageProviderTests.Secrets { [S3Settings.SecretAccessKeySecret] = secretKey ?? SecretKey });

    public S3BackupStorage Direct(
        string bucket,
        string prefix,
        Func<S3StorageOptions, S3StorageOptions>? configure = null,
        TimeProvider? time = null,
        HttpClientFactory? httpClientFactory = null)
    {
        var settings = S3Settings.Read(Target(Settings(bucket, prefix))).Settings!;
        var config = S3StorageProvider.CreateConfig(settings, httpClientFactory);
        var client = new AmazonS3Client(new BasicAWSCredentials(AccessKeyId, SecretKey), config);
        var options = S3StorageOptions.From(settings);
        return new S3BackupStorage(client, configure?.Invoke(options) ?? options, time ?? TimeProvider.System, redactor: new S3Redactor(SecretKey));
    }

    public async Task<List<MultipartUpload>> OpenUploadsAsync(string bucket, string prefix = "")
    {
        using var admin = AdminClient();
        var response = await admin.ListMultipartUploadsAsync(new ListMultipartUploadsRequest { BucketName = bucket, Prefix = prefix }).ConfigureAwait(false);
        return response.MultipartUploads ?? [];
    }

    public async Task<List<S3ObjectVersion>> VersionsAsync(string bucket, string prefix = "")
    {
        using var admin = AdminClient();
        var response = await admin.ListVersionsAsync(new ListVersionsRequest { BucketName = bucket, Prefix = prefix }).ConfigureAwait(false);
        return response.Versions ?? [];
    }
}
