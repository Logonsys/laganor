using Laganor.Core.Storage;
using Laganor.Storage.Contract;
using Xunit;

namespace Laganor.Core.Tests.Storage;

public sealed class ReliabilityTests
{
    private static readonly DateTimeOffset _start = new(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static async Task SettleAsync(Task task, TestTimeProvider time, TimeSpan step, int maxSteps)
    {
        for (var i = 0; i < maxSteps && !task.IsCompleted; i++)
        {
            await Task.Delay(5, Token);
            if (!task.IsCompleted)
            {
                time.Advance(step);
            }
        }

        await task.WaitAsync(TimeSpan.FromSeconds(30), Token);
    }

    [Fact]
    public async Task TheTokenBucketAllowsTheBurstAtOnceAndThenTheRate()
    {
        var time = new TestTimeProvider(_start);
        var bucket = new TokenBucket(1000, time);

        await bucket.ConsumeAsync(1000, Token);
        var waiting = bucket.ConsumeAsync(500, Token).AsTask();
        await Task.Delay(50, Token);

        Assert.False(waiting.IsCompleted);
        time.Advance(TimeSpan.FromMilliseconds(499));
        await Task.Delay(50, Token);
        Assert.False(waiting.IsCompleted);
        time.Advance(TimeSpan.FromMilliseconds(2));
        await waiting.WaitAsync(TimeSpan.FromSeconds(10), Token);
    }

    [Fact]
    public async Task TheTokenBucketLimitsLargeTransfersToTheRate()
    {
        var time = new TestTimeProvider(_start);
        var bucket = new TokenBucket(2048, time);
        var started = time.GetTimestamp();

        await SettleAsync(bucket.ConsumeAsync(2048 * 6, Token).AsTask(), time, TimeSpan.FromMilliseconds(250), 200);

        var elapsed = time.GetElapsedTime(started);
        Assert.InRange(elapsed, TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(5.5));
    }

    [Fact]
    public async Task TheTokenBucketHonoursCancellation()
    {
        var time = new TestTimeProvider(_start);
        var bucket = new TokenBucket(1024, time);
        await bucket.ConsumeAsync(1024, Token);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(Token);

        var waiting = bucket.ConsumeAsync(1024, cts.Token).AsTask();
        await cts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);
    }

    [Fact]
    public async Task AThrottledTransferStreamReadsAtTheConfiguredRate()
    {
        var time = new TestTimeProvider(_start);
        var data = TestData.Bytes(10_000);
        var stream = new TransferReadStream(new MemoryStream(data), throttle: new TokenBucket(2000, time));

        var copy = TestData.ReadAllAsync(stream, Token);
        await SettleAsync(copy, time, TimeSpan.FromMilliseconds(100), 500);

        Assert.Equal(data, await copy);
        Assert.InRange(time.GetElapsedTime(0), TimeSpan.FromSeconds(3.9), TimeSpan.FromSeconds(4.5));
        Assert.Equal(10_000, stream.BytesRead);
    }

    [Fact]
    public async Task TransientFailuresAreRetriedWithExponentialBackoffDrivenByTheClock()
    {
        var time = new TestTimeProvider(_start);
        var options = new StorageRetryOptions { MaxAttempts = 4, InitialDelay = TimeSpan.FromSeconds(10), MaxDelay = TimeSpan.FromSeconds(25) };
        var attempts = new List<TimeSpan>();
        var delays = new List<TimeSpan>();

        var operation = StorageRetry.ExecuteAsync(
            (attempt, _) =>
            {
                attempts.Add(time.GetElapsedTime(0));
                return attempt < 4 ? Task.FromException<int>(StorageFaults.Transient()) : Task.FromResult(attempt);
            },
            options,
            time,
            () => 1,
            retry => delays.Add(retry.Delay),
            Token);
        await SettleAsync(operation, time, TimeSpan.FromSeconds(1), 200);

        Assert.Equal(4, await operation);
        Assert.Equal([TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(20), TimeSpan.FromSeconds(25)], delays);
        Assert.Equal(TimeSpan.Zero, attempts[0]);
        Assert.InRange(attempts[^1], TimeSpan.FromSeconds(55), TimeSpan.FromSeconds(58));
    }

    [Fact]
    public async Task PermanentFailuresAreNotRetried()
    {
        var calls = 0;

        var ex = await Assert.ThrowsAsync<StorageException>(() => StorageRetry.ExecuteAsync<int>(
            (_, _) =>
            {
                calls++;
                throw StorageFaults.Permanent();
            },
            new StorageRetryOptions { MaxAttempts = 5, InitialDelay = TimeSpan.Zero },
            TimeProvider.System,
            () => 0,
            null,
            Token));

        Assert.Equal(1, calls);
        Assert.Equal(StorageErrorKind.Permanent, ex.Kind);
    }

    [Fact]
    public async Task RetriesAreBoundedAndTheLastErrorIsKept()
    {
        var calls = 0;

        var ex = await Assert.ThrowsAsync<IOException>(() => StorageRetry.ExecuteAsync<int>(
            (_, _) => throw new IOException($"attempt {++calls}"),
            new StorageRetryOptions { MaxAttempts = 3, InitialDelay = TimeSpan.Zero, MaxDelay = TimeSpan.Zero },
            TimeProvider.System,
            () => 0,
            null,
            Token));

        Assert.Equal(3, calls);
        Assert.Equal("attempt 3", ex.Message);
    }

    [Fact]
    public async Task CancellationStopsWaitingForTheNextAttempt()
    {
        var time = new TestTimeProvider(_start);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(Token);

        var operation = StorageRetry.ExecuteAsync<int>(
            (_, _) => throw new IOException("down"),
            new StorageRetryOptions { MaxAttempts = 5, InitialDelay = TimeSpan.FromMinutes(1), MaxDelay = TimeSpan.FromMinutes(1) },
            time,
            () => 0,
            null,
            cts.Token);
        await Task.Delay(20, Token);
        await cts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => operation);
    }

    [Theory]
    [InlineData(2, 0.0, 1000)]
    [InlineData(2, 1.0, 2000)]
    [InlineData(3, 1.0, 4000)]
    [InlineData(10, 1.0, 30000)]
    public void BackoffDelaysAreJitteredBetweenHalfAndTheFullStep(int attempt, double jitter, int expectedMs)
    {
        var options = new StorageRetryOptions { InitialDelay = TimeSpan.FromSeconds(2), MaxDelay = TimeSpan.FromSeconds(30) };

        Assert.Equal(TimeSpan.FromMilliseconds(expectedMs), options.DelayBefore(attempt, jitter));
    }
}
