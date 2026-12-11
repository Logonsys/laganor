using System.Collections.Concurrent;
using Laganor.Core.Backup;
using Laganor.Core.Restore;
using Laganor.Core.Storage;
using Laganor.Core.Tests.Fakes;
using Laganor.Storage.Contract;
using Xunit;

namespace Laganor.Core.Tests.Backup;

[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class ProcessEnvironmentGroup
{
    public const string Name = "ProcessEnvironment";
}

[Collection(ProcessEnvironmentGroup.Name)]
public sealed class PipelineDiskUsageTests : IDisposable
{
    private static readonly string[] _temporaryVariables = ["TMP", "TEMP", "TMPDIR"];

    private readonly StorageHarness _h = new();
    private readonly Dictionary<string, string?> _savedVariables = [];
    private readonly string _watchedTemp;

    public PipelineDiskUsageTests()
    {
        _h.Engine.Databases.AddRange([FakeEngine.User("Sales"), FakeEngine.User("Hr")]);
        _h.Engine.Payload = TestData.Bytes(300_000);
        _h.AddTarget("primary");
        _h.AddTarget("secondary");
        _watchedTemp = Path.Combine(_h.Temp.Path, "tmp");
        Directory.CreateDirectory(_watchedTemp);
        Directory.CreateDirectory(_h.StagingDirectory);
        foreach (var name in _temporaryVariables)
        {
            _savedVariables[name] = Environment.GetEnvironmentVariable(name);
            Environment.SetEnvironmentVariable(name, _watchedTemp + Path.DirectorySeparatorChar);
        }
    }

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public void Dispose()
    {
        foreach (var (name, value) in _savedVariables)
        {
            Environment.SetEnvironmentVariable(name, value);
        }

        _h.Dispose();
    }

    [Fact]
    public async Task BackupAndRestoreWriteNoCiphertextToLocalDisk()
    {
        Assert.StartsWith(_watchedTemp, Path.GetTempPath(), StringComparison.Ordinal);
        var stagingEvents = new ConcurrentQueue<string>();
        var tempEvents = new ConcurrentQueue<string>();
        using var stagingWatcher = Watch(_h.StagingDirectory, stagingEvents);
        using var tempWatcher = Watch(_watchedTemp, tempEvents);

        var report = await _h.BackUpAsync(Token);
        var sales = report.Results.Single(r => r.Database == "Sales");
        var restored = await _h.CreateRestore().RestoreAsync(
            new RestoreRequest { SourceServer = _h.Server, ArtifactId = sales.ArtifactId!, Verify = false },
            cancellationToken: Token);
        await Task.Delay(500, Token);

        Assert.False(report.AnyFailed);
        Assert.All(report.Results, r => Assert.Equal(2, r.Copies.Count));
        Assert.Equal(_h.Engine.Payload, await File.ReadAllBytesAsync(restored.BackupPath, Token));
        var stagingNames = stagingEvents.Select(Path.GetFileName).Distinct(StringComparer.Ordinal).ToList();
        Assert.NotEmpty(stagingNames);
        Assert.All(stagingNames, name =>
        {
            Assert.DoesNotContain(".enc", name, StringComparison.Ordinal);
            Assert.True(
                name == RestoreService.RestoreSubdirectory
                || name!.EndsWith(FakeEngine.ServerWritesExtension, StringComparison.Ordinal)
                || name.EndsWith(FakeEngine.ServerWritesExtension + RestoreService.PartialSuffix, StringComparison.Ordinal),
                $"unexpected file {name} in staging");
        });
        Assert.Empty(tempEvents);
        Assert.Empty(Directory.EnumerateFileSystemEntries(_watchedTemp));
    }

    private static FileSystemWatcher Watch(string directory, ConcurrentQueue<string> events)
    {
        var watcher = new FileSystemWatcher(directory)
        {
            IncludeSubdirectories = true,
            NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.Size | NotifyFilters.LastWrite,
            InternalBufferSize = 64 * 1024,
        };
        watcher.Created += (_, e) => events.Enqueue(e.FullPath);
        watcher.Renamed += (_, e) =>
        {
            events.Enqueue(e.OldFullPath);
            events.Enqueue(e.FullPath);
        };
        watcher.Changed += (_, e) => events.Enqueue(e.FullPath);
        watcher.EnableRaisingEvents = true;
        return watcher;
    }
}

public sealed class BandwidthLimitTests : IDisposable
{
    private readonly StorageHarness _h = new();

    public BandwidthLimitTests()
    {
        _h.Engine.Databases.Add(FakeEngine.User("Sales"));
        _h.Engine.Payload = TestData.Bytes(10_000);
        _h.Options.Encryption.Enabled = false;
    }

    public void Dispose() => _h.Dispose();

    [Fact]
    public async Task ATargetBandwidthLimitPacesTheUploadOnTheClock()
    {
        var limited = _h.AddTarget("limited");
        limited.BandwidthLimitBytesPerSecond = 2000;
        var started = _h.Time.GetTimestamp();

        var run = _h.BackUpAsync(TestContext.Current.CancellationToken);
        for (var i = 0; i < 400 && !run.IsCompleted; i++)
        {
            await Task.Delay(5, TestContext.Current.CancellationToken);
            if (!run.IsCompleted)
            {
                _h.Time.Advance(TimeSpan.FromMilliseconds(100));
            }
        }

        var report = await run.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
        Assert.False(report.AnyFailed);
        Assert.True(_h.Time.GetElapsedTime(started) >= TimeSpan.FromSeconds(3.9), "The limit did not pace the upload.");
        Assert.Equal(_h.Engine.Payload, _h.Bucket("limited").Get(Assert.Single(Assert.Single(report.Results).Copies).DataObjectKey!));
    }

    [Fact]
    public async Task OutsideItsTimeWindowTheLimitDoesNotSlowTheUpload()
    {
        _h.Options.Schedule.TimeZone = "UTC";
        var limited = _h.AddTarget("limited");
        limited.BandwidthLimitBytesPerSecond = 2000;
        limited.BandwidthWindow = BandwidthWindow.WorkingHours();
        var started = _h.Time.GetTimestamp();

        var report = await _h.BackUpAsync(TestContext.Current.CancellationToken).WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);

        Assert.False(report.AnyFailed);
        Assert.Equal(TimeSpan.Zero, _h.Time.GetElapsedTime(started));
    }

    [Fact]
    public async Task InsideItsTimeWindowTheLimitPacesTheUpload()
    {
        _h.Options.Schedule.TimeZone = "UTC";
        var limited = _h.AddTarget("limited");
        limited.BandwidthLimitBytesPerSecond = 2000;
        limited.BandwidthWindow = new BandwidthWindow { Days = [_h.Time.GetUtcNow().DayOfWeek], From = new TimeOnly(0, 0), To = new TimeOnly(23, 0) };
        var started = _h.Time.GetTimestamp();

        var run = _h.BackUpAsync(TestContext.Current.CancellationToken);
        for (var i = 0; i < 400 && !run.IsCompleted; i++)
        {
            await Task.Delay(5, TestContext.Current.CancellationToken);
            if (!run.IsCompleted)
            {
                _h.Time.Advance(TimeSpan.FromMilliseconds(100));
            }
        }

        var report = await run.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
        Assert.False(report.AnyFailed);
        Assert.True(_h.Time.GetElapsedTime(started) >= TimeSpan.FromSeconds(3.9), "The limit did not pace the upload.");
    }
}
