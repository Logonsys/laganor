using System.Collections.Concurrent;
using System.Security.Cryptography;
using Laganor.Core.Storage;
using Laganor.Storage.Contract;
using Xunit;

namespace Laganor.Storage.AzureBlob.Tests;

public sealed class BlockUploaderTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task BlocksReassembleToTheSourceInOrderWithUniqueEqualLengthIds()
    {
        var data = TestData.Bytes(1_000_003, seed: 4);
        var stager = new RecordingStager();
        var uploader = new BlockUploader(stager, 64 * 1024, 4, TimeProvider.System);

        var result = await uploader.UploadAsync(new NonSeekableStream(data, maxRead: 7000), Token);

        Assert.Equal(16, result.BlockIds.Count);
        Assert.Equal(result.BlockIds.Count, result.BlockIds.Distinct(StringComparer.Ordinal).Count());
        Assert.Single(result.BlockIds.Select(id => id.Length).Distinct());
        Assert.Equal(data, result.BlockIds.SelectMany(id => stager.Blocks[id]).ToArray());
        Assert.Equal(data.Length, result.Length);
        Assert.Equal(SHA256.HashData(data), result.Sha256);
    }

    [Fact]
    public async Task TwoUploadsOfTheSameDataUseDifferentBlockIds()
    {
        var first = await new BlockUploader(new RecordingStager(), 1024, 1, TimeProvider.System).UploadAsync(new MemoryStream(new byte[10]), Token);
        var second = await new BlockUploader(new RecordingStager(), 1024, 1, TimeProvider.System).UploadAsync(new MemoryStream(new byte[10]), Token);

        Assert.NotEqual(first.BlockIds[0], second.BlockIds[0]);
    }

    [Fact]
    public async Task AnEmptyStreamHasNoBlocks()
    {
        var stager = new RecordingStager();

        var result = await new BlockUploader(stager, 1024, 2, TimeProvider.System).UploadAsync(new MemoryStream([]), Token);

        Assert.Empty(result.BlockIds);
        Assert.Empty(stager.Blocks);
        Assert.Equal(0, result.Length);
        Assert.Equal(SHA256.HashData([]), result.Sha256);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    [InlineData(8)]
    public async Task MemoryStaysWithinBlockSizeTimesConcurrency(int concurrency)
    {
        const int blockSize = 32 * 1024;
        var stager = new RecordingStager { Delay = TimeSpan.FromMilliseconds(15) };
        var uploader = new BlockUploader(stager, blockSize, concurrency, TimeProvider.System);

        await uploader.UploadAsync(new NonSeekableStream(TestData.Bytes(blockSize * 30), maxRead: 5000), Token);

        Assert.Equal((long)blockSize * concurrency, uploader.PeakBufferedBytes);
        Assert.Equal(concurrency, stager.PeakConcurrency);
    }

    [Fact]
    public async Task ATransientBlockFailureIsRetriedAFewTimes()
    {
        var time = new TestTimeProvider(DateTimeOffset.UnixEpoch);
        var stager = new RecordingStager { FailFirst = 2, Failure = () => new StorageException(StorageErrorKind.Transient, "storage.unavailable", "busy") };
        var data = TestData.Bytes(5000);

        var result = await Mock.PumpAsync(time, new BlockUploader(stager, 4096, 2, time).UploadAsync(new MemoryStream(data), Token));

        Assert.Equal(data, result.BlockIds.SelectMany(id => stager.Blocks[id]).ToArray());
        Assert.Equal(4, stager.Attempts);
    }

    [Fact]
    public async Task APersistentTransientFailureGivesUpAfterTheBoundedAttempts()
    {
        var time = new TestTimeProvider(DateTimeOffset.UnixEpoch);
        var stager = new RecordingStager { FailFirst = int.MaxValue, Failure = () => new StorageException(StorageErrorKind.Transient, "storage.unavailable", "busy") };

        var ex = await Assert.ThrowsAsync<StorageException>(
            () => Mock.PumpAsync(time, new BlockUploader(stager, 4096, 1, time).UploadAsync(new MemoryStream(new byte[100]), Token)));

        Assert.True(ex.IsTransient);
        Assert.Equal(BlockUploader.MaxBlockAttempts, stager.Attempts);
    }

    [Fact]
    public async Task APermanentFailureIsNotRetriedAndStopsTheUpload()
    {
        var stager = new RecordingStager { FailFirst = 1, Failure = () => new StorageException(StorageErrorKind.Permanent, "azure-blob.container-not-found", "gone") };
        var source = new NonSeekableStream(TestData.Bytes(1024 * 100), maxRead: 1024);

        var ex = await Assert.ThrowsAsync<StorageException>(
            () => new BlockUploader(stager, 1024, 1, TimeProvider.System).UploadAsync(source, Token));

        Assert.Equal("azure-blob.container-not-found", ex.Code);
        Assert.Equal(1, stager.Attempts);
        Assert.True(source.BytesRead < 1024 * 100);
    }

    [Fact]
    public async Task ASourceFailureIsReportedAndInFlightBlocksAreAbandoned()
    {
        var stager = new RecordingStager { Delay = TimeSpan.FromMilliseconds(20) };
        var source = new NonSeekableStream(TestData.Bytes(100_000), maxRead: 1000, failAfter: 50_000, failure: new IOException("source broke"));

        var ex = await Assert.ThrowsAsync<IOException>(() => new BlockUploader(stager, 4096, 3, TimeProvider.System).UploadAsync(source, Token));

        Assert.Equal("source broke", ex.Message);
        Assert.Equal(0, stager.InFlight);
    }

    [Fact]
    public async Task CancellationStopsTheUpload()
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var stager = new RecordingStager { Delay = TimeSpan.FromMilliseconds(5) };
        var source = new NonSeekableStream(TestData.Bytes(200_000), maxRead: 1000, failAfter: 60_000, onFailPoint: cts.Cancel);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => new BlockUploader(stager, 4096, 2, TimeProvider.System).UploadAsync(source, cts.Token));

        Assert.Equal(0, stager.InFlight);
    }

    [Fact]
    public async Task AStreamThatNeedsMoreThanFiftyThousandBlocksIsRefused()
    {
        var capacity = BlockPlan.Capacity(1);
        var stager = new RecordingStager { Keep = false };

        var ex = await Assert.ThrowsAsync<StorageException>(
            () => new BlockUploader(stager, 1, 8, TimeProvider.System).UploadAsync(new MemoryStream(new byte[capacity + 1]), Token));

        Assert.Equal(StorageErrorCodes.ObjectTooLarge, ex.Code);
        Assert.Equal(StorageErrorKind.Permanent, ex.Kind);
    }

    [Fact]
    public async Task AStreamOfExactlyTheCapacityFits()
    {
        var capacity = BlockPlan.Capacity(1);
        var stager = new RecordingStager { Keep = false };

        var result = await new BlockUploader(stager, 1, 8, TimeProvider.System).UploadAsync(new MemoryStream(new byte[capacity]), Token);

        Assert.Equal(BlockPlan.MaxBlocks, result.BlockIds.Count);
        Assert.Equal(capacity, result.Length);
    }

    private sealed class RecordingStager : IBlockStager
    {
        private int _inFlight;
        private int _peak;
        private int _attempts;

        public ConcurrentDictionary<string, byte[]> Blocks { get; } = new(StringComparer.Ordinal);

        public TimeSpan Delay { get; init; }

        public int FailFirst { get; init; }

        public Func<Exception>? Failure { get; init; }

        public bool Keep { get; init; } = true;

        public int PeakConcurrency => Volatile.Read(ref _peak);

        public int InFlight => Volatile.Read(ref _inFlight);

        public int Attempts => Volatile.Read(ref _attempts);

        public async Task StageAsync(string blockId, ReadOnlyMemory<byte> block, CancellationToken cancellationToken)
        {
            var now = Interlocked.Increment(ref _inFlight);
            try
            {
                var peak = Volatile.Read(ref _peak);
                while (now > peak && Interlocked.CompareExchange(ref _peak, now, peak) != peak)
                {
                    peak = Volatile.Read(ref _peak);
                }

                var attempt = Interlocked.Increment(ref _attempts);
                if (Delay > TimeSpan.Zero)
                {
                    await Task.Delay(Delay, cancellationToken);
                }

                if (attempt <= FailFirst && Failure is not null)
                {
                    throw Failure();
                }

                if (Keep)
                {
                    Blocks[blockId] = block.ToArray();
                }
            }
            finally
            {
                Interlocked.Decrement(ref _inFlight);
            }
        }
    }
}
