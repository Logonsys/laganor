using Laganor.Core.Engines;
using Laganor.Core.Jobs;
using Laganor.Core.Scheduling;
using Laganor.Persistence.Jobs;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Laganor.Persistence.Tests;

public sealed class BackupJobMigrationTests
{
    private const string BeforeJobs = "20261202153218_BackupConsole";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string Profile(string id, string? cron)
        => "INSERT INTO server_profiles (id, name, normalized_name, enabled, engine, connection_host, connection_port, connection_user_name, "
           + "connection_password_secret_name, connection_timeout_seconds, database_selection, engine_settings, staging_directory, "
           + "server_staging_directory, storage_prefix, cron, storage_target_ids, created_utc, updated_utc, version) VALUES "
           + $"('{id}', '{id}', '{id.ToUpperInvariant()}', 1, 'sqlserver', '{id}.example', 1433, 'backup', 'db-password-{id}', 20, '{{}}', '{{}}', "
           + $"NULL, NULL, NULL, {(cron is null ? "NULL" : $"'{cron}'")}, '[]', 1764633600000, 1764633600000, 3);";

    [Fact]
    public async Task EverySourceGetsAnEquivalentFullJobAndItsHistoryIsAttributedToIt()
    {
        await using var database = await TestDatabase.CreateAsync(initialize: false);
        Directory.CreateDirectory(database.Paths.PrivateDirectory);
        await File.WriteAllBytesAsync(database.DatabasePath, [], Ct);
        await using (var db = database.CreateContext())
        {
            await db.GetService<IMigrator>().MigrateAsync(BeforeJobs, Ct);
        }

        database.Execute(Profile("erp", "0 30 1 * * ?"));
        database.Execute(Profile("crm", null));
        database.Execute("INSERT INTO settings (section, schema_version, document, updated_utc, version) VALUES "
                         + "('schedule', 1, '{\"enabled\":true,\"cron\":\"0 15 4 * * ?\",\"timeZone\":\"UTC\"}', 0, 1), "
                         + "('backup', 1, '{\"stagingDirectory\":null,\"compression\":true,\"verifyAfterBackup\":false}', 0, 1);");
        database.Execute("INSERT INTO catalog_artifacts (artifact_id, source_id, engine_id, unit, unit_kind, backup_kind, started_utc, finished_utc, "
                         + "plaintext_size, encrypted, product_version, engine_metadata, parts) VALUES "
                         + "('20261201T013000123Z-0a1b2c3d', 'erp', 'sqlserver', 'Sales', 'database', 'full', 1764552600123, 1764552700000, 10, 1, '0.1.0', '{}', '[]');");
        database.Execute("INSERT INTO backup_runs (server_id, server_name, engine_id, trigger, outcome, started_utc, finished_utc, cancelled, succeeded_count, failed_count) "
                         + "VALUES ('erp', 'erp', 'sqlserver', 'scheduled', 'succeeded', 1764552600000, 1764552800000, 0, 1, 0);");

        await database.Initializer.InitializeAsync(Ct);

        var jobs = database.Provider.GetRequiredService<IBackupJobRepository>();
        var erp = Assert.Single(await jobs.ListAsync("erp", Ct));
        Assert.Equal(1, erp.Version);
        var job = erp.Job;
        Assert.Equal((BackupJob.DefaultFullJobId, BackupJob.DefaultFullJobName, BackupKind.Full, true), (job.Id, job.Name, job.Kind, job.Enabled));
        Assert.Equal(ScheduleRepeat.Cron, job.Schedule.Repeat);
        Assert.Equal("0 30 1 * * ?", job.Schedule.Cron);
        Assert.Equal(JobScopeMode.All, job.Scope.Mode);
        Assert.Equal(1, job.Parallelism);
        Assert.False(job.Rules.VerifyAfterBackup);
        Assert.True(job.Rules.FullWhenChainBroken);
        Assert.False(job.Rules.RunMissedStart);
        Assert.False(job.Rules.OnlyInWindow);
        Assert.Null(job.Rules.CopyOnly);
        Assert.Equal(0, job.Retry.Attempts);
        Assert.Null(job.StopAfter);
        Assert.Null(job.AlertAfter);
        Assert.Empty(job.Targets);
        var after = new DateTimeOffset(2026, 12, 2, 0, 0, 0, TimeSpan.Zero);
        Assert.Equal(ScheduleHelper.NextRuns("0 30 1 * * ?", "UTC", after, 5), JobScheduleEvaluator.Next(job.Schedule, TimeZoneInfo.Utc, after, 5));

        var crm = Assert.Single(await jobs.ListAsync("crm", Ct)).Job;
        Assert.Equal("0 15 4 * * ?", crm.Schedule.Cron);

        var profile = (await database.Profiles.GetAsync("erp", Ct))!;
        Assert.Equal(3, profile.Version);
        Assert.Equal(BackupJob.DefaultFullJobId, Assert.Single(profile.Profile.Jobs).Id);
        var artifact = (await database.Catalog.GetArtifactAsync("20261201T013000123Z-0a1b2c3d", Ct))!;
        Assert.Equal(BackupJob.DefaultFullJobId, artifact.JobId);
        Assert.False(artifact.CopyOnly);
        var run = Assert.Single((await database.History.QueryAsync(new History.RunHistoryQuery { JobId = BackupJob.DefaultFullJobId }, Ct)).Items);
        Assert.Equal((BackupJob.DefaultFullJobId, BackupJob.DefaultFullJobName, "full"), (run.Report.JobId, run.Report.JobName, run.Report.JobKind));
    }

    [Fact]
    public async Task JobsAreStoredWithOptimisticConcurrencyAndUniqueNamesPerSource()
    {
        await using var database = await TestDatabase.CreateAsync();
        await Samples.SaveProfileAsync(database, "erp");
        var jobs = database.Provider.GetRequiredService<IBackupJobRepository>();
        var log = new BackupJob
        {
            Id = "logs",
            Name = "Log every 15 minutes",
            Kind = BackupKind.Log,
            Schedule = new JobSchedule { Repeat = ScheduleRepeat.EveryMinutes, Interval = 15, At = TimeOnly.MinValue },
            Scope = new JobScope { Mode = JobScopeMode.Eligible },
            Parallelism = 4,
            Rules = new JobRules { OnlyInWindow = true, RunMissedStart = true },
            Retry = new JobRetry { Attempts = 3, Delay = TimeSpan.FromMinutes(10) },
            StopAfter = TimeSpan.FromHours(6),
            AlertAfter = TimeSpan.FromHours(26),
            Targets = [new JobTarget { TargetId = "nas", Enabled = false, Retention = Core.Storage.StorageRetentionPolicy.Tiered(7, 0, 0, 0) }],
        };

        var created = await jobs.CreateAsync("erp", log, Ct);
        var loaded = (await jobs.GetAsync("erp", "logs", Ct))!;
        log.Name = "Renamed";
        var updated = await jobs.UpdateAsync("erp", log, created.Version, Ct);
        var stale = await Assert.ThrowsAsync<PersistenceException>(() => jobs.UpdateAsync("erp", log, created.Version, Ct));
        var duplicate = await Assert.ThrowsAsync<PersistenceException>(() => jobs.CreateAsync("erp", new BackupJob { Id = "other", Name = "renamed" }, Ct));
        var missingSource = await Assert.ThrowsAsync<PersistenceException>(() => jobs.CreateAsync("nope", new BackupJob { Id = "x", Name = "x" }, Ct));
        var invalid = await Assert.ThrowsAsync<PersistenceValidationException>(() => jobs.CreateAsync("erp", new BackupJob { Id = "Bad Id", Name = "", Parallelism = 0, Schedule = new JobSchedule { Days = [] } }, Ct));

        Assert.Equal(1, created.Version);
        Assert.Equivalent(log.Retry, loaded.Job.Retry, strict: true);
        Assert.Equal(TimeSpan.FromHours(6), loaded.Job.StopAfter);
        Assert.Equal(TimeSpan.FromHours(26), loaded.Job.AlertAfter);
        Assert.Equal(JobScopeMode.Eligible, loaded.Job.Scope.Mode);
        Assert.True(loaded.Job.Rules.OnlyInWindow);
        Assert.Equal(7, loaded.Job.Targets[0].Retention!.KeepDaily);
        Assert.False(loaded.Job.Targets[0].Enabled);
        Assert.Equal(2, updated.Version);
        Assert.Equal(PersistenceErrors.ConcurrencyConflict, stale.Code);
        Assert.Equal(PersistenceErrors.DuplicateName, duplicate.Code);
        Assert.Equal(PersistenceErrors.NotFound, missingSource.Code);
        Assert.Contains(invalid.Errors, e => e.Field == "id");
        Assert.Contains(invalid.Errors, e => e.Field == "name");
        Assert.Contains(invalid.Errors, e => e.Field == "parallelism");
        Assert.Contains(invalid.Errors, e => e.Field == "schedule.days");
        Assert.Contains(database.Options.CurrentValue.Servers.Single(s => s.Id == "erp").Jobs, j => j.Id == "logs" && j.Name == "Renamed");

        await jobs.DeleteAsync("erp", "logs", updated.Version, Ct);
        Assert.Null(await jobs.GetAsync("erp", "logs", Ct));
        Assert.DoesNotContain(database.Options.CurrentValue.Servers.Single(s => s.Id == "erp").Jobs, j => j.Id == "logs");
    }

    [Fact]
    public async Task JobStatesRememberTheLastScheduledStartAndGoWithTheJob()
    {
        await using var database = await TestDatabase.CreateAsync();
        await Samples.SaveProfileAsync(database, "erp");
        var repository = database.Provider.GetRequiredService<BackupJobRepository>();
        var at = new DateTimeOffset(2026, 12, 2, 3, 0, 0, TimeSpan.Zero);

        await repository.RecordAsync("erp", "full", at, null, Ct);
        await repository.RecordAsync("erp", "full", at.AddDays(-1), at.AddMinutes(1), Ct);
        await repository.RecordAsync("erp", "missing", at, at, Ct);

        var state = Assert.Single(await repository.ListAsync(Ct));
        Assert.Equal((at, (DateTimeOffset?)at.AddMinutes(1)), (state.LastScheduledUtc!.Value, state.LastStartedUtc));
        var job = (await repository.GetAsync("erp", "full", Ct))!;
        await repository.DeleteAsync("erp", "full", job.Version, Ct);
        Assert.Empty(await repository.ListAsync(Ct));
    }

    [Fact]
    public async Task JobStatesKeepTheLatestSkippedStartAndTheAlarmMark()
    {
        await using var database = await TestDatabase.CreateAsync();
        await Samples.SaveProfileAsync(database, "erp");
        var repository = database.Provider.GetRequiredService<BackupJobRepository>();
        var at = new DateTimeOffset(2026, 12, 2, 3, 0, 0, TimeSpan.Zero);

        await repository.RecordSkipAsync("erp", "full", at, "job.start-too-late", Ct);
        await repository.RecordSkipAsync("erp", "full", at.AddHours(-1), "job.previous-run-running", Ct);
        await repository.RecordSkipAsync("erp", "missing", at, "job.start-too-late", Ct);
        await repository.SetAlertedAsync("erp", "full", at.AddMinutes(5), Ct);
        await repository.RecordAsync("erp", "full", at.AddHours(1), null, Ct);

        var state = Assert.Single(await repository.ListAsync(Ct));
        Assert.Equal((at, "job.start-too-late"), (state.LastSkippedUtc!.Value, state.LastSkipReason));
        Assert.Equal(at.AddMinutes(5), state.AlertedUtc);
        Assert.Equal(at.AddHours(1), state.LastScheduledUtc);

        await repository.SetAlertedAsync("erp", "full", null, Ct);
        Assert.Null(Assert.Single(await repository.ListAsync(Ct)).AlertedUtc);
    }

    [Fact]
    public async Task DeletingASourceDeletesItsJobs()
    {
        await using var database = await TestDatabase.CreateAsync();
        var stored = await Samples.SaveProfileAsync(database, "erp");

        await database.Profiles.DeleteAsync("erp", stored.Version, Ct);

        Assert.Empty(await database.Provider.GetRequiredService<IBackupJobRepository>().ListAllAsync(Ct));
    }
}
