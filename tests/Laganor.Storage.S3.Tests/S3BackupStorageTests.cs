using System.Security.Cryptography;
using Amazon.S3;
using Amazon.S3.Model;
using Laganor.Core.Storage;
using Laganor.Storage.Contract;
using Xunit;

namespace Laganor.Storage.S3.Tests;

public sealed class S3BackupStorageTests : IDisposable
{
    private const int Part = 64 * 1024;
    private static readonly DateTimeOffset _now = new(2026, 12, 1, 10, 0, 0, TimeSpan.Zero);

    private readonly FakeS3Client _client = new();
    private readonly TestTimeProvider _time = new(_now);

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public void Dispose() => _client.Dispose();

    [Fact]
    public async Task ASmallObjectIsOneSinglePutWithAFullObjectSha256()
    {
        var storage = Create();
        var data = TestData.Bytes(1000);

        var stored = await storage.PutAsync("a/b.bin", new NonSeekableStream(data), cancellationToken: Token);

        var put = Assert.Single(_client.Puts);
        Assert.Equal("backups/a/b.bin", put.Key);
        Assert.Equal(ChecksumAlgorithm.SHA256, put.ChecksumAlgorithm);
        Assert.Equal(Convert.ToBase64String(SHA256.HashData(data)), put.ChecksumSHA256);
        Assert.False(put.UseChunkEncoding);
        Assert.Empty(_client.Initiated);
        Assert.Equal(data, _client.Objects["backups/a/b.bin"]);
        Assert.Equal(1000, stored.SizeBytes);
        Assert.Null(stored.RetainUntilUtc);
    }

    [Fact]
    public async Task AnObjectOfExactlyOnePartIsStillASinglePut()
    {
        var storage = Create();

        await storage.PutAsync("exact", new NonSeekableStream(TestData.Bytes(Part)), cancellationToken: Token);

        Assert.Single(_client.Puts);
        Assert.Empty(_client.Initiated);
    }

    [Fact]
    public async Task ASmallAnnouncedObjectNeedsOnlyABufferOfItsSize()
    {
        var storage = Create();

        await storage.PutAsync("manifest", new MemoryStream(TestData.Bytes(500)), new StoragePutOptions { ExpectedLength = 500 }, Token);

        Assert.Equal(501, storage.PeakBufferedBytes);
        Assert.Single(_client.Puts);
    }

    [Fact]
    public async Task AnObjectLongerThanAnnouncedIsStillStoredCompletely()
    {
        var storage = Create();
        var data = TestData.Bytes((2 * 1024 * 1024) + 7, seed: 9);

        var stored = await storage.PutAsync("longer", new NonSeekableStream(data, maxRead: 999), new StoragePutOptions { ExpectedLength = 100 }, Token);

        Assert.Equal(data, _client.Objects["backups/longer"]);
        Assert.Equal(data.Length, stored.SizeBytes);
        Assert.Single(_client.Initiated);
        Assert.Equal(3, _client.Parts.Count);
        Assert.Equal(1024 * 1024, _client.Parts.Single(p => p.PartNumber == 1).PartSize);
    }

    [Fact]
    public async Task ALargerObjectIsUploadedInPartsWithPerPartSha256AndCompletedInOrder()
    {
        var storage = Create();
        var data = TestData.Bytes((Part * 5) + 123, seed: 4);

        var stored = await storage.PutAsync("big", new NonSeekableStream(data, maxRead: 3000), cancellationToken: Token);

        Assert.Empty(_client.Puts);
        var initiate = Assert.Single(_client.Initiated);
        Assert.Equal(ChecksumAlgorithm.SHA256, initiate.ChecksumAlgorithm);
        Assert.Equal(6, _client.Parts.Count);
        Assert.All(_client.Parts, p => Assert.Equal(ChecksumAlgorithm.SHA256, p.ChecksumAlgorithm));
        Assert.All(_client.Parts.Where(p => p.PartNumber < 6), p => Assert.Equal(Part, p.PartSize));
        Assert.Equal(data, _client.Objects["backups/big"]);
        Assert.Equal(data.Length, stored.SizeBytes);
        Assert.Single(_client.Completed);
        Assert.Empty(_client.OpenUploads);
    }

    [Fact]
    public async Task Md5ModeSendsContentMd5InsteadOfAdditionalChecksums()
    {
        var storage = Create(o => o with { ChecksumMode = S3ChecksumMode.Md5 });
        var data = TestData.Bytes((Part * 2) + 1);

        await storage.PutAsync("md5", new NonSeekableStream(data), cancellationToken: Token);
        await storage.PutAsync("md5-small", new MemoryStream([1, 2, 3]), cancellationToken: Token);

        Assert.Null(Assert.Single(_client.Initiated).ChecksumAlgorithm);
        Assert.All(_client.Parts, p => Assert.NotNull(p.MD5Digest));
        Assert.All(_client.Parts, p => Assert.Null(p.ChecksumSHA256));
        Assert.NotNull(Assert.Single(_client.Puts).MD5Digest);
        Assert.Equal(data, _client.Objects["backups/md5"]);
    }

    [Fact]
    public async Task UploadsRunConcurrentlyButNeverHoldMoreThanPartSizeTimesConcurrencyInMemory()
    {
        var storage = Create(o => o with { UploadConcurrency = 3 });
        _client.BeforePart = (_, ct) => Task.Delay(30, ct);
        var data = TestData.Bytes(Part * 20, seed: 8);

        await storage.PutAsync("bounded", new NonSeekableStream(data, maxRead: 8192), cancellationToken: Token);

        Assert.Equal(data, _client.Objects["backups/bounded"]);
        Assert.Equal(3, _client.MaxActiveParts);
        Assert.True(storage.PeakBufferedBytes <= 3L * Part, $"peak {storage.PeakBufferedBytes}");
        Assert.True(storage.PeakBufferedBytes >= 2L * Part, $"peak {storage.PeakBufferedBytes}");
    }

    [Fact]
    public async Task AFailedPartAbortsTheUploadAndLeavesNoObject()
    {
        var storage = Create();
        _client.BeforePart = (number, _) => number == 3
            ? throw new AmazonS3Exception("We encountered an internal error.", Amazon.Runtime.ErrorType.Receiver, "InternalError", "r", System.Net.HttpStatusCode.InternalServerError)
            : Task.CompletedTask;

        var ex = await Assert.ThrowsAsync<StorageException>(() => storage.PutAsync("fails", new NonSeekableStream(TestData.Bytes(Part * 8)), cancellationToken: Token));

        Assert.Equal(StorageErrorKind.Transient, ex.Kind);
        Assert.Single(_client.Aborted);
        Assert.Empty(_client.OpenUploads);
        Assert.False(_client.Objects.ContainsKey("backups/fails"));
    }

    [Fact]
    public async Task AFailingSourceAbortsTheUpload()
    {
        var storage = Create();
        var source = new NonSeekableStream(TestData.Bytes(Part * 6), failAfter: Part * 3, failure: new IOException("source broke"));

        await Assert.ThrowsAnyAsync<Exception>(() => storage.PutAsync("source", source, cancellationToken: Token));

        Assert.Single(_client.Aborted);
        Assert.Empty(_client.OpenUploads);
        Assert.Empty(_client.Objects);
    }

    [Fact]
    public async Task CancellationMidUploadAbortsAndSurfacesAsCancellation()
    {
        var storage = Create();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var source = new NonSeekableStream(TestData.Bytes(Part * 6), failAfter: Part * 3, onFailPoint: cts.Cancel);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => storage.PutAsync("cancel", source, cancellationToken: cts.Token));

        Assert.Single(_client.Aborted);
        Assert.Empty(_client.OpenUploads);
        Assert.Empty(_client.Objects);
    }

    [Fact]
    public async Task AnObjectThatNeedsMoreThanTenThousandPartsIsRefusedAndAborted()
    {
        var storage = Create(o => o with { PartSize = 1 });
        var capacity = S3PartPlan.For(1, null).Capacity;

        var ex = await Assert.ThrowsAsync<StorageException>(() => storage.PutAsync("huge", new NonSeekableStream(TestData.Bytes((int)capacity + 10), maxRead: 1 << 20), cancellationToken: Token));

        Assert.Equal(StorageErrorCodes.ObjectTooLarge, ex.Code);
        Assert.Equal(StorageErrorKind.Permanent, ex.Kind);
        Assert.Single(_client.Aborted);
        Assert.Empty(_client.Objects);
    }

    [Fact]
    public async Task ObjectLockSettingsLockEveryPutForTheConfiguredPeriod()
    {
        var storage = Create(o => o with { ObjectLockMode = S3ObjectLockMode.Compliance, ObjectLockPeriod = TimeSpan.FromDays(30) });

        var small = await storage.PutAsync("locked/small", new MemoryStream([1]), cancellationToken: Token);
        await storage.PutAsync("locked/big", new NonSeekableStream(TestData.Bytes(Part * 3)), cancellationToken: Token);

        var put = Assert.Single(_client.Puts);
        Assert.Equal(ObjectLockMode.Compliance, put.ObjectLockMode);
        Assert.Equal(_now.AddDays(30).UtcDateTime, put.ObjectLockRetainUntilDate);
        Assert.Equal(_now.AddDays(30), small.RetainUntilUtc);
        var initiate = Assert.Single(_client.Initiated);
        Assert.Equal(ObjectLockMode.Compliance, initiate.ObjectLockMode);
        Assert.Equal(_now.AddDays(30).UtcDateTime, initiate.ObjectLockRetainUntilDate);
        Assert.Equal(TimeSpan.FromDays(30), storage.Capabilities.ObjectLockPeriod);
    }

    [Fact]
    public async Task ARequestedRetainUntilIsHonouredRoundedUpToTheSecond()
    {
        var storage = Create();
        var requested = _now.AddDays(3).AddMilliseconds(1);

        var stored = await storage.PutAsync("held", new MemoryStream([1]), new StoragePutOptions { RetainUntilUtc = requested }, Token);

        var put = Assert.Single(_client.Puts);
        Assert.Equal(ObjectLockMode.Governance, put.ObjectLockMode);
        Assert.Equal(_now.AddDays(3).AddSeconds(1).UtcDateTime, put.ObjectLockRetainUntilDate);
        Assert.Equal(_now.AddDays(3).AddSeconds(1), stored.RetainUntilUtc);
    }

    [Fact]
    public async Task AServiceThatSilentlyIgnoresTheLockFailsThePutInsteadOfPretending()
    {
        var storage = Create(o => o with { ObjectLockMode = S3ObjectLockMode.Governance, ObjectLockPeriod = TimeSpan.FromDays(1) });
        _client.IgnoresObjectLock = true;

        var ex = await Assert.ThrowsAsync<StorageException>(() => storage.PutAsync("unlocked", new MemoryStream([1]), cancellationToken: Token));

        Assert.Equal(S3Codes.ObjectLockNotEnabled, ex.Code);
        Assert.Equal(StorageErrorKind.Permanent, ex.Kind);
    }

    [Fact]
    public async Task EncryptionAndStorageClassAreSentOnEveryUpload()
    {
        var storage = Create(o => o with { ServerSideEncryption = S3ServerSideEncryption.Kms, KmsKeyId = "alias/laganor", StorageClass = "STANDARD_IA" });

        await storage.PutAsync("sse/small", new MemoryStream([1]), cancellationToken: Token);
        await storage.PutAsync("sse/big", new NonSeekableStream(TestData.Bytes(Part * 2)), cancellationToken: Token);

        var put = Assert.Single(_client.Puts);
        var initiate = Assert.Single(_client.Initiated);
        Assert.Equal(ServerSideEncryptionMethod.AWSKMS, put.ServerSideEncryptionMethod);
        Assert.Equal("alias/laganor", put.ServerSideEncryptionKeyManagementServiceKeyId);
        Assert.Equal(S3StorageClass.StandardInfrequentAccess, put.StorageClass);
        Assert.Equal(ServerSideEncryptionMethod.AWSKMS, initiate.ServerSideEncryptionMethod);
        Assert.Equal(S3StorageClass.StandardInfrequentAccess, initiate.StorageClass);
    }

    [Fact]
    public async Task TheFirstPutOfARunAbortsOldIncompleteUploadsUnderThePrefixOnly()
    {
        var storage = Create();
        _client.Leftovers.AddRange(
        [
            new MultipartUpload { Key = "backups/old", UploadId = "old-1", Initiated = _now.AddDays(-2).UtcDateTime },
            new MultipartUpload { Key = "backups/recent", UploadId = "recent-1", Initiated = _now.AddHours(-1).UtcDateTime },
            new MultipartUpload { Key = "elsewhere/old", UploadId = "foreign-1", Initiated = _now.AddDays(-2).UtcDateTime },
        ]);

        await storage.PutAsync("one", new MemoryStream([1]), cancellationToken: Token);
        await storage.PutAsync("two", new MemoryStream([2]), cancellationToken: Token);

        Assert.Equal(["old-1"], _client.Aborted);
        Assert.Equal(1, _client.ListUploadCalls);
    }

    [Fact]
    public void CapabilitiesAreDeclaredHonestly()
    {
        var capabilities = Create(o => o with { PartSize = 5 * S3PartPlan.MiB }).Capabilities;

        Assert.True(capabilities.AtomicPublish);
        Assert.True(capabilities.SupportsImmutability);
        Assert.True(capabilities.SupportsRangedReads);
        Assert.False(capabilities.ReportsChecksum);
        Assert.Null(capabilities.ChecksumAlgorithm);
        Assert.Equal(S3PartPlan.MaxObjectSizeFor(5 * S3PartPlan.MiB), capabilities.MaxObjectSizeBytes);
        Assert.Null(capabilities.ObjectLockPeriod);
    }

    [Fact]
    public async Task InvalidKeysAreRefusedBeforeAnyRequest()
    {
        var storage = Create();

        var ex = await Assert.ThrowsAsync<StorageException>(() => storage.PutAsync("../escape", new MemoryStream([1]), cancellationToken: Token));

        Assert.Equal(StorageErrorCodes.InvalidKey, ex.Code);
        Assert.Empty(_client.Puts);
        Assert.Equal(0, _client.ListUploadCalls);
    }

    [Theory]
    [InlineData(DateTimeKind.Utc)]
    [InlineData(DateTimeKind.Unspecified)]
    public void ServiceTimesAreReadAsUtc(DateTimeKind kind)
        => Assert.Equal(
            new DateTimeOffset(2026, 12, 1, 8, 30, 0, TimeSpan.Zero),
            S3BackupStorage.ToUtc(new DateTime(2026, 12, 1, 8, 30, 0, kind)));

    private S3BackupStorage Create(Func<S3StorageOptions, S3StorageOptions>? configure = null)
    {
        var options = new S3StorageOptions { Bucket = "bucket", KeyPrefix = "backups/", PartSize = Part, UploadConcurrency = 2 };
        return new S3BackupStorage(_client, configure?.Invoke(options) ?? options, _time);
    }
}
