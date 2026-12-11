using System.Security.Cryptography;
using Laganor.Core.Storage;
using Xunit;

namespace Laganor.Storage.Contract;

public abstract class StorageContractTests : IAsyncLifetime
{
    public static readonly TheoryData<string> InvalidKeys = new()
    {
        "/absolute/key",
        "a/" + "/b",
        "a/../b",
        "../escape",
        "a/./b",
        "trailing/",
        "back\\slash",
        "control\u0001char",
        "C:/drive",
        new string('k', StorageKey.MaxLength + 1),
        new string('s', StorageKey.MaxSegmentLength + 1) + "/x",
    };

    private IBackupStorage? _storage;

    protected static CancellationToken Token => TestContext.Current.CancellationToken;

    protected IBackupStorage Storage => _storage ?? throw new InvalidOperationException("The storage was not created.");

    protected virtual int LargeObjectSize => (5 * 1024 * 1024) + 12345;

    public async ValueTask InitializeAsync() => _storage = await CreateStorageAsync();

    public async ValueTask DisposeAsync()
    {
        if (_storage is not null)
        {
            await _storage.DisposeAsync();
        }

        await DisposeStorageAsync();
        GC.SuppressFinalize(this);
    }

    protected abstract Task<IBackupStorage> CreateStorageAsync();

    protected virtual Task DisposeStorageAsync() => Task.CompletedTask;

    [Fact]
    public async Task RoundTripReturnsTheSameBytes()
    {
        var data = TestData.Bytes(100_000);

        var stored = await Storage.PutAsync("contract/round/trip.bin", new MemoryStream(data), cancellationToken: Token);

        Assert.Equal("contract/round/trip.bin", stored.Key);
        Assert.Equal(data.Length, stored.SizeBytes);
        Assert.Equal(data, await ReadAsync("contract/round/trip.bin"));
    }

    [Fact]
    public async Task EmptyObjectRoundTrips()
    {
        var stored = await Storage.PutAsync("contract/empty", new MemoryStream([]), cancellationToken: Token);

        Assert.Equal(0, stored.SizeBytes);
        Assert.Empty(await ReadAsync("contract/empty"));
        Assert.Equal(0, (await Storage.StatAsync("contract/empty", Token))!.SizeBytes);
    }

    [Fact]
    public async Task ObjectLargerThanSeveralChunksRoundTrips()
    {
        var data = TestData.Bytes(LargeObjectSize, seed: 7);

        var stored = await Storage.PutAsync("contract/large.bin", new NonSeekableStream(data, maxRead: 1 << 20), cancellationToken: Token);

        Assert.Equal(data.Length, stored.SizeBytes);
        Assert.Equal(SHA256.HashData(data), SHA256.HashData(await ReadAsync("contract/large.bin")));
    }

    [Fact]
    public async Task NonSeekableSourceOfUnknownLengthIsAccepted()
    {
        var data = TestData.Bytes(300_001, seed: 3);
        var source = new NonSeekableStream(data, maxRead: 4097);

        await Storage.PutAsync("contract/non-seekable", source, cancellationToken: Token);

        Assert.Equal(data.Length, source.BytesRead);
        Assert.Equal(data, await ReadAsync("contract/non-seekable"));
    }

    [Fact]
    public async Task CancelledPutLeavesNothingVisible()
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var source = new NonSeekableStream(TestData.Bytes(2_000_000), maxRead: 65536, failAfter: 500_000, onFailPoint: cts.Cancel);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Storage.PutAsync("contract/cancelled", source, cancellationToken: cts.Token));

        Assert.Null(await Storage.StatAsync("contract/cancelled", Token));
        Assert.Empty(await ListAsync("contract/"));
    }

    [Fact]
    public async Task FailedPutLeavesNothingVisible()
    {
        var source = new NonSeekableStream(TestData.Bytes(1_000_000), maxRead: 65536, failAfter: 300_000, failure: new IOException("source broke"));

        await Assert.ThrowsAnyAsync<Exception>(() => Storage.PutAsync("contract/failed", source, cancellationToken: Token));

        Assert.Null(await Storage.StatAsync("contract/failed", Token));
        Assert.Empty(await ListAsync("contract/"));
    }

    [Fact]
    public async Task FailedOverwriteKeepsThePreviousObject()
    {
        var first = TestData.Bytes(10_000, seed: 11);
        await Storage.PutAsync("contract/keep", new MemoryStream(first), cancellationToken: Token);
        var broken = new NonSeekableStream(TestData.Bytes(500_000, seed: 12), maxRead: 65536, failAfter: 200_000, failure: new IOException("source broke"));

        await Assert.ThrowsAnyAsync<Exception>(() => Storage.PutAsync("contract/keep", broken, cancellationToken: Token));

        Assert.Equal(first, await ReadAsync("contract/keep"));
        Assert.Single(await ListAsync("contract/"));
    }

    [Fact]
    public async Task OverwriteReplacesTheObject()
    {
        await Storage.PutAsync("contract/overwrite", new MemoryStream(TestData.Bytes(5000, seed: 1)), cancellationToken: Token);
        var second = TestData.Bytes(123, seed: 2);

        var stored = await Storage.PutAsync("contract/overwrite", new MemoryStream(second), cancellationToken: Token);

        Assert.Equal(second.Length, stored.SizeBytes);
        Assert.Equal(second, await ReadAsync("contract/overwrite"));
    }

    [Fact]
    public async Task ListReturnsExactlyTheObjectsWithThePrefix()
    {
        var expected = new List<string>();
        for (var i = 0; i < 60; i++)
        {
            var key = $"list/a/{i:D3}/object.bin";
            expected.Add(key);
            await Storage.PutAsync(key, new MemoryStream([(byte)i]), cancellationToken: Token);
        }

        for (var i = 0; i < 15; i++)
        {
            await Storage.PutAsync($"list/ab/{i:D3}", new MemoryStream([1]), cancellationToken: Token);
            await Storage.PutAsync($"other/{i:D3}", new MemoryStream([2]), cancellationToken: Token);
        }

        var underA = await ListAsync("list/a/");
        var startsWithA = await ListAsync("list/a");
        var everything = await ListAsync("");

        Assert.Equal(expected.Order(StringComparer.Ordinal), underA.Select(o => o.Key).Order(StringComparer.Ordinal));
        Assert.All(underA, o => Assert.Equal(1, o.SizeBytes));
        Assert.Equal(75, startsWithA.Count);
        Assert.Equal(90, everything.Count);
        Assert.Empty(await ListAsync("missing/"));
    }

    [Fact]
    public async Task DeleteReportsWhetherTheObjectExisted()
    {
        await Storage.PutAsync("contract/delete/me", new MemoryStream([1, 2, 3]), cancellationToken: Token);

        Assert.True(await Storage.DeleteAsync("contract/delete/me", Token));
        Assert.False(await Storage.DeleteAsync("contract/delete/me", Token));
        Assert.False(await Storage.DeleteAsync("contract/never/existed", Token));
        Assert.Null(await Storage.StatAsync("contract/delete/me", Token));
    }

    [Fact]
    public async Task ReadingAMissingObjectIsNotFound()
    {
        var ex = await Assert.ThrowsAsync<StorageException>(() => Storage.OpenReadAsync("contract/missing", 0, Token));

        Assert.Equal(StorageErrorKind.NotFound, ex.Kind);
        Assert.Null(await Storage.StatAsync("contract/missing", Token));
    }

    [Theory]
    [MemberData(nameof(InvalidKeys))]
    public async Task InvalidKeysAreRejected(string key)
    {
        var put = await Assert.ThrowsAsync<StorageException>(() => Storage.PutAsync(key, new MemoryStream([1]), cancellationToken: Token));
        var read = await Assert.ThrowsAsync<StorageException>(() => Storage.OpenReadAsync(key, 0, Token));
        var stat = await Assert.ThrowsAsync<StorageException>(() => Storage.StatAsync(key, Token));
        var delete = await Assert.ThrowsAsync<StorageException>(() => Storage.DeleteAsync(key, Token));

        Assert.All([put, read, stat, delete], ex =>
        {
            Assert.Equal(StorageErrorCodes.InvalidKey, ex.Code);
            Assert.Equal(StorageErrorKind.Permanent, ex.Kind);
        });
        Assert.Empty(await ListAsync(""));
    }

    [Fact]
    public async Task ConcurrentPutsAllLand()
    {
        var payloads = Enumerable.Range(0, 16).Select(i => TestData.Bytes(50_000 + i, seed: i)).ToList();

        await Task.WhenAll(payloads.Select((data, i) =>
            Storage.PutAsync($"concurrent/{i:D2}", new NonSeekableStream(data, maxRead: 8192), cancellationToken: Token)));

        for (var i = 0; i < payloads.Count; i++)
        {
            Assert.Equal(payloads[i], await ReadAsync($"concurrent/{i:D2}"));
        }
    }

    [Fact]
    public async Task ConcurrentPutsToOneKeyLeaveOneCompleteVersion()
    {
        var payloads = Enumerable.Range(0, 8).Select(i => TestData.Bytes(200_000, seed: 100 + i)).ToList();

        var puts = payloads.Select(data =>
            Storage.PutAsync("concurrent/same", new NonSeekableStream(data, maxRead: 16384), cancellationToken: Token)).ToList();
        try
        {
            await Task.WhenAll(puts);
        }
        catch (StorageException)
        {
        }

        Assert.Contains(puts, p => p.IsCompletedSuccessfully);
        Assert.All(puts.Where(p => p.IsFaulted), p => Assert.IsType<StorageException>(p.Exception!.InnerException));
        var stored = await ReadAsync("concurrent/same");
        Assert.Contains(payloads, p => p.AsSpan().SequenceEqual(stored));
        Assert.Single(await ListAsync("concurrent/"));
    }

    [Fact]
    public async Task RangedReadStartsAtTheOffsetWhereSupported()
    {
        if (!Storage.Capabilities.SupportsRangedReads)
        {
            Assert.Skip("This provider does not declare ranged reads.");
        }

        var data = TestData.Bytes(100_000, seed: 5);
        await Storage.PutAsync("contract/range", new MemoryStream(data), cancellationToken: Token);

        var stream = await Storage.OpenReadAsync("contract/range", 99_000, Token);
        await using (stream)
        {
            Assert.Equal(data[99_000..], await TestData.ReadAllAsync(stream, Token));
        }

        var beyond = await Storage.OpenReadAsync("contract/range", 200_000, Token);
        await using (beyond)
        {
            Assert.Empty(await TestData.ReadAllAsync(beyond, Token));
        }
    }

    [Fact]
    public async Task DeclaredChecksumMatchesTheContent()
    {
        if (!Storage.Capabilities.ReportsChecksum)
        {
            Assert.Skip("This provider does not report checksums.");
        }

        var data = TestData.Bytes(70_000, seed: 9);

        var stored = await Storage.PutAsync("contract/checksum", new MemoryStream(data), cancellationToken: Token);

        Assert.NotNull(stored.Checksum);
        Assert.Equal(Storage.Capabilities.ChecksumAlgorithm, stored.Checksum.Algorithm);
        Assert.Equal(Convert.ToHexString(SHA256.HashData(data)), stored.Checksum.Value, ignoreCase: true);
    }

    [Fact]
    public async Task ProbeSucceedsAndLeavesNothingBehind()
    {
        var result = await Storage.ProbeAsync(Token);

        Assert.True(result.Succeeded, $"probe failed: {result.ErrorCode} {result.Detail}");
        Assert.Empty(await ListAsync(""));
    }

    [Fact]
    public async Task StatReportsTheSize()
    {
        await Storage.PutAsync("contract/stat", new MemoryStream(TestData.Bytes(4321)), cancellationToken: Token);

        var stat = await Storage.StatAsync("contract/stat", Token);

        Assert.NotNull(stat);
        Assert.Equal("contract/stat", stat.Key);
        Assert.Equal(4321, stat.SizeBytes);
    }

    protected async Task<byte[]> ReadAsync(string key)
    {
        var stream = await Storage.OpenReadAsync(key, 0, Token);
        await using (stream)
        {
            return await TestData.ReadAllAsync(stream, Token);
        }
    }

    protected async Task<List<StoredObject>> ListAsync(string prefix)
    {
        var items = new List<StoredObject>();
        await foreach (var item in Storage.ListAsync(prefix, Token))
        {
            items.Add(item);
        }

        return items;
    }
}
