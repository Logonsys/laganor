using System.Collections.Concurrent;
using System.Security.Cryptography;
using Azure.Core;
using Azure.Core.Pipeline;
using Azure.Storage.Blobs.Models;
using Azure.Storage.Blobs.Specialized;
using Azure.Storage.Sas;
using Laganor.Core.Storage;
using Laganor.Storage.Contract;
using Xunit;

namespace Laganor.Storage.AzureBlob.Tests;

[Collection(AzuriteTestGroup.Name)]
[Trait("Category", "Integration")]
public sealed class AzureBlobAzuriteTests(AzuriteFixture azurite)
{
    private const int SmallBlock = 64 * 1024;

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task AMultiBlockUploadCommitsEveryBlockAndRecordsTheSha256()
    {
        var container = await azurite.CreateContainerAsync();
        await using var storage = AzuriteFixture.Storage(Settings(container));
        var data = TestData.Bytes((SmallBlock * 20) + 1234, seed: 21);

        var stored = await storage.PutAsync("erp/db/full.bak.enc", new NonSeekableStream(data, maxRead: 5000), cancellationToken: Token);

        var blob = azurite.Admin.GetBlobContainerClient(container).GetBlockBlobClient("erp/db/full.bak.enc");
        var blocks = (await blob.GetBlockListAsync(BlockListTypes.All, cancellationToken: Token)).Value;
        var properties = (await blob.GetPropertiesAsync(cancellationToken: Token)).Value;
        Assert.Equal(21, blocks.CommittedBlocks.Count());
        Assert.Empty(blocks.UncommittedBlocks);
        Assert.All(blocks.CommittedBlocks.Take(20), b => Assert.Equal(SmallBlock, b.SizeLong));
        Assert.Equal(Convert.ToHexString(SHA256.HashData(data)), properties.Metadata[AzureBlobBackupStorage.Sha256MetadataName]);
        Assert.Equal(data.Length, stored.SizeBytes);
        Assert.Equal(data, await ReadAsync(storage, "erp/db/full.bak.enc"));
        Assert.True(storage.LastPutPeakBufferedBytes <= storage.Settings.MemoryBoundBytes);
    }

    [Fact]
    public async Task CancellingMidUploadLeavesNoBlobAndOnlyAbandonedUncommittedBlocks()
    {
        var container = await azurite.CreateContainerAsync();
        await using var storage = AzuriteFixture.Storage(Settings(container));
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var source = new NonSeekableStream(TestData.Bytes(SmallBlock * 30), maxRead: 8192, failAfter: SmallBlock * 10, onFailPoint: cts.Cancel);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => storage.PutAsync("erp/cancelled", source, cancellationToken: cts.Token));

        Assert.Null(await storage.StatAsync("erp/cancelled", Token));
        Assert.Empty(await ListAsync(storage, ""));
        var committed = new List<string>();
        await foreach (var item in azurite.Admin.GetBlobContainerClient(container).GetBlobsAsync(cancellationToken: Token))
        {
            committed.Add(item.Name);
        }

        Assert.Empty(committed);
    }

    [Fact]
    public async Task AFaultDuringOneBlockIsRetriedWithinTheBound()
    {
        var container = await azurite.CreateContainerAsync();
        var fault = new FaultPolicy(request => request.Query("comp") == "block" && request.Attempt(3) ? new IOException("connection reset") : null);
        var time = new TestTimeProvider(DateTimeOffset.UtcNow);
        await using var storage = AzuriteFixture.Storage(Settings(container), time: time, policy: fault);
        var data = TestData.Bytes(SmallBlock * 6, seed: 3);

        await Mock.PumpAsync(time, storage.PutAsync("erp/retried", new MemoryStream(data), cancellationToken: Token));

        Assert.Equal(1, fault.Injected);
        Assert.Equal(data, await ReadAsync(storage, "erp/retried"));
    }

    [Fact]
    public async Task APersistentBlockFaultFailsThePutTransientlyAndLeavesNoBlob()
    {
        var container = await azurite.CreateContainerAsync();
        var fault = new FaultPolicy(request => request.Query("comp") == "block" && request.Sequence > 2 ? new IOException("connection reset") : null);
        var time = new TestTimeProvider(DateTimeOffset.UtcNow);
        await using var storage = AzuriteFixture.Storage(Settings(container), time: time, policy: fault);

        var ex = await Assert.ThrowsAsync<StorageException>(
            () => Mock.PumpAsync(time, storage.PutAsync("erp/broken", new MemoryStream(TestData.Bytes(SmallBlock * 8)), cancellationToken: Token)));

        Assert.True(ex.IsTransient);
        Assert.Equal(StorageErrorCodes.Unavailable, ex.Code);
        Assert.Null(await storage.StatAsync("erp/broken", Token));
        Assert.DoesNotContain(fault.Requests, r => r.Query("comp") == "blocklist");
    }

    [Fact]
    public async Task ABlockCorruptedOnTheWireIsRejectedByItsMd5AndSentAgain()
    {
        var container = await azurite.CreateContainerAsync();
        var corrupter = new CorruptingPolicy();
        var time = new TestTimeProvider(DateTimeOffset.UtcNow);
        await using var storage = AzuriteFixture.Storage(Settings(container), time: time, policy: corrupter);
        var data = TestData.Bytes(SmallBlock * 3, seed: 13);

        await Mock.PumpAsync(time, storage.PutAsync("erp/checked", new MemoryStream(data), cancellationToken: Token));

        Assert.Equal(1, corrupter.Corrupted);
        Assert.Equal([400], corrupter.Statuses.Where(s => s >= 400));
        Assert.Equal(data, await ReadAsync(storage, "erp/checked"));
    }

    [Fact]
    public async Task SasAuthenticationWorksAndAReadOnlySasCannotWrite()
    {
        var container = await azurite.CreateContainerAsync();
        var full = AzuriteFixture.ContainerSas(container);
        var readOnly = AzuriteFixture.ContainerSas(container, BlobContainerSasPermissions.Read | BlobContainerSasPermissions.List);
        await using var writer = AzuriteFixture.Storage(Settings(container, "sas"), new TestSecrets().With(AzureBlobClients.SasTokenSecret, "?" + full));
        await using var reader = AzuriteFixture.Storage(Settings(container, "sas"), new TestSecrets().With(AzureBlobClients.SasTokenSecret, readOnly));

        await writer.PutAsync("a/b", new MemoryStream([1, 2, 3]), cancellationToken: Token);
        var ex = await Assert.ThrowsAsync<StorageException>(() => reader.PutAsync("a/c", new MemoryStream([1]), cancellationToken: Token));

        Assert.Equal([1, 2, 3], await ReadAsync(reader, "a/b"));
        Assert.Equal(StorageErrorKind.Authentication, ex.Kind);
        Assert.DoesNotContain(SignatureOf(readOnly), ex.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("sig=", ex.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task WrongCredentialsAreAnAuthenticationErrorThatNamesNoSecret()
    {
        var container = await azurite.CreateContainerAsync();
        var wrongKey = Convert.ToBase64String(RandomNumberGenerator.GetBytes(64));
        await using var storage = AzuriteFixture.Storage(Settings(container), AzuriteFixture.SharedKeySecrets(wrongKey));

        var put = await Assert.ThrowsAsync<StorageException>(() => storage.PutAsync("a/b", new MemoryStream([1]), cancellationToken: Token));
        var stat = await Assert.ThrowsAsync<StorageException>(() => storage.StatAsync("a/b", Token));
        var probe = await storage.ProbeAsync(Token);

        Assert.Equal(StorageErrorKind.Authentication, put.Kind);
        Assert.Equal(StorageErrorKind.Authentication, stat.Kind);
        Assert.False(probe.Succeeded);
        Assert.Contains(probe.ErrorCode, new[] { StorageErrorCodes.AuthenticationFailed, StorageErrorCodes.AccessDenied });
        foreach (var text in new[] { put.ToString(), stat.ToString(), probe.Detail ?? "" })
        {
            Assert.DoesNotContain(wrongKey, text, StringComparison.Ordinal);
            Assert.DoesNotContain(AzuriteFixture.AccountKey, text, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task AMissingContainerIsReportedClearlyAndNeverCreated()
    {
        var missing = "t" + Guid.NewGuid().ToString("N");
        await using var storage = AzuriteFixture.Storage(Settings(missing));

        var put = await Assert.ThrowsAsync<StorageException>(() => storage.PutAsync("a/b", new MemoryStream([1]), cancellationToken: Token));
        var probe = await storage.ProbeAsync(Token);

        Assert.Equal((StorageErrorKind.Permanent, AzureBlobCodes.ContainerNotFound), (put.Kind, put.Code));
        Assert.Contains("container does not exist", put.Message, StringComparison.Ordinal);
        Assert.Equal(AzureBlobCodes.ContainerNotFound, probe.ErrorCode);
        Assert.True(probe.Reachable);
        Assert.False((await azurite.Admin.GetBlobContainerClient(missing).ExistsAsync(Token)).Value);
    }

    [Fact]
    public async Task TheKeyPrefixScopesEveryOperation()
    {
        var container = await azurite.CreateContainerAsync();
        await using var root = AzuriteFixture.Storage(Settings(container));
        await using var prefixed = AzuriteFixture.Storage(Settings(container, change: s => s[AzureBlobSettings.PrefixSetting] = "site-a/laganor/"));
        await root.PutAsync("outside/x", new MemoryStream([9]), cancellationToken: Token);

        await prefixed.PutAsync("erp/db/x", new MemoryStream([1]), cancellationToken: Token);

        Assert.Equal(["erp/db/x"], (await ListAsync(prefixed, "")).Select(o => o.Key));
        Assert.Equal(["outside/x", "site-a/laganor/erp/db/x"], (await ListAsync(root, "")).Select(o => o.Key).Order(StringComparer.Ordinal));
        Assert.Equal([1], await ReadAsync(root, "site-a/laganor/erp/db/x"));
        Assert.Null(await prefixed.StatAsync("outside/x", Token));
        Assert.True(await prefixed.DeleteAsync("erp/db/x", Token));
        Assert.Equal(["outside/x"], (await ListAsync(root, "")).Select(o => o.Key));
    }

    [Fact]
    public async Task RangedReadsWorkAcrossBlockAndBufferBoundaries()
    {
        var container = await azurite.CreateContainerAsync();
        await using var storage = AzuriteFixture.Storage(Settings(container));
        var data = TestData.Bytes((9 * 1024 * 1024) + 17, seed: 8);
        await storage.PutAsync("big", new NonSeekableStream(data, maxRead: 1 << 20), cancellationToken: Token);

        foreach (var offset in new long[] { 1, SmallBlock - 1, SmallBlock, (4 * 1024 * 1024) - 3, data.Length - 1 })
        {
            var stream = await storage.OpenReadAsync("big", offset, Token);
            await using (stream)
            {
                Assert.Equal(data[(int)offset..], await TestData.ReadAllAsync(stream, Token));
            }
        }
    }

    [Fact]
    public async Task ListingFollowsContinuationTokens()
    {
        var container = await azurite.CreateContainerAsync();
        var recorder = new FaultPolicy(_ => null);
        await using var storage = AzuriteFixture.Storage(Settings(container), policy: recorder);
        storage.ListPageSize = 7;
        var expected = Enumerable.Range(0, 30).Select(i => $"list/{i:D2}").ToList();
        foreach (var key in expected)
        {
            await storage.PutAsync(key, new MemoryStream([1]), cancellationToken: Token);
        }

        await storage.PutAsync("other/x", new MemoryStream([1]), cancellationToken: Token);

        var listed = await ListAsync(storage, "list/");

        Assert.Equal(expected, listed.Select(o => o.Key).Order(StringComparer.Ordinal));
        Assert.Equal(5, recorder.Requests.Count(r => r.Query("comp") == "list"));
        Assert.Contains(recorder.Requests, r => r.Query("marker").Length > 0);
    }

    [Fact]
    public async Task ArchivedDataCannotBeReadButItsManifestCan()
    {
        var container = await azurite.CreateContainerAsync();
        await using var storage = AzuriteFixture.Storage(Settings(container, change: s => s[AzureBlobSettings.AccessTierSetting] = "archive"));
        await storage.PutAsync("erp/db/a/full.bak.enc", new MemoryStream([1, 2]), cancellationToken: Token);
        await storage.PutAsync("erp/db/a/manifest.json.enc", new MemoryStream([3, 4]), cancellationToken: Token);

        var ex = await Assert.ThrowsAsync<StorageException>(() => storage.OpenReadAsync("erp/db/a/full.bak.enc", 0, Token));

        Assert.Equal((StorageErrorKind.Permanent, AzureBlobCodes.BlobArchived), (ex.Kind, ex.Code));
        Assert.Equal([3, 4], await ReadAsync(storage, "erp/db/a/manifest.json.enc"));
        var tiers = new Dictionary<string, string?>();
        await foreach (var item in azurite.Admin.GetBlobContainerClient(container).GetBlobsAsync(cancellationToken: Token))
        {
            tiers[item.Name] = item.Properties.AccessTier?.ToString();
        }

        Assert.Equal("Archive", tiers["erp/db/a/full.bak.enc"]);
        Assert.NotEqual("Archive", tiers["erp/db/a/manifest.json.enc"]);
        Assert.Equal(2, (await storage.StatAsync("erp/db/a/full.bak.enc", Token))!.SizeBytes);
    }

    [Theory]
    [InlineData("cool", "Cool")]
    [InlineData("cold", "Cold")]
    public async Task TheConfiguredTierIsApplied(string tier, string expected)
    {
        var container = await azurite.CreateContainerAsync();
        await using var storage = AzuriteFixture.Storage(Settings(container, change: s => s[AzureBlobSettings.AccessTierSetting] = tier));

        await storage.PutAsync("a/b", new MemoryStream([1]), cancellationToken: Token);

        var properties = await azurite.Admin.GetBlobContainerClient(container).GetBlobClient("a/b").GetPropertiesAsync(cancellationToken: Token);
        Assert.Equal(expected, properties.Value.AccessTier);
        Assert.Equal([1], await ReadAsync(storage, "a/b"));
    }

    [Fact]
    public async Task TheProbeReportsWhatItCouldReadAndLeavesNothingBehind()
    {
        var container = await azurite.CreateContainerAsync();
        await using var storage = AzuriteFixture.Storage(Settings(container));

        var probe = await storage.ProbeAsync(Token);

        Assert.True(probe.Succeeded, $"{probe.ErrorCode} {probe.Detail}");
        Assert.Contains("container: exists", probe.Detail, StringComparison.Ordinal);
        Assert.Contains("versioning: off", probe.Detail, StringComparison.Ordinal);
        Assert.Contains("clock skew:", probe.Detail, StringComparison.Ordinal);
        var names = new List<string>();
        await foreach (var item in azurite.Admin.GetBlobContainerClient(container).GetBlobsAsync(cancellationToken: Token))
        {
            names.Add(item.Name);
        }

        Assert.Empty(names);
    }

    [Fact]
    public async Task TheProbeWithASasCannotReadAccountPropertiesButStillSucceeds()
    {
        var container = await azurite.CreateContainerAsync();
        await using var storage = AzuriteFixture.Storage(
            Settings(container, "sas"),
            new TestSecrets().With(AzureBlobClients.SasTokenSecret, AzuriteFixture.ContainerSas(container)));

        var probe = await storage.ProbeAsync(Token);

        Assert.True(probe.Succeeded, $"{probe.ErrorCode} {probe.Detail}");
        Assert.DoesNotContain("sig=", probe.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheProviderIsUsableThroughTheRegistry()
    {
        var container = await azurite.CreateContainerAsync();
        var provider = new AzureBlobStorageProvider(TimeProvider.System);
        var target = new StorageTarget { Id = "azurite", Name = "Azurite", Kind = "azure-blob", Settings = Settings(container) };

        await using var storage = provider.Create(target, AzuriteFixture.SharedKeySecrets());
        await storage.PutAsync("a/b", new MemoryStream([5]), cancellationToken: Token);

        Assert.Empty(provider.Validate(target));
        Assert.Equal(1, (await storage.StatAsync("a/b", Token))!.SizeBytes);
    }

    private System.Text.Json.Nodes.JsonObject Settings(
        string container,
        string authentication = "shared-key",
        Action<System.Text.Json.Nodes.JsonObject>? change = null)
        => azurite.Settings(container, authentication, s =>
        {
            s[AzureBlobSettings.BlockSizeBytesSetting] = SmallBlock;
            if (authentication != "shared-key")
            {
                s.Remove(AzureBlobSettings.AccountNameSetting);
            }

            change?.Invoke(s);
        });

    private static string SignatureOf(string sas)
        => Uri.UnescapeDataString(sas.Split('&').Single(p => p.StartsWith("sig=", StringComparison.Ordinal))[4..]);

    private static async Task<byte[]> ReadAsync(AzureBlobBackupStorage storage, string key)
    {
        var stream = await storage.OpenReadAsync(key, 0, Token);
        await using (stream)
        {
            return await TestData.ReadAllAsync(stream, Token);
        }
    }

    private static async Task<List<StoredObject>> ListAsync(AzureBlobBackupStorage storage, string prefix)
    {
        var items = new List<StoredObject>();
        await foreach (var item in storage.ListAsync(prefix, Token))
        {
            items.Add(item);
        }

        return items;
    }

    private sealed class CorruptingPolicy : HttpPipelinePolicy
    {
        private int _corrupted;

        public int Corrupted => Volatile.Read(ref _corrupted);

        public ConcurrentQueue<int> Statuses { get; } = new();

        public override void Process(HttpMessage message, ReadOnlyMemory<HttpPipelinePolicy> pipeline)
            => ProcessAsync(message, pipeline).AsTask().GetAwaiter().GetResult();

        public override async ValueTask ProcessAsync(HttpMessage message, ReadOnlyMemory<HttpPipelinePolicy> pipeline)
        {
            if (message.Request.Uri.Query.Contains("comp=block&", StringComparison.Ordinal)
                && message.Request.Content is { } content
                && Interlocked.CompareExchange(ref _corrupted, 1, 0) == 0)
            {
                using var buffer = new MemoryStream();
                await content.WriteToAsync(buffer, message.CancellationToken);
                var bytes = buffer.ToArray();
                bytes[bytes.Length / 2] ^= 0x5A;
                message.Request.Content = RequestContent.Create(bytes);
            }

            await ProcessNextAsync(message, pipeline);
            Statuses.Enqueue(message.Response.Status);
        }
    }

    private sealed class FaultPolicy(Func<FaultPolicy.Seen, Exception?> decide) : HttpPipelinePolicy
    {
        private readonly ConcurrentDictionary<string, int> _attempts = new(StringComparer.Ordinal);
        private int _sequence;
        private int _injected;

        public ConcurrentQueue<Seen> Requests { get; } = new();

        public int Injected => Volatile.Read(ref _injected);

        public override void Process(HttpMessage message, ReadOnlyMemory<HttpPipelinePolicy> pipeline)
            => ProcessAsync(message, pipeline).AsTask().GetAwaiter().GetResult();

        public override async ValueTask ProcessAsync(HttpMessage message, ReadOnlyMemory<HttpPipelinePolicy> pipeline)
        {
            var uri = message.Request.Uri.ToUri();
            var attempt = _attempts.AddOrUpdate(uri.PathAndQuery, 1, (_, n) => n + 1);
            var seen = new Seen(uri, Interlocked.Increment(ref _sequence), attempt);
            Requests.Enqueue(seen);
            if (decide(seen) is { } failure)
            {
                Interlocked.Increment(ref _injected);
                throw failure;
            }

            await ProcessNextAsync(message, pipeline);
        }

        public sealed record Seen(Uri Uri, int Sequence, int AttemptOfThisRequest)
        {
            public string Query(string name) => new RecordedRequest("GET", Uri, new Dictionary<string, string>(), []).Query(name);

            public bool Attempt(int sequence) => Sequence == sequence && AttemptOfThisRequest == 1;
        }
    }
}
