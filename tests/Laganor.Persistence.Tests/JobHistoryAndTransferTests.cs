using System.Text;
using Laganor.Core.Backup;
using Laganor.Core.Catalog;
using Laganor.Core.Engines;
using Laganor.Core.Jobs;
using Laganor.Persistence.History;
using Laganor.Persistence.Jobs;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Laganor.Persistence.Tests;

public sealed class JobHistoryAndTransferTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task RunsKeepTheirJobKindsAttemptsAndChainReasons()
    {
        await using var database = await TestDatabase.CreateAsync();
        var started = TestDatabase.Start.AddHours(-2);
        var failed = Samples.Failure("Temp") with { BackupKind = ArtifactNames.LogBackup, ChainCode = "core.chain-no-base", Attempts = 3 };
        var promoted = Samples.Success("Sales") with
        {
            BackupKind = ArtifactNames.FullBackup,
            ChainCode = "core.chain-foreign-backup",
            Copies = [new BackupCopyResult("nas", BackupCopyStatus.Committed) { CiphertextSize = 500 }, new BackupCopyResult("s3", BackupCopyStatus.Failed) { CiphertextSize = 7 }],
        };
        var report = Samples.Run("erp", started, RunTrigger.Missed, promoted, failed) with
        {
            JobId = "logs",
            JobName = "Log every 15 minutes",
            JobKind = ArtifactNames.LogBackup,
            StopReason = BackupErrorCodes.StopAfterReached,
            Cancelled = true,
        };

        var id = await database.History.AppendEntryAsync(report, Ct);
        await database.History.AppendEntryAsync(Samples.Run("erp", started.AddMinutes(1)) with { JobId = "nightly" }, Ct);

        var loaded = (await database.History.GetAsync(id, Ct))!;
        Assert.Equal(RunOutcome.Cancelled, loaded.Outcome);
        Assert.Equal(("logs", "Log every 15 minutes", "log", BackupErrorCodes.StopAfterReached, RunTrigger.Missed), (loaded.Report.JobId, loaded.Report.JobName, loaded.Report.JobKind, loaded.Report.StopReason, loaded.Report.Trigger));
        Assert.Equal((ArtifactNames.FullBackup, "core.chain-foreign-backup", 1), (loaded.Report.Results[0].BackupKind, loaded.Report.Results[0].ChainCode, loaded.Report.Results[0].Attempts));
        Assert.Equal((ArtifactNames.LogBackup, "core.chain-no-base", 3), (loaded.Report.Results[1].BackupKind, loaded.Report.Results[1].ChainCode, loaded.Report.Results[1].Attempts));
        var onlyLogs = await database.History.QueryAsync(new RunHistoryQuery { JobId = "logs" }, Ct);
        Assert.Equal(id, Assert.Single(onlyLogs.Items).Id);

        var samples = await database.History.SamplesAsync("erp", started.AddDays(-1), 30, Ct);
        Assert.Equal(2, samples.Count);
        var sample = samples.Single(s => s.Id == id);
        Assert.Equal(500, sample.UploadedBytes);
        Assert.Equal("core.chain-no-base", sample.Databases.Single(d => d.Database == "Temp").ChainCode);
        var older = await database.History.SamplesAsync("erp", TestDatabase.Start.AddDays(1), 1, Ct);
        Assert.Equal(["logs", "nightly"], older.Select(s => s.JobId!).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task TheCatalogKeepsTheJobAndTheCopyOnlyFlag()
    {
        await using var database = await TestDatabase.CreateAsync();
        var artifact = new CatalogArtifact
        {
            ArtifactId = ArtifactKeys.NewArtifactId(TestDatabase.Start),
            SourceId = "erp",
            EngineId = "sqlserver",
            Unit = "Sales",
            BackupKind = ArtifactNames.FullBackup,
            CopyOnly = true,
            JobId = "adhoc",
            StartedUtc = TestDatabase.Start,
            FinishedUtc = TestDatabase.Start,
        };

        await database.Catalog.UpsertArtifactAsync(artifact, Ct);

        var loaded = (await database.Catalog.GetArtifactAsync(artifact.ArtifactId, Ct))!;
        Assert.True(loaded.CopyOnly);
        Assert.Equal("adhoc", loaded.JobId);
    }

    [Fact]
    public async Task JobsWindowsAndObjectivesTravelWithTheExportAndOlderDocumentsGetTheirSchedulesAsJobs()
    {
        await using var source = await TestDatabase.CreateAsync();
        var profile = Samples.Profile("erp", "ERP");
        profile.Window = new BackupWindow { From = new TimeOnly(22, 0), To = new TimeOnly(6, 0) };
        profile.Objective = new RecoveryObjective { MaxDataLossMinutes = 15 };
        profile.Jobs.Add(new BackupJob { Id = "logs", Name = "Logs", Kind = BackupKind.Log, Schedule = new JobSchedule { Repeat = ScheduleRepeat.EveryMinutes, Interval = 15 } });
        await source.Profiles.CreateAsync(profile, Ct);
        var document = await source.Transfer.ExportAsync(Ct);

        await using var target = await TestDatabase.CreateAsync();
        await target.Transfer.ImportAsync(document, Ct);
        var imported = (await target.Profiles.GetAsync("erp", Ct))!.Profile;
        Assert.Equal(["full", "logs"], imported.Jobs.Select(j => j.Id));
        Assert.Equal(new TimeOnly(22, 0), imported.Window!.From);
        Assert.Equal(15, imported.Objective!.MaxDataLossMinutes);

        await using var legacy = await TestDatabase.CreateAsync();
        const string json = "{\"format\":\"laganor-configuration\",\"version\":2,\"servers\":[{\"id\":\"erp\",\"name\":\"ERP\",\"engine\":\"sqlserver\",\"cron\":\"0 0 2 * * ?\",\"connection\":{\"host\":\"db\",\"connectTimeoutSeconds\":15}},"
                            + "{\"id\":\"crm\",\"name\":\"CRM\",\"engine\":\"sqlserver\",\"connection\":{\"host\":\"db\",\"connectTimeoutSeconds\":15}}],"
                            + "\"settings\":{\"schedule\":{\"schemaVersion\":1,\"value\":{\"enabled\":true,\"cron\":\"0 30 4 * * ?\",\"timeZone\":\"UTC\"}}}}";
        await legacy.Transfer.ImportAsync(new MemoryStream(Encoding.UTF8.GetBytes(json)), Ct);
        var jobs = legacy.Provider.GetRequiredService<IBackupJobRepository>();
        Assert.Equal("0 0 2 * * ?", Assert.Single(await jobs.ListAsync("erp", Ct)).Job.Schedule.Cron);
        Assert.Equal("0 30 4 * * ?", Assert.Single(await jobs.ListAsync("crm", Ct)).Job.Schedule.Cron);
    }

    [Fact]
    public async Task AnImportedJobWithInvalidFieldsImportsNothing()
    {
        await using var source = await TestDatabase.CreateAsync();
        await source.Profiles.CreateAsync(Samples.Profile("erp", "ERP"), Ct);
        var document = await source.Transfer.ExportAsync(Ct);
        document.Servers[0].Jobs.Add(new BackupJob { Id = "full", Name = "Full backup" });
        await using var target = await TestDatabase.CreateAsync();

        var ex = await Assert.ThrowsAsync<PersistenceValidationException>(() => target.Transfer.ImportAsync(document, Ct));

        Assert.Contains(new ValidationError("servers[0].jobs[1].id", ValidationCodes.Duplicate), ex.Errors);
        Assert.Contains(new ValidationError("servers[0].jobs[1].name", ValidationCodes.Duplicate), ex.Errors);
        Assert.Empty(await target.Profiles.ListAsync(Ct));
    }
}
