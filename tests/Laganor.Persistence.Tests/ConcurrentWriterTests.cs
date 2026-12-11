using System.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Laganor.Persistence.Tests;

public sealed class ConcurrentWriterTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task ASecondWriterWaitsForTheFirstWithinTheBusyTimeout()
    {
        await using var database = await TestDatabase.CreateAsync(busyTimeout: TimeSpan.FromSeconds(10));
        await using var holder = database.CreateContext();
        var transaction = await holder.Database.BeginTransactionAsync(Ct);
        await holder.Database.ExecuteSqlRawAsync("UPDATE settings SET version = version WHERE 0", Ct);

        var watch = Stopwatch.StartNew();
        var write = Task.Run(() => Samples.SaveProfileAsync(database, "erp"), Ct);
        await Task.Delay(TimeSpan.FromMilliseconds(600), Ct);
        Assert.False(write.IsCompleted);
        await transaction.CommitAsync(Ct);
        await transaction.DisposeAsync();
        var stored = await write;

        Assert.Equal(1, stored.Version);
        Assert.True(watch.Elapsed >= TimeSpan.FromMilliseconds(500), watch.Elapsed.ToString());
    }

    [Fact]
    public async Task ABeginTransactionTakesTheWriteLockImmediately()
    {
        await using var database = await TestDatabase.CreateAsync(busyTimeout: TimeSpan.FromSeconds(1));
        await using var holder = database.CreateContext();
        await using var transaction = await holder.Database.BeginTransactionAsync(Ct);

        var ex = await Assert.ThrowsAsync<PersistenceException>(() => Samples.SaveProfileAsync(database, "erp"));

        Assert.Equal(PersistenceErrors.DatabaseBusy, ex.Code);
    }

    [Fact]
    public async Task AWriterBlockedLongerThanTheBusyTimeoutGetsATypedError()
    {
        await using var database = await TestDatabase.CreateAsync(busyTimeout: TimeSpan.FromSeconds(1));
        await using var holder = database.CreateContext();
        await using var transaction = await holder.Database.BeginTransactionAsync(Ct);
        await holder.Database.ExecuteSqlRawAsync("UPDATE settings SET version = version WHERE 0", Ct);

        var watch = Stopwatch.StartNew();
        var ex = await Assert.ThrowsAsync<PersistenceException>(() => database.History.AppendAsync(Samples.Run("erp", TestDatabase.Start), Ct));

        Assert.Equal(PersistenceErrors.DatabaseBusy, ex.Code);
        Assert.True(watch.Elapsed >= TimeSpan.FromMilliseconds(900), watch.Elapsed.ToString());
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(8), watch.Elapsed.ToString());
    }

    [Fact]
    public async Task ReadersAreNotBlockedByAWriterInWalMode()
    {
        await using var database = await TestDatabase.CreateAsync(busyTimeout: TimeSpan.FromSeconds(1));
        await Samples.SaveProfileAsync(database, "erp");
        await using var holder = database.CreateContext();
        await using var transaction = await holder.Database.BeginTransactionAsync(Ct);
        await holder.Database.ExecuteSqlRawAsync("UPDATE server_profiles SET name = 'pending' WHERE id = 'erp'", Ct);

        var read = await database.Profiles.GetAsync("erp", Ct);

        Assert.Equal("Server erp", read!.Profile.Name);
    }

    [Fact]
    public async Task ManyWritersFromTwoProvidersAllSucceed()
    {
        await using var first = await TestDatabase.CreateAsync(busyTimeout: TimeSpan.FromSeconds(30));
        await using var second = first.Reopen(TimeSpan.FromSeconds(30));

        await Task.WhenAll(Enumerable.Range(0, 30).Select(i =>
            (i % 2 == 0 ? first.History : second.History).AppendAsync(Samples.Run($"s{i % 3}", TestDatabase.Start.AddMinutes(i)), Ct)));

        Assert.Equal(30, first.Scalar("SELECT COUNT(*) FROM backup_runs"));
    }
}
