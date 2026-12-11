using Laganor.Core.Storage;
using Laganor.Storage.Contract;
using Xunit;

namespace Laganor.Storage.S3.Tests;

[Collection(MinioTestGroup.Name)]
[Trait("Category", "Integration")]
public sealed class MinioContractTests(MinioFixture minio) : StorageContractTests
{
    private static string? _bucket;

    protected override async Task<IBackupStorage> CreateStorageAsync()
    {
        _bucket ??= await minio.CreateBucketAsync();
        return minio.Create(minio.Settings(_bucket, "contract-" + Guid.NewGuid().ToString("N")[..8] + "/nested"));
    }
}

[Collection(MinioTestGroup.Name)]
[Trait("Category", "Integration")]
public sealed class MinioVersionedContractTests(MinioFixture minio) : StorageContractTests
{
    protected override async Task<IBackupStorage> CreateStorageAsync()
        => minio.Create(minio.Settings(await minio.CreateBucketAsync(versioned: true)));
}

[Collection(MinioTestGroup.Name)]
[Trait("Category", "Integration")]
public sealed class MinioMd5ContractTests(MinioFixture minio) : StorageContractTests
{
    protected override async Task<IBackupStorage> CreateStorageAsync()
    {
        var settings = minio.Settings(await minio.CreateBucketAsync(), "md5");
        settings[S3Settings.ChecksumModeSetting] = "md5";
        settings[S3Settings.ForcePathStyleSetting] = true;
        return minio.Create(settings);
    }
}
