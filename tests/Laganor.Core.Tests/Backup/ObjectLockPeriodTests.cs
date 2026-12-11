using Laganor.Core.Backup;
using Laganor.Core.Configuration;
using Laganor.Core.Engines;
using Laganor.Core.Storage;
using Laganor.Core.Tests.Fakes;
using Laganor.Storage.Contract;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Laganor.Core.Tests.Backup;

public sealed class ObjectLockPeriodTests : IDisposable
{
    private readonly StorageHarness _h = new();

    public ObjectLockPeriodTests()
    {
        _h.Engine.Databases.Add(FakeEngine.User("Sales"));
        _h.AddTarget("vault");
    }

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public void Dispose() => _h.Dispose();

    [Fact]
    public async Task ATargetWithALockPeriodLocksTheDataObjectAndTheManifestAndTheCatalogRecordsTheDate()
    {
        var memory = new InMemoryStorageProvider(
            _h.Time,
            InMemoryStorageProvider.DefaultCapabilities with { ObjectLockPeriod = TimeSpan.FromDays(30) });

        var report = await Orchestrator(memory).RunAsync(_h.Server, cancellationToken: Token);

        Assert.False(report.AnyFailed, report.FailureDetail);
        var expected = StorageHarness.Start.AddDays(30);
        var copy = Assert.Single(_h.Catalog.Copies);
        Assert.Equal(expected, copy.RetainUntilUtc);
        var bucket = memory.Bucket("vault");
        Assert.Equal(2, bucket.Count);
        Assert.All(bucket.Keys, key => Assert.Equal(expected, bucket.Find(key)!.RetainUntilUtc));
    }

    [Fact]
    public async Task WithoutALockPeriodNothingIsLockedAndNoDateIsRecorded()
    {
        var memory = new InMemoryStorageProvider(_h.Time);

        await Orchestrator(memory).RunAsync(_h.Server, cancellationToken: Token);

        Assert.Null(Assert.Single(_h.Catalog.Copies).RetainUntilUtc);
        var bucket = memory.Bucket("vault");
        Assert.All(bucket.Keys, key => Assert.Null(bucket.Find(key)!.RetainUntilUtc));
    }

    private BackupOrchestrator Orchestrator(InMemoryStorageProvider memory)
        => new(
            new StaticOptionsMonitor<LaganorOptions>(_h.Options),
            new DatabaseEngineRegistry([_h.Engine]),
            _h.Encryptor,
            _h.Targets,
            new StorageProviderRegistry([memory], _h.Secrets),
            _h.Catalog,
            _h.Retention,
            _h.Notifier,
            _h.History,
            new FileRunLock(_h.Paths),
            _h.Audit,
            new UploadThrottles(new StaticOptionsMonitor<LaganorOptions>(_h.Options), _h.Time),
            _h.Paths,
            _h.Time,
            NullLogger<BackupOrchestrator>.Instance)
        {
            Jitter = () => 0,
        };
}
