using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Laganor.Core.Storage;
using Laganor.Storage.Contract;
using Xunit;

namespace Laganor.Storage.AzureBlob.Tests;

public sealed class AzureBlobRequestTests
{
    private static readonly DateTimeOffset _now = new(2026, 12, 1, 10, 0, 0, TimeSpan.Zero);

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    [SuppressMessage("Security", "CA5351:Do Not Use Broken Cryptographic Algorithms", Justification = "Azure Blob Storage transactional checksums are MD5; the test recomputes the header the SDK sent.")]
    public async Task APutStagesBlocksWithMd5ThenCommitsTheBlockListWithTheSha256Metadata()
    {
        var transport = new MockTransport(_ => Mock.Created());
        var storage = Mock.Storage(transport, Mock.Settings(change: s => s[AzureBlobSettings.BlockSizeBytesSetting] = 65536));
        var data = TestData.Bytes(150_000);

        var stored = await storage.PutAsync("erp/db/full.bak.enc", new NonSeekableStream(data), cancellationToken: Token);

        var requests = transport.Requests.ToList();
        var blocks = requests.Where(r => r.Query("comp") == "block").ToList();
        var commit = Assert.Single(requests, r => r.Query("comp") == "blocklist");
        Assert.Equal(3, blocks.Count);
        Assert.Same(commit, requests[^1]);
        Assert.All(requests, r => Assert.Equal("PUT", r.Method));
        Assert.All(requests, r => Assert.Equal("/backups/erp/db/full.bak.enc", r.Uri.AbsolutePath));
        Assert.All(blocks, b => Assert.Equal(Convert.ToBase64String(MD5.HashData(b.Body)), b.Header("Content-MD5")));
        Assert.Equal(data, blocks.OrderBy(b => b.Query("blockid"), StringComparer.Ordinal).SelectMany(b => b.Body).ToArray());
        var body = Encoding.UTF8.GetString(commit.Body);
        Assert.All(blocks, b => Assert.Contains($"<Latest>{b.Query("blockid")}</Latest>", body, StringComparison.Ordinal));
        Assert.Equal(Convert.ToHexString(SHA256.HashData(data)), commit.Header("x-ms-meta-laganor_sha256"));
        Assert.Equal("application/octet-stream", commit.Header("x-ms-blob-content-type"));
        Assert.Null(commit.Header("x-ms-immutability-policy-until-date"));
        Assert.Null(commit.Header("x-ms-access-tier"));
        Assert.Null(commit.Header("If-None-Match"));
        Assert.Equal(data.Length, stored.SizeBytes);
        Assert.Null(stored.Checksum);
        Assert.Equal(new DateTimeOffset(2026, 12, 1, 10, 0, 0, TimeSpan.Zero), stored.LastModifiedUtc);
    }

    [Fact]
    public async Task TheKeyPrefixIsPrependedToTheBlobName()
    {
        var transport = new MockTransport(_ => Mock.Created());
        var storage = Mock.Storage(transport, Mock.Settings(change: s => s[AzureBlobSettings.PrefixSetting] = "site-a/laganor/"));

        await storage.PutAsync("erp/x", new MemoryStream([1]), cancellationToken: Token);

        Assert.All(transport.Requests, r => Assert.Equal("/backups/site-a/laganor/erp/x", r.Uri.AbsolutePath));
    }

    [Fact]
    public async Task ARetainUntilDateBecomesAnUnlockedVersionLevelImmutabilityPolicy()
    {
        var transport = new MockTransport(_ => Mock.Created());
        var storage = Mock.Storage(transport, Mock.Settings());
        var until = new DateTimeOffset(2027, 3, 1, 12, 0, 0, TimeSpan.Zero);

        var stored = await storage.PutAsync("a/b", new MemoryStream([1, 2]), new StoragePutOptions { RetainUntilUtc = until }, Token);

        var commit = transport.Requests.Single(r => r.Query("comp") == "blocklist");
        Assert.Equal(until, DateTimeOffset.Parse(commit.Header("x-ms-immutability-policy-until-date")!, CultureInfo.InvariantCulture));
        Assert.Equal("Unlocked", commit.Header("x-ms-immutability-policy-mode"));
        Assert.Equal(until, stored.RetainUntilUtc);
    }

    [Fact]
    public async Task ConfiguredImmutabilityAppliesToEveryPutFromTheClock()
    {
        var transport = new MockTransport(_ => Mock.Created());
        var time = new TestTimeProvider(_now);
        var storage = Mock.Storage(
            transport,
            Mock.Settings(change: s =>
            {
                s[AzureBlobSettings.ImmutabilitySetting] = "locked";
                s[AzureBlobSettings.ImmutabilityDaysSetting] = 30;
            }),
            time);

        var stored = await storage.PutAsync("a/manifest.json.enc", new MemoryStream([1]), cancellationToken: Token);
        var later = await storage.PutAsync("a/b", new MemoryStream([1]), new StoragePutOptions { RetainUntilUtc = _now.AddDays(90) }, Token);
        var earlier = await storage.PutAsync("a/c", new MemoryStream([1]), new StoragePutOptions { RetainUntilUtc = _now.AddDays(1) }, Token);

        var commits = transport.Requests.Where(r => r.Query("comp") == "blocklist").ToList();
        Assert.All(commits, c => Assert.Equal("Locked", c.Header("x-ms-immutability-policy-mode")));
        Assert.Equal(_now.AddDays(30), stored.RetainUntilUtc);
        Assert.Equal(_now.AddDays(90), later.RetainUntilUtc);
        Assert.Equal(_now.AddDays(30), earlier.RetainUntilUtc);
        Assert.True(storage.Capabilities.SupportsImmutability);
        Assert.Equal(TimeSpan.FromDays(30), storage.Capabilities.ObjectLockPeriod);
    }

    [Fact]
    public async Task WithoutConfiguredImmutabilityTheStorageDoesNotClaimIt()
    {
        var storage = Mock.Storage(new MockTransport(_ => Mock.Created()), Mock.Settings());

        Assert.False(storage.Capabilities.SupportsImmutability);
        Assert.Null(storage.Capabilities.ObjectLockPeriod);
        Assert.Null(storage.RetainUntil(null));
        await storage.DisposeAsync();
    }

    [Theory]
    [InlineData("hot", "Hot", "Hot")]
    [InlineData("cool", "Cool", "Cool")]
    [InlineData("cold", "Cold", "Cold")]
    [InlineData("archive", "Archive", null)]
    public async Task TheAccessTierIsSetOnDataAndArchiveSparesManifests(string tier, string dataTier, string? manifestTier)
    {
        var transport = new MockTransport(_ => Mock.Created());
        var storage = Mock.Storage(transport, Mock.Settings(change: s => s[AzureBlobSettings.AccessTierSetting] = tier));

        await storage.PutAsync("erp/db/a/full.bak.enc", new MemoryStream([1]), cancellationToken: Token);
        await storage.PutAsync("erp/db/a/manifest.json.enc", new MemoryStream([1]), cancellationToken: Token);
        await storage.PutAsync("erp/db/a/manifest.json", new MemoryStream([1]), cancellationToken: Token);

        var commits = transport.Requests.Where(r => r.Query("comp") == "blocklist").ToList();
        Assert.Equal(dataTier, commits[0].Header("x-ms-access-tier"));
        Assert.Equal(manifestTier, commits[1].Header("x-ms-access-tier"));
        Assert.Equal(manifestTier, commits[2].Header("x-ms-access-tier"));
    }

    [Fact]
    public async Task TheEncryptionScopeIsSentWithEveryWrite()
    {
        var transport = new MockTransport(_ => Mock.Created());
        var storage = Mock.Storage(transport, Mock.Settings(change: s => s[AzureBlobSettings.EncryptionScopeSetting] = "backupscope"));

        await storage.PutAsync("a/b", new MemoryStream([1]), cancellationToken: Token);

        Assert.All(transport.Requests, r => Assert.Equal("backupscope", r.Header("x-ms-encryption-scope")));
    }

    [Fact]
    public async Task AFailedBlockMeansNoCommitSoNothingBecomesVisible()
    {
        var transport = new MockTransport(r => r.Query("blockid").Length > 0 && r.Body.Length > 0 && r.Body[0] == 0xFF
            ? new MockResponse(400, "InvalidHeaderValue")
            : Mock.Created());
        var storage = Mock.Storage(transport, Mock.Settings(change: s => s[AzureBlobSettings.BlockSizeBytesSetting] = 65536));
        var data = new byte[200_000];
        data[65536] = 0xFF;

        var ex = await Assert.ThrowsAsync<StorageException>(() => storage.PutAsync("a/b", new MemoryStream(data), cancellationToken: Token));

        Assert.Equal(StorageErrorKind.Permanent, ex.Kind);
        Assert.DoesNotContain(transport.Requests, r => r.Query("comp") == "blocklist");
    }

    [Fact]
    public async Task TheSdkDoesNotRetryOnItsOwnAndBlockRetriesAreBounded()
    {
        var transport = new MockTransport(r => r.Query("comp") == "block" ? new MockResponse(503, "ServerBusy") : Mock.Created());
        var time = new TestTimeProvider(_now);
        var storage = Mock.Storage(transport, Mock.Settings(), time);

        var ex = await Assert.ThrowsAsync<StorageException>(
            () => Mock.PumpAsync(time, storage.PutAsync("a/b", new MemoryStream([1, 2, 3]), cancellationToken: Token)));

        Assert.True(ex.IsTransient);
        Assert.Equal(AzureBlobCodes.Throttled, ex.Code);
        Assert.Equal(BlockUploader.MaxBlockAttempts, transport.Requests.Count);
    }

    [Fact]
    public async Task ASingleFailedCommitIsOneRequest()
    {
        var transport = new MockTransport(r => r.Query("comp") == "blocklist" ? new MockResponse(500, "InternalError") : Mock.Created());
        var storage = Mock.Storage(transport, Mock.Settings());

        var ex = await Assert.ThrowsAsync<StorageException>(() => storage.PutAsync("a/b", new MemoryStream([1]), cancellationToken: Token));

        Assert.True(ex.IsTransient);
        Assert.Single(transport.Requests, r => r.Query("comp") == "blocklist");
    }

    [Fact]
    public async Task AMissingContainerIsAPermanentErrorWithItsOwnCode()
    {
        var transport = new MockTransport(_ => new MockResponse(404, "ContainerNotFound"));
        var storage = Mock.Storage(transport, Mock.Settings());

        var put = await Assert.ThrowsAsync<StorageException>(() => storage.PutAsync("a/b", new MemoryStream([1]), cancellationToken: Token));
        var stat = await Assert.ThrowsAsync<StorageException>(() => storage.StatAsync("a/b", Token));
        var probe = await storage.ProbeAsync(Token);

        Assert.Equal((StorageErrorKind.Permanent, AzureBlobCodes.ContainerNotFound), (put.Kind, put.Code));
        Assert.Equal((StorageErrorKind.Permanent, AzureBlobCodes.ContainerNotFound), (stat.Kind, stat.Code));
        Assert.False(probe.Succeeded);
        Assert.True(probe.Reachable);
        Assert.Equal(AzureBlobCodes.ContainerNotFound, probe.ErrorCode);
    }

    [Fact]
    public async Task AMissingBlobStatsAsNull()
    {
        var storage = Mock.Storage(new MockTransport(_ => new MockResponse(404, "BlobNotFound")), Mock.Settings());

        Assert.Null(await storage.StatAsync("a/b", Token));
    }

    [Fact]
    public async Task StatReportsSizeTimeAndRetainUntil()
    {
        var until = new DateTimeOffset(2027, 1, 2, 3, 4, 5, TimeSpan.Zero);
        var transport = new MockTransport(_ => Properties(1234).With("x-ms-immutability-policy-until-date", until.ToString("R", CultureInfo.InvariantCulture)));
        var storage = Mock.Storage(transport, Mock.Settings());

        var stat = await storage.StatAsync("a/b", Token);

        Assert.Equal(1234, stat!.SizeBytes);
        Assert.Equal(until, stat.RetainUntilUtc);
        Assert.Equal("HEAD", Assert.Single(transport.Requests).Method);
    }

    [Fact]
    public async Task DeletingAProtectedBlobIsAnImmutableRefusalWithItsRetainUntilDate()
    {
        var until = new DateTimeOffset(2027, 5, 1, 0, 0, 0, TimeSpan.Zero);
        var transport = new MockTransport(r => r.Method == "DELETE"
            ? new MockResponse(409, "BlobImmutableDueToPolicy")
            : Properties(10).With("x-ms-immutability-policy-until-date", until.ToString("R", CultureInfo.InvariantCulture)));
        var storage = Mock.Storage(transport, Mock.Settings());

        var ex = await Assert.ThrowsAsync<StorageException>(() => storage.DeleteAsync("a/b", Token));

        Assert.Equal(StorageErrorKind.ImmutableRefused, ex.Kind);
        Assert.Equal(StorageErrorCodes.ObjectImmutable, ex.Code);
        Assert.Equal(until, ex.RetainUntilUtc);
    }

    [Fact]
    public async Task DeleteReportsWhetherTheBlobExistedAndIncludesSnapshots()
    {
        var existed = new MockTransport(_ => new MockResponse(202));
        var missing = new MockTransport(_ => new MockResponse(404, "BlobNotFound"));

        Assert.True(await Mock.Storage(existed, Mock.Settings()).DeleteAsync("a/b", Token));
        Assert.False(await Mock.Storage(missing, Mock.Settings()).DeleteAsync("a/b", Token));
        Assert.Equal("include", Assert.Single(existed.Requests).Header("x-ms-delete-snapshots"));
    }

    [Fact]
    public async Task ReadingAnArchivedBlobExplainsRehydration()
    {
        var transport = new MockTransport(_ => Properties(100).With("x-ms-access-tier", "Archive"));
        var storage = Mock.Storage(transport, Mock.Settings());

        var ex = await Assert.ThrowsAsync<StorageException>(() => storage.OpenReadAsync("a/b", 0, Token));

        Assert.Equal(AzureBlobCodes.BlobArchived, ex.Code);
        Assert.Equal(StorageErrorKind.Permanent, ex.Kind);
        Assert.Contains("rehydrated", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AnOffsetAtOrPastTheEndYieldsAnEmptyStreamWithoutDownloading()
    {
        var transport = new MockTransport(_ => Properties(100));
        var storage = Mock.Storage(transport, Mock.Settings());

        var stream = await storage.OpenReadAsync("a/b", 100, Token);
        await using (stream)
        {
            Assert.Empty(await TestData.ReadAllAsync(stream, Token));
        }

        Assert.Equal("HEAD", Assert.Single(transport.Requests).Method);
    }

    [Fact]
    public async Task SasCredentialsNeverAppearInErrors()
    {
        var transport = new MockTransport(_ => new MockResponse(403, "AuthenticationFailed", "<Error><Code>AuthenticationFailed</Code><Message>Signature did not match</Message></Error>"));
        var storage = Mock.Storage(transport, Mock.Settings("sas"), new TestTimeProvider(_now));

        var put = await Assert.ThrowsAsync<StorageException>(() => storage.PutAsync("a/b", new MemoryStream([1]), cancellationToken: Token));
        var read = await Assert.ThrowsAsync<StorageException>(() => storage.OpenReadAsync("a/b", 0, Token));
        var probe = await storage.ProbeAsync(Token);

        Assert.Contains(transport.Requests, r => r.Uri.Query.Contains("sig=", StringComparison.Ordinal));
        foreach (var text in new[] { put.ToString(), read.ToString(), probe.Detail ?? "" })
        {
            Assert.DoesNotContain(Mock.SasSignature, text, StringComparison.Ordinal);
            Assert.DoesNotContain("sig=", text, StringComparison.Ordinal);
            Assert.DoesNotContain("sv=2025", text, StringComparison.Ordinal);
        }

        Assert.Equal(StorageErrorKind.Authentication, put.Kind);
        Assert.Equal(StorageErrorCodes.AuthenticationFailed, probe.ErrorCode);
    }

    [Fact]
    public async Task TheAccountKeyNeverAppearsInErrors()
    {
        var transport = new MockTransport(_ => new MockResponse(403, "AuthenticationFailed"));
        var storage = Mock.Storage(transport, Mock.Settings());

        var ex = await Assert.ThrowsAsync<StorageException>(() => storage.PutAsync("a/b", new MemoryStream([1]), cancellationToken: Token));

        Assert.StartsWith("SharedKey laganortest:", transport.Requests.First().Header("Authorization"), StringComparison.Ordinal);
        Assert.DoesNotContain(Mock.AccountKey, ex.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(transport.Requests.First().Header("Authorization")!, ex.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheProbeReportsConfigurationAndLeavesNothingBehind()
    {
        var transport = new MockTransport(ProbeHappyPath(immutable: true, softDeleteDays: 7, versionId: "2026-12-01T10:00:00.0000000Z"));
        var storage = Mock.Storage(transport, Mock.Settings(), new TestTimeProvider(_now.AddSeconds(3)));

        var probe = await storage.ProbeAsync(Token);

        var put = transport.Requests.Single(r => r.Method == "PUT");
        Assert.Equal("*", put.Header("If-None-Match"));
        Assert.StartsWith("/backups/.laganor-probe/", put.Uri.AbsolutePath, StringComparison.Ordinal);
        Assert.Contains(transport.Requests, r => r.Method == "DELETE" && r.Query("versionid") == "2026-12-01T10:00:00.0000000Z");
        Assert.Contains("versioning: on", probe.Detail, StringComparison.Ordinal);
        Assert.Contains("version-level immutability support: on", probe.Detail, StringComparison.Ordinal);
        Assert.Contains("blob soft delete: 7 days", probe.Detail, StringComparison.Ordinal);
        Assert.Contains("clock skew: +3.0 s", probe.Detail, StringComparison.Ordinal);
        Assert.True(probe.Reachable && probe.CanWrite && probe.CanDelete);
    }

    [Fact]
    public async Task TheProbeFlagsALargeClockSkew()
    {
        var storage = Mock.Storage(new MockTransport(ProbeHappyPath(immutable: true)), Mock.Settings(), new TestTimeProvider(_now.AddMinutes(-20)));

        var probe = await storage.ProbeAsync(Token);

        Assert.Equal(AzureBlobCodes.ClockSkew, probe.ErrorCode);
        Assert.Contains("clock skew: -1200.0 s", probe.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheProbeFlagsImmutabilityThatTheContainerCannotProvide()
    {
        var storage = Mock.Storage(
            new MockTransport(ProbeHappyPath(immutable: false)),
            Mock.Settings(change: s =>
            {
                s[AzureBlobSettings.ImmutabilitySetting] = "unlocked";
                s[AzureBlobSettings.ImmutabilityDaysSetting] = 7;
            }),
            new TestTimeProvider(_now));

        var probe = await storage.ProbeAsync(Token);

        Assert.Equal(AzureBlobCodes.ImmutabilityNotEnabled, probe.ErrorCode);
        Assert.Contains("version-level immutability support: off", probe.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheProbeCarriesOnWhenAccountPropertiesAreNotReadable()
    {
        var happy = ProbeHappyPath(immutable: true);
        var storage = Mock.Storage(
            new MockTransport(r => r.Query("restype") == "service" ? new MockResponse(403, "AuthorizationPermissionMismatch") : happy(r)),
            Mock.Settings(),
            new TestTimeProvider(_now));

        var probe = await storage.ProbeAsync(Token);

        Assert.Null(probe.ErrorCode);
        Assert.Contains("blob soft delete: unknown", probe.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ListingPagesThroughContinuationsAndStripsThePrefix()
    {
        var transport = new MockTransport(r => r.Query("marker") switch
        {
            "" => Listing("site/", ["site/a/1", "site/a/2", "site/.laganor-probe/x"], "next"),
            "next" => Listing("site/", ["site/a/3", "site/a" + "/" + "/bad"], null),
            _ => new MockResponse(500),
        });
        var storage = Mock.Storage(transport, Mock.Settings(change: s => s[AzureBlobSettings.PrefixSetting] = "site"));

        var keys = new List<string>();
        await foreach (var item in storage.ListAsync("a/", Token))
        {
            keys.Add(item.Key);
        }

        Assert.Equal(["a/1", "a/2", "a/3"], keys);
        Assert.Equal(2, transport.Requests.Count);
        Assert.All(transport.Requests, r => Assert.Equal("site/a/", r.Query("prefix")));
    }

    [Theory]
    [InlineData("a./b")]
    [InlineData("a/b.")]
    public async Task KeysWithSegmentsEndingInADotAreRefused(string key)
    {
        var storage = Mock.Storage(new MockTransport(_ => Mock.Created()), Mock.Settings());

        var ex = await Assert.ThrowsAsync<StorageException>(() => storage.PutAsync(key, new MemoryStream([1]), cancellationToken: Token));

        Assert.Equal(AzureBlobCodes.UnsupportedKey, ex.Code);
    }

    [Fact]
    public async Task ABlobNameLongerThanTheServiceAllowsIsRefused()
    {
        var storage = Mock.Storage(new MockTransport(_ => Mock.Created()), Mock.Settings(change: s => s[AzureBlobSettings.PrefixSetting] = new string('p', 40)));
        var key = string.Join('/', Enumerable.Repeat(new string('k', 200), 5)) + "/abcd";

        var ex = await Assert.ThrowsAsync<StorageException>(() => storage.PutAsync(key, new MemoryStream([1]), cancellationToken: Token));

        Assert.Equal(AzureBlobCodes.NameTooLong, ex.Code);
    }

    private static Func<RecordedRequest, MockResponse> ProbeHappyPath(bool immutable, int softDeleteDays = 0, string? versionId = null)
    {
        byte[] written = [];
        return r =>
        {
            if (r.Query("restype") == "container")
            {
                return ContainerProperties(immutable);
            }

            if (r.Query("restype") == "service")
            {
                return ServiceProperties(softDeleteDays > 0, softDeleteDays);
            }

            switch (r.Method)
            {
                case "PUT":
                    written = r.Body;
                    return Mock.Created(versionId);
                case "GET":
                    return Content(written);
                case "DELETE":
                    return new MockResponse(202);
                default:
                    return new MockResponse(404, "BlobNotFound");
            }
        };
    }

    private static MockResponse Properties(long length) => new MockResponse(200)
        .With("Content-Length", length.ToString(CultureInfo.InvariantCulture))
        .With("Last-Modified", "Tue, 01 Dec 2026 10:00:00 GMT")
        .With("ETag", "\"0x8DD000000000001\"")
        .With("x-ms-blob-type", "BlockBlob");

    private static MockResponse ContainerProperties(bool immutable) => new MockResponse(200)
        .With("ETag", "\"0x8DD000000000002\"")
        .With("Last-Modified", "Tue, 01 Dec 2026 09:00:00 GMT")
        .With("x-ms-immutable-storage-with-versioning-enabled", immutable ? "true" : "false")
        .With("x-ms-has-immutability-policy", "false")
        .With("x-ms-has-legal-hold", "false");

    private static MockResponse ServiceProperties(bool softDelete, int days)
        => new(200, body: "<?xml version=\"1.0\" encoding=\"utf-8\"?><StorageServiceProperties><DeleteRetentionPolicy>"
                          + $"<Enabled>{(softDelete ? "true" : "false")}</Enabled>{(softDelete ? $"<Days>{days}</Days>" : "")}"
                          + "</DeleteRetentionPolicy></StorageServiceProperties>");

    private static MockResponse Content(byte[] data)
    {
        var response = Properties(data.Length);
        response.ContentStream = new MemoryStream(data);
        return response;
    }

    private static MockResponse Listing(string prefix, string[] names, string? next)
    {
        var blobs = string.Concat(names.Select(n =>
            $"<Blob><Name>{n}</Name><Properties><Content-Length>1</Content-Length><Last-Modified>Tue, 01 Dec 2026 10:00:00 GMT</Last-Modified><BlobType>BlockBlob</BlobType></Properties></Blob>"));
        return new MockResponse(200, body: "<?xml version=\"1.0\" encoding=\"utf-8\"?><EnumerationResults ContainerName=\"backups\">"
                                           + $"<Prefix>{prefix}</Prefix><Blobs>{blobs}</Blobs><NextMarker>{next}</NextMarker></EnumerationResults>");
    }
}
