using System.Text.Json.Nodes;
using Laganor.Core.Auditing;
using Laganor.Core.Backup;
using Laganor.Core.Catalog;
using Laganor.Core.Configuration;
using Laganor.Core.Storage;
using Laganor.Persistence.Audit;
using Laganor.Persistence.History;
using Laganor.Persistence.Profiles;
using Laganor.Persistence.Targets;
using Laganor.Storage.FileSystem;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Laganor.Server.Tests;

public sealed class StorageCompositionTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task TheServerComposesTheFileSystemProviderTheCatalogAndThePersistentAuditRecorder()
    {
        await using var factory = new LaganorFactory();
        (await factory.CompleteSetupAsync()).Dispose();

        var registry = factory.Service<IStorageProviderRegistry>();

        Assert.Contains(registry.Providers, p => p.Kind == FileSystemStorageProvider.ProviderKind);
        Assert.IsType<AuditRecorder>(factory.Service<IAuditRecorder>());
        Assert.IsType<StorageTargetRepository>(factory.Service<IStorageTargetStore>());
        Assert.IsType<Persistence.Catalog.DatabaseBackupCatalog>(factory.Service<IBackupCatalog>());
        Assert.NotNull(factory.Service<ICatalogMaintenance>());
    }

    [Fact]
    public async Task ARunWithoutStorageTargetsIsRefusedRecordedAndAudited()
    {
        await using var factory = new LaganorFactory();
        (await factory.CompleteSetupAsync()).Dispose();
        var profile = new ServerProfile { Id = "erp", Name = "ERP", Engine = "sqlserver", Connection = new ConnectionOptions { Host = "db.invalid" } };
        await factory.Service<IServerProfileRepository>().CreateAsync(profile, Ct);

        var orchestrator = ActivatorUtilities.CreateInstance<BackupOrchestrator>(factory.Services);
        var report = await orchestrator.RunAsync(profile, cancellationToken: Ct);

        Assert.Equal(BackupRunFailure.NoStorageTarget, report.Failure);
        var run = Assert.Single((await factory.Service<IRunHistoryStore>().QueryAsync(new RunHistoryQuery(), Ct)).Items);
        Assert.Equal(RunOutcome.Failed, run.Outcome);
        Assert.StartsWith(BackupErrorCodes.NoStorageTarget, run.Report.FailureDetail, StringComparison.Ordinal);
        var audit = Assert.Single((await factory.Service<IAuditLog>().QueryAsync(new AuditQuery { Action = AuditActions.BackupRefused }, Ct)).Items);
        Assert.Equal(AuditOutcome.Failure, audit.Outcome);
        Assert.Equal("erp", audit.TargetId);
    }

    [Fact]
    public async Task AFileSystemTargetCanBeStoredAndProbedThroughTheComposedServices()
    {
        await using var factory = new LaganorFactory();
        (await factory.CompleteSetupAsync()).Dispose();
        var root = Path.Combine(factory.Home, "nas");
        Directory.CreateDirectory(root);
        var target = new StorageTarget
        {
            Id = "nas",
            Name = "NAS",
            Kind = FileSystemStorageProvider.ProviderKind,
            Settings = new JsonObject { [FileSystemStorageProvider.RootSetting] = root },
        };

        await factory.Service<IStorageTargetRepository>().CreateAsync(target, "admin", Ct);
        var storage = factory.Service<IStorageProviderRegistry>().Create((await factory.Service<IStorageTargetStore>().GetAsync("nas", Ct))!);
        StorageProbeResult probe;
        await using (storage)
        {
            probe = await storage.ProbeAsync(Ct);
        }

        Assert.True(probe.Succeeded, probe.ErrorCode);
        Assert.Single((await factory.Service<IAuditLog>().QueryAsync(new AuditQuery { Action = AuditActions.StorageTargetCreated }, Ct)).Items);
    }
}
