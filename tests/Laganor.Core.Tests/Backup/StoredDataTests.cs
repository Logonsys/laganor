using Laganor.Core.Backup;
using Laganor.Core.Catalog;
using Laganor.Core.Tests.Fakes;
using Laganor.Storage.Contract;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Laganor.Core.Tests.Backup;

public sealed class StoredDataTests : IDisposable
{
    private readonly StorageHarness _h = new();

    public void Dispose() => _h.Dispose();

    [Theory]
    [InlineData(ArtifactNames.LogBackup, true)]
    [InlineData(ArtifactNames.FullBackup, false)]
    public async Task ALogTheServerWroteDirectlyStaysOnTheTargetWhenItsManifestCannotBeWritten(string kind, bool stays)
    {
        var token = TestContext.Current.CancellationToken;
        var target = _h.AddTarget("primary");
        var artifact = new CatalogArtifact
        {
            ArtifactId = ArtifactKeys.NewArtifactId(_h.Time.GetUtcNow()),
            SourceId = "erp",
            EngineId = _h.Engine.Id,
            Unit = "Sales",
            BackupKind = kind,
            PlaintextSize = 3,
            PlaintextSha256 = new string('A', 64),
            Parts = [new ArtifactPart("Sales.trn", 3, new string('A', 64))],
        };
        await _h.Catalog.UpsertArtifactAsync(artifact, token);
        var folder = ArtifactKeys.Folder("erp", "Sales", artifact.ArtifactId);
        var key = ArtifactKeys.DataKey(folder, "Sales.trn", encrypted: false);
        _h.Bucket("primary").Set(key, [1, 2, 3], _h.Time.GetUtcNow());
        _h.Faults("primary").FailAlways(StorageOperation.Put, _ => StorageFaults.Permanent());

        var result = await new CopyPublisher(_h.Catalog, _h.Time, () => 0, NullLogger.Instance).PublishAsync(
            new ArtifactUpload { Artifact = artifact, StagingPath = "", PartName = "Sales.trn", Folder = folder },
            target,
            _h.Providers.Create(target),
            null,
            null,
            token,
            new CopyPublisher.StoredData(3, new string('A', 64)));

        Assert.Equal(BackupCopyStatus.Failed, result.Status);
        Assert.Equal(stays, _h.Bucket("primary").Contains(key));
    }
}
