using System.Net;
using System.Security.Cryptography;
using System.Text;
using Amazon.Runtime;
using Amazon.S3;
using Amazon.S3.Model;
using Laganor.Core.Storage;
using Laganor.Storage.Contract;
using Xunit;

namespace Laganor.Storage.S3.Tests;

[Collection(MinioTestGroup.Name)]
[Trait("Category", "Integration")]
public sealed class MinioIntegrationTests(MinioFixture minio)
{
    private const int MiB = 1024 * 1024;

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task AMultipartUploadWithSmallPartsRoundTripsAndLeavesNoIncompleteUpload()
    {
        var bucket = await minio.CreateBucketAsync();
        var data = TestData.Bytes((17 * MiB) + 321, seed: 21);
        var storage = minio.Create(minio.Settings(bucket, "multi"));
        await using (storage)
        {
            var stored = await storage.PutAsync("db/full.bak.enc", new NonSeekableStream(data, maxRead: 1 << 16), new StoragePutOptions { ExpectedLength = data.Length }, Token);

            Assert.Equal(data.Length, stored.SizeBytes);
            Assert.Equal(SHA256.HashData(data), SHA256.HashData(await ReadAsync(storage, "db/full.bak.enc")));
        }

        using var admin = minio.AdminClient();
        var head = await admin.GetObjectMetadataAsync(new GetObjectMetadataRequest { BucketName = bucket, Key = "multi/db/full.bak.enc" }, Token);
        Assert.EndsWith("-4\"", head.ETag, StringComparison.Ordinal);
        Assert.Empty(await minio.OpenUploadsAsync(bucket));
    }

    [Fact]
    public async Task ASinglePutReturnsTheFullObjectSha256TheServiceStoredAndMultipartReturnsNone()
    {
        var bucket = await minio.CreateBucketAsync();
        var small = TestData.Bytes(70_000, seed: 3);
        var storage = minio.Create(minio.Settings(bucket));
        await using (storage)
        {
            var single = await storage.PutAsync("single", new MemoryStream(small), cancellationToken: Token);
            var multi = await storage.PutAsync("multi", new NonSeekableStream(TestData.Bytes(6 * MiB)), cancellationToken: Token);

            Assert.NotNull(single.Checksum);
            Assert.Equal(ContentHash.Sha256, single.Checksum.Algorithm);
            Assert.Equal(Convert.ToHexString(SHA256.HashData(small)), single.Checksum.Value);
            Assert.Null(multi.Checksum);
        }
    }

    [Fact]
    public async Task CancellationInTheMiddleOfAMultipartUploadLeavesNoObjectAndNoIncompleteUpload()
    {
        var bucket = await minio.CreateBucketAsync();
        var storage = minio.Create(minio.Settings(bucket));
        await using (storage)
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(Token);
            var source = new NonSeekableStream(TestData.Bytes(30 * MiB), maxRead: 1 << 16, failAfter: 13 * MiB, onFailPoint: cts.Cancel);

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => storage.PutAsync("cancelled.bin", source, cancellationToken: cts.Token));

            Assert.Null(await storage.StatAsync("cancelled.bin", Token));
        }

        Assert.Empty(await minio.OpenUploadsAsync(bucket));
    }

    [Fact]
    public async Task AFaultDuringAPartAbortsTheUploadAndIsTransient()
    {
        var bucket = await minio.CreateBucketAsync();
        using var faults = new FaultInjectingHttpClientFactory("partNumber=2");
        var storage = minio.Direct(bucket, "", httpClientFactory: faults);
        await using (storage)
        {
            var ex = await Assert.ThrowsAsync<StorageException>(() => storage.PutAsync("faulty.bin", new NonSeekableStream(TestData.Bytes(12 * MiB)), cancellationToken: Token));

            Assert.Equal(StorageErrorKind.Transient, ex.Kind);
            Assert.True(faults.Injected >= 1);
            Assert.Null(await storage.StatAsync("faulty.bin", Token));
        }

        Assert.Empty(await minio.OpenUploadsAsync(bucket));
    }

    [Theory]
    [InlineData("governance")]
    [InlineData("compliance")]
    public async Task ObjectLockRetainsEveryPutAndDeleteIsRefusedWithTheRetentionDate(string mode)
    {
        var bucket = await minio.CreateBucketAsync(objectLock: true);
        var settings = minio.Settings(bucket, "locked");
        settings[S3Settings.ObjectLockModeSetting] = mode;
        settings[S3Settings.ObjectLockDaysSetting] = 1;
        var storage = minio.Create(settings);
        await using (storage)
        {
            Assert.True((await storage.ProbeAsync(Token)).Succeeded);
            var before = DateTimeOffset.UtcNow;
            var small = await storage.PutAsync("a/manifest.json.enc", new MemoryStream(TestData.Bytes(100)), cancellationToken: Token);
            var large = await storage.PutAsync("a/data.bak.enc", new NonSeekableStream(TestData.Bytes(11 * MiB)), cancellationToken: Token);

            foreach (var stored in new[] { small, large })
            {
                Assert.NotNull(stored.RetainUntilUtc);
                Assert.InRange(stored.RetainUntilUtc.Value, before.AddDays(1).AddSeconds(-5), before.AddDays(1).AddMinutes(5));
                var stat = await storage.StatAsync(stored.Key, Token);
                Assert.Equal(stored.RetainUntilUtc, stat!.RetainUntilUtc);

                using var admin = minio.AdminClient();
                var retention = await admin.GetObjectRetentionAsync(new GetObjectRetentionRequest { BucketName = bucket, Key = "locked/" + stored.Key }, Token);
                Assert.Equal(mode.ToUpperInvariant(), retention.Retention.Mode.Value);

                var refused = await Assert.ThrowsAsync<StorageException>(() => storage.DeleteAsync(stored.Key, Token));
                Assert.Equal(StorageErrorKind.ImmutableRefused, refused.Kind);
                Assert.Equal(StorageErrorCodes.ObjectImmutable, refused.Code);
                Assert.Equal(stored.RetainUntilUtc, refused.RetainUntilUtc);
                Assert.NotNull(await storage.StatAsync(stored.Key, Token));
            }
        }
    }

    [Fact]
    public async Task AnExplicitRetainUntilIsAppliedWithoutConfiguredLockSettings()
    {
        var bucket = await minio.CreateBucketAsync(objectLock: true);
        var storage = minio.Create(minio.Settings(bucket));
        await using (storage)
        {
            var until = DateTimeOffset.UtcNow.AddHours(2);
            var stored = await storage.PutAsync("held", new MemoryStream([1, 2, 3]), new StoragePutOptions { RetainUntilUtc = until }, Token);

            Assert.InRange(stored.RetainUntilUtc!.Value, until, until.AddSeconds(1));
            var refused = await Assert.ThrowsAsync<StorageException>(() => storage.DeleteAsync("held", Token));
            Assert.Equal(StorageErrorKind.ImmutableRefused, refused.Kind);
        }
    }

    [Fact]
    public async Task OnAVersionedBucketDeleteRemovesEveryVersionOfTheKey()
    {
        var bucket = await minio.CreateBucketAsync(versioned: true);
        var storage = minio.Create(minio.Settings(bucket));
        await using (storage)
        {
            await storage.PutAsync("v/object", new MemoryStream([1]), cancellationToken: Token);
            await storage.PutAsync("v/object", new MemoryStream([2]), cancellationToken: Token);
            await storage.PutAsync("v/object-sibling", new MemoryStream([3]), cancellationToken: Token);

            Assert.True(await storage.DeleteAsync("v/object", Token));
            Assert.False(await storage.DeleteAsync("v/object", Token));
        }

        var versions = await minio.VersionsAsync(bucket, "v/");
        Assert.Equal(["v/object-sibling"], versions.Select(v => v.Key));
    }

    [Fact]
    public async Task DeleteMarkerModeKeepsOlderVersionsForTheBucketsOwnRules()
    {
        var bucket = await minio.CreateBucketAsync(versioned: true);
        var settings = minio.Settings(bucket);
        settings[S3Settings.VersionedDeleteSetting] = "delete-marker";
        var storage = minio.Create(settings);
        await using (storage)
        {
            await storage.PutAsync("m/object", new MemoryStream([1]), cancellationToken: Token);

            Assert.True(await storage.DeleteAsync("m/object", Token));
            Assert.Null(await storage.StatAsync("m/object", Token));
            Assert.Empty(await ListAsync(storage, "m/"));
        }

        var versions = await minio.VersionsAsync(bucket, "m/");
        Assert.Contains(versions, v => v.IsDeleteMarker == true);
        Assert.Contains(versions, v => v.IsDeleteMarker != true);
    }

    [Fact]
    public async Task PathStyleAndAKeyPrefixKeepObjectsInsideThePrefix()
    {
        var bucket = await minio.CreateBucketAsync();
        using var admin = minio.AdminClient();
        await admin.PutObjectAsync(new PutObjectRequest { BucketName = bucket, Key = "foreign/object", ContentBody = "x" }, Token);
        await admin.PutObjectAsync(new PutObjectRequest { BucketName = bucket, Key = "team/laganorX/escape", ContentBody = "x" }, Token);
        var settings = minio.Settings(bucket, "team/laganor/");
        settings[S3Settings.ForcePathStyleSetting] = true;
        var storage = minio.Create(settings);
        await using (storage)
        {
            await storage.PutAsync("src/db/a.bak", new MemoryStream([7]), cancellationToken: Token);

            Assert.Equal(["src/db/a.bak"], (await ListAsync(storage, "")).Select(o => o.Key));
            Assert.Null(await storage.StatAsync("object", Token));
        }

        var stored = await admin.GetObjectMetadataAsync(new GetObjectMetadataRequest { BucketName = bucket, Key = "team/laganor/src/db/a.bak" }, Token);
        Assert.Equal(1, stored.ContentLength);
    }

    [Fact]
    public async Task WrongCredentialsAreAnAuthenticationErrorThatNeverShowsTheSecret()
    {
        var bucket = await minio.CreateBucketAsync();
        const string wrongSecret = "WrongSecretValue-1234567890abcdef";
        using var logs = new ListLoggerProvider();
        var settings = minio.Settings(bucket);
        settings[S3Settings.VerifyTlsSetting] = false;
        var storage = minio.Create(settings, secretKey: wrongSecret, loggers: logs);
        await using (storage)
        {
            var put = await Assert.ThrowsAsync<StorageException>(() => storage.PutAsync("x", new MemoryStream([1]), cancellationToken: Token));
            var probe = await storage.ProbeAsync(Token);

            Assert.Equal(StorageErrorKind.Authentication, put.Kind);
            Assert.Equal(StorageErrorCodes.AuthenticationFailed, put.Code);
            Assert.DoesNotContain(wrongSecret, put.ToString(), StringComparison.Ordinal);
            Assert.DoesNotContain(minio.SecretKey, put.ToString(), StringComparison.Ordinal);
            Assert.False(probe.Succeeded);
            Assert.Equal(StorageErrorCodes.AuthenticationFailed, probe.ErrorCode);
            Assert.DoesNotContain(wrongSecret, probe.Detail ?? "", StringComparison.Ordinal);
        }

        Assert.Contains(logs.Lines, l => l.Contains(StorageErrorCodes.AuthenticationFailed, StringComparison.Ordinal));
        Assert.Contains(logs.Lines, l => l.Contains(S3Codes.TlsVerificationDisabled, StringComparison.Ordinal));
        Assert.All(logs.Lines, l =>
        {
            Assert.DoesNotContain(wrongSecret, l, StringComparison.Ordinal);
            Assert.DoesNotContain("Signature=", l, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("Credential=", l, StringComparison.OrdinalIgnoreCase);
        });
    }

    [Fact]
    public async Task AMissingBucketIsAPermanentErrorWithAClearCode()
    {
        var storage = minio.Create(minio.Settings("it-does-not-exist-" + Guid.NewGuid().ToString("N")[..8]));
        await using (storage)
        {
            var put = await Assert.ThrowsAsync<StorageException>(() => storage.PutAsync("x", new MemoryStream([1]), cancellationToken: Token));
            var list = await Assert.ThrowsAsync<StorageException>(async () => await ListAsync(storage, ""));
            var probe = await storage.ProbeAsync(Token);

            Assert.Equal(StorageErrorKind.Permanent, put.Kind);
            Assert.Equal(S3Codes.BucketNotFound, put.Code);
            Assert.Equal(S3Codes.BucketNotFound, list.Code);
            Assert.True(probe.Reachable);
            Assert.Equal(S3Codes.BucketNotFound, probe.ErrorCode);
        }
    }

    [Fact]
    public async Task RangedReadsWorkAcrossPartBoundaries()
    {
        var bucket = await minio.CreateBucketAsync();
        var data = TestData.Bytes(11 * MiB, seed: 5);
        var storage = minio.Create(minio.Settings(bucket));
        await using (storage)
        {
            await storage.PutAsync("ranged", new NonSeekableStream(data), cancellationToken: Token);

            foreach (var offset in new long[] { 0, 1, (5 * MiB) - 1, 10 * MiB, data.Length - 1, data.Length, data.Length + 10 })
            {
                var stream = await storage.OpenReadAsync("ranged", offset, Token);
                await using (stream)
                {
                    var read = await TestData.ReadAllAsync(stream, Token);
                    Assert.Equal(data[(int)Math.Min(offset, data.Length)..], read);
                }
            }

            var missing = await Assert.ThrowsAsync<StorageException>(() => storage.OpenReadAsync("missing", 10, Token));
            Assert.Equal(StorageErrorKind.NotFound, missing.Kind);
        }
    }

    [Fact]
    public async Task ListingReturnsMoreThanOneThousandObjects()
    {
        var bucket = await minio.CreateBucketAsync();
        var storage = minio.Create(minio.Settings(bucket, "many"));
        await using (storage)
        {
            await Parallel.ForEachAsync(
                Enumerable.Range(0, 1105),
                new ParallelOptions { MaxDegreeOfParallelism = 16, CancellationToken = Token },
                async (i, ct) => await storage.PutAsync($"objects/{i:D5}", new MemoryStream([(byte)i]), cancellationToken: ct));

            var listed = await ListAsync(storage, "objects/");

            Assert.Equal(1105, listed.Count);
            Assert.Equal(1105, listed.Select(o => o.Key).Distinct(StringComparer.Ordinal).Count());
        }
    }

    [Fact]
    public async Task TheFirstPutAbortsOldIncompleteUploadsUnderThePrefix()
    {
        var bucket = await minio.CreateBucketAsync();
        using var admin = minio.AdminClient();
        await admin.InitiateMultipartUploadAsync(new InitiateMultipartUploadRequest { BucketName = bucket, Key = "run/crashed.bak" }, Token);
        await admin.InitiateMultipartUploadAsync(new InitiateMultipartUploadRequest { BucketName = bucket, Key = "other/foreign.bak" }, Token);
        var storage = minio.Direct(bucket, "run", o => o with { LeftoverUploadAge = TimeSpan.Zero }, new OffsetTimeProvider(TimeSpan.FromMinutes(1)));
        await using (storage)
        {
            await storage.PutAsync("fresh", new MemoryStream([1]), cancellationToken: Token);
        }

        Assert.Empty(await minio.OpenUploadsAsync(bucket, "run/crashed.bak"));
        Assert.Single(await minio.OpenUploadsAsync(bucket, "other/foreign.bak"));
    }

    [Fact]
    public async Task TheProbeReportsBucketVersioningAndLockAndLeavesNothingBehindEvenWithDefaultRetention()
    {
        var bucket = await minio.CreateBucketAsync(objectLock: true, defaultRetentionDays: 1);
        var storage = (S3BackupStorage)minio.Create(minio.Settings(bucket, "probe"));
        await using (storage)
        {
            var probe = await storage.ProbeAsync(Token);

            Assert.True(probe.Succeeded, $"{probe.ErrorCode} {probe.Detail}");
            Assert.Contains("versioning Enabled", probe.Detail, StringComparison.Ordinal);
            Assert.Contains("object lock enabled (default retention GOVERNANCE 1 days)", probe.Detail, StringComparison.Ordinal);
            Assert.Contains("clock skew ", probe.Detail, StringComparison.Ordinal);
            var report = await storage.InspectAsync(Token);
            Assert.True(report.BucketExists);
            Assert.NotNull(report.ClockSkew);
            Assert.InRange(report.ClockSkew!.Value.Duration(), TimeSpan.Zero, TimeSpan.FromMinutes(2));
        }

        Assert.Empty(await minio.VersionsAsync(bucket));
    }

    [Fact]
    public async Task AProbeAgainstALockedTargetOnABucketWithoutObjectLockFails()
    {
        var bucket = await minio.CreateBucketAsync();
        var settings = minio.Settings(bucket);
        settings[S3Settings.ObjectLockModeSetting] = "governance";
        settings[S3Settings.ObjectLockDaysSetting] = 1;
        var storage = minio.Create(settings);
        await using (storage)
        {
            var probe = await storage.ProbeAsync(Token);

            Assert.Equal(S3Codes.ObjectLockNotEnabled, probe.ErrorCode);
            Assert.Contains("object lock disabled", probe.Detail, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task AClockThatDisagreesWithTheServiceFailsTheProbe()
    {
        var bucket = await minio.CreateBucketAsync();
        var storage = minio.Create(minio.Settings(bucket), new OffsetTimeProvider(TimeSpan.FromHours(1)));
        await using (storage)
        {
            var probe = await storage.ProbeAsync(Token);

            Assert.Equal(S3Codes.ClockSkew, probe.ErrorCode);
            Assert.True(probe.CanWrite && probe.CanRead && probe.CanDelete);
            Assert.Contains("clock skew -01:00:0", probe.Detail, StringComparison.Ordinal);
        }
    }

    private static async Task<byte[]> ReadAsync(IBackupStorage storage, string key)
    {
        var stream = await storage.OpenReadAsync(key, 0, Token);
        await using (stream)
        {
            return await TestData.ReadAllAsync(stream, Token);
        }
    }

    private static async Task<List<StoredObject>> ListAsync(IBackupStorage storage, string prefix)
    {
        var items = new List<StoredObject>();
        await foreach (var item in storage.ListAsync(prefix, Token))
        {
            items.Add(item);
        }

        return items;
    }

    private sealed class OffsetTimeProvider(TimeSpan offset) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => System.GetUtcNow() + offset;
    }

    private sealed class FaultInjectingHttpClientFactory : HttpClientFactory, IDisposable
    {
        private readonly FaultHandler _handler;
        private readonly HttpClient _client;

        public FaultInjectingHttpClientFactory(string queryMarker)
        {
            _handler = new FaultHandler(queryMarker);
            _client = new HttpClient(_handler);
        }

        public int Injected => _handler.Count;

        public override HttpClient CreateHttpClient(IClientConfig clientConfig) => _client;

        public override bool UseSDKHttpClientCaching(IClientConfig clientConfig) => false;

        public override bool DisposeHttpClientsAfterUse(IClientConfig clientConfig) => false;

        public void Dispose() => _client.Dispose();

        private sealed class FaultHandler(string marker) : DelegatingHandler(new SocketsHttpHandler())
        {
            private int _count;

            public int Count => Volatile.Read(ref _count);

            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                if (request.Method == HttpMethod.Put && (request.RequestUri?.Query.Contains(marker, StringComparison.Ordinal) ?? false))
                {
                    Interlocked.Increment(ref _count);
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError)
                    {
                        Content = new StringContent(
                            "<?xml version=\"1.0\" encoding=\"UTF-8\"?><Error><Code>InternalError</Code><Message>injected</Message><RequestId>it</RequestId></Error>",
                            Encoding.UTF8,
                            "application/xml"),
                    });
                }

                return base.SendAsync(request, cancellationToken);
            }
        }
    }
}
