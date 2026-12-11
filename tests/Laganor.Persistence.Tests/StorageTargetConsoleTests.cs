using Laganor.Core.Storage;
using Laganor.Persistence.Profiles;
using Laganor.Persistence.Targets;
using Laganor.Storage.Contract;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Laganor.Persistence.Tests;

public sealed class StorageTargetConsoleTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static StorageTarget Target(string id)
    {
        var target = InMemoryStorageProvider.Target(id);
        target.Name = "Target " + id;
        target.Retention = StorageRetentionPolicy.Tiered(7, 5, 12, 0);
        target.BandwidthLimitBytesPerSecond = 40_000_000;
        target.BandwidthWindow = BandwidthWindow.WorkingHours();
        return target;
    }

    [Fact]
    public async Task TieredRetentionAndTheBandwidthWindowRoundTrip()
    {
        await using var database = await TestDatabase.CreateAsync();
        await database.Targets.CreateAsync(Target("nas"), "alice", Ct);

        var loaded = (await database.Targets.GetAsync("nas", Ct))!;
        Assert.True(loaded.Retention!.IsTiered);
        Assert.Equal(7, loaded.Retention.KeepDaily);
        Assert.Equal(5, loaded.Retention.KeepWeekly);
        Assert.Equal(12, loaded.Retention.KeepMonthly);
        Assert.Equal(0, loaded.Retention.KeepYearly);
        Assert.Equal(BandwidthWindow.WorkingHours().Days, loaded.BandwidthWindow!.Days);
        Assert.Equal(new TimeOnly(8, 0), loaded.BandwidthWindow.From);
        Assert.Equal(new TimeOnly(18, 0), loaded.BandwidthWindow.To);
    }

    [Fact]
    public async Task AnOlderRetentionDocumentStillReadsAsTheDayRule()
    {
        await using var database = await TestDatabase.CreateAsync();
        var target = Target("old");
        target.Retention = new StorageRetentionPolicy { Days = 30, KeepLastPerUnit = 3 };
        target.BandwidthWindow = null;
        await database.Targets.CreateAsync(target, cancellationToken: Ct);

        var loaded = (await database.Targets.GetAsync("old", Ct))!;
        Assert.False(loaded.Retention!.IsTiered);
        Assert.Equal(30, loaded.Retention.Days);
        Assert.Null(loaded.BandwidthWindow);
    }

    [Fact]
    public async Task AWindowWithoutALimitOrARuleThatKeepsNothingIsRefused()
    {
        await using var database = await TestDatabase.CreateAsync();
        var window = Target("window");
        window.BandwidthLimitBytesPerSecond = null;
        var nothing = Target("nothing");
        nothing.Retention = StorageRetentionPolicy.Tiered(0, 0, 0, 0);

        var windowError = await Assert.ThrowsAsync<PersistenceValidationException>(() => database.Targets.CreateAsync(window, cancellationToken: Ct));
        var retentionError = await Assert.ThrowsAsync<PersistenceValidationException>(() => database.Targets.CreateAsync(nothing, cancellationToken: Ct));
        Assert.Contains(windowError.Errors, e => e.Field == "bandwidthWindow");
        Assert.Contains(retentionError.Errors, e => e.Field == "retention");
    }

    [Fact]
    public async Task AcknowledgementsAreStoredPerTargetAndGoWithIt()
    {
        await using var database = await TestDatabase.CreateAsync();
        var created = await database.Targets.CreateAsync(Target("nas"), cancellationToken: Ct);
        var store = database.Provider.GetRequiredService<IStorageTargetAcknowledgementStore>();

        await store.AddAsync("nas", [new CheckAcknowledgement("storage.permissions", "s3.permissions-broad")], "alice", TestDatabase.Start, Ct);
        var again = await store.AddAsync("nas", [new CheckAcknowledgement("storage.permissions", "s3.permissions-broad")], "bob", TestDatabase.Start.AddMinutes(1), Ct);

        var stored = Assert.Single(again);
        Assert.Equal("bob", stored.AcknowledgedBy);
        Assert.Equal(2, stored.Version);
        await Assert.ThrowsAsync<PersistenceValidationException>(() => store.AddAsync("nas", [new CheckAcknowledgement("", "x")], "alice", TestDatabase.Start, Ct));

        await database.Targets.DeleteAsync("nas", created.Version, cancellationToken: Ct);
        Assert.Empty(await store.ListAsync("nas", Ct));
    }

    [Fact]
    public async Task TheExportCarriesTheWindowAndTheTiers()
    {
        await using var database = await TestDatabase.CreateAsync();
        await database.Targets.CreateAsync(Target("nas"), cancellationToken: Ct);
        var document = await database.Transfer.ExportAsync(Ct);
        var exported = Assert.Single(document.StorageTargets);
        Assert.Equal(7, exported.Retention!.KeepDaily);
        Assert.Equal(new TimeOnly(18, 0), exported.BandwidthWindow!.To);

        await using var other = await TestDatabase.CreateAsync();
        await other.Transfer.ImportAsync(document, Ct);
        var imported = (await other.Targets.GetAsync("nas", Ct))!;
        Assert.Equal(12, imported.Retention!.KeepMonthly);
        Assert.Equal(5, imported.BandwidthWindow!.Days.Count);
    }
}
