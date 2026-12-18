using Laganor.Core.Backup;
using Laganor.Core.Catalog;
using Laganor.Core.Configuration;
using Laganor.Core.Crypto;
using Laganor.Core.Diagnostics;
using Laganor.Core.Engines;
using Laganor.Core.Jobs;
using Laganor.Core.Secrets;
using Laganor.Persistence.Catalog;
using Laganor.Persistence.History;
using Laganor.Persistence.Jobs;
using Laganor.Persistence.Keys;
using Laganor.Persistence.Profiles;
using Laganor.Persistence.Targets;
using Laganor.Server.Identity;
using Laganor.Server.Operations;
using Laganor.Server.Scheduling;
using Microsoft.Extensions.Options;

using Laganor.Server.Time;

namespace Laganor.Server.Api;

public static class OverviewCodes
{
    public const string NoActiveKey = "overview.no-active-key";
    public const string KeyringUnavailable = "overview.keyring-unavailable";
    public const string EscrowUnconfirmed = "overview.escrow-unconfirmed";
    public const string EscrowConfirmationDue = "overview.escrow-confirmation-due";
    public const string NoStorageTarget = "overview.no-storage-target";
    public const string ScheduleDisabled = "overview.schedule-disabled";
    public const string NeverSucceeded = "overview.source-never-succeeded";
    public const string DirectWrite = "overview.source-direct-write";
    public const string LastRunFailed = "overview.last-run-failed";
    public const string CopiesFailed = "overview.copies-failed";
    public const string CopiesMissing = "overview.copies-missing";
    public const string NotTracked = "overview.not-tracked";
    public const string NotSupportedByEngine = "overview.not-supported-by-engine";
    public const string NeverSucceededReason = "overview.never-succeeded";
    public const string NotScheduled = "overview.not-scheduled";
    public const string TooExpensive = "overview.too-expensive";
    public const string ClockSkewed = "overview.clock-skewed";
    public const string NoJobOfKind = "overview.no-job-of-kind";
    public const string JobNoRecentSuccess = "overview.job-no-recent-success";
    public const string SourcePaused = "overview.source-paused";
    public const string JobStartMissed = "overview.job-start-missed";
    public const string HeartbeatFailed = "overview.heartbeat-failed";
    public const string UpdateAvailable = "overview.update-available";
    public const string SecurityUpdateAvailable = "overview.security-update-available";

    public static IReadOnlyList<string> All { get; } =
    [
        NoActiveKey, KeyringUnavailable, EscrowUnconfirmed, EscrowConfirmationDue, NoStorageTarget, ScheduleDisabled, NeverSucceeded, LastRunFailed, CopiesFailed,
        CopiesMissing, NotTracked, NotSupportedByEngine, NeverSucceededReason, NotScheduled, TooExpensive, ClockSkewed,
        NoJobOfKind, JobNoRecentSuccess, SourcePaused, JobStartMissed, HeartbeatFailed, UpdateAvailable, SecurityUpdateAvailable,
    ];
}

public sealed record OverviewRunDayDto(DateOnly Day, int Runs, int Failed);

public sealed record OverviewKindDurationDto(string Kind, int Runs, double AverageSeconds);

public sealed record OverviewFailureCauseDto(string? Phase, int Count);

public sealed record OverviewSourceRateDto(string SourceId, int Runs, int Succeeded);

public sealed record OverviewTargetActivityDto(string TargetId, long AddedBytes, long RemovedBytes, int LockedCopies, DateTimeOffset? LockedUntilUtc);

public sealed record OverviewMeasuredRestoreDto(string SourceId, string SourceName, string Database, double Seconds, long? DatabaseBytes, DateTimeOffset FinishedUtc);

public sealed record OverviewReadinessDto(string SourceId, DateTimeOffset? LastRestoreUtc, string? LastOutcome, bool LastWasDrill, double? LastSeconds, OverviewMeasuredRestoreDto? Longest);

public sealed record OverviewStatisticsDto
{
    public required DateTimeOffset GeneratedUtc { get; init; }

    public required int ChartDays { get; init; }

    public required int RecentDays { get; init; }

    public required int DrillDays { get; init; }

    public required int GrowthDays { get; init; }

    public required IReadOnlyList<OverviewRunDayDto> Days { get; init; }

    public required int Runs { get; init; }

    public required int SucceededRuns { get; init; }

    public required IReadOnlyList<OverviewSourceRateDto> Sources { get; init; }

    public required IReadOnlyList<OverviewKindDurationDto> Durations { get; init; }

    public required IReadOnlyList<OverviewFailureCauseDto> Failures { get; init; }

    public double? ThroughputBytesPerSecond { get; init; }

    public required long ProtectedBytes { get; init; }

    public required int ProtectedUnits { get; init; }

    public long? GrowthBytesPerDay { get; init; }

    public required int GrowthUnits { get; init; }

    public required bool GrowthIsEstimate { get; init; }

    public required long StoredBytes { get; init; }

    public required int Artifacts { get; init; }

    public required int EncryptedArtifacts { get; init; }

    public required int Drills { get; init; }

    public required int SucceededDrills { get; init; }

    public DateTimeOffset? LastDrillUtc { get; init; }

    public OverviewMeasuredRestoreDto? LongestRestore { get; init; }

    public required IReadOnlyList<OverviewReadinessDto> Readiness { get; init; }

    public required IReadOnlyList<OverviewTargetActivityDto> Targets { get; init; }
}

public static class OverviewEndpoints
{
    private static readonly IReadOnlyCollection<RunOutcome> _failures = [RunOutcome.Failed, RunOutcome.CompletedWithErrors];

    public static void Map(RouteGroupBuilder api)
    {
        ArgumentNullException.ThrowIfNull(api);
        api.MapGet("/overview", GetAsync).RequireAuthorization(Policies.Read).Returns<OverviewDto>("GetOverview");
        api.MapGet("/overview/statistics", StatisticsAsync).RequireAuthorization(Policies.Read).Returns<OverviewStatisticsDto>("GetOverviewStatistics");
    }

    private static async Task<IResult> StatisticsAsync(HttpContext context, Laganor.Persistence.Statistics.IOverviewStatistics statistics)
    {
        var result = await statistics.ReadAsync(context.RequestAborted).ConfigureAwait(false);
        return TypedResults.Ok(new OverviewStatisticsDto
        {
            GeneratedUtc = result.GeneratedUtc,
            ChartDays = Laganor.Persistence.Statistics.OverviewWindows.ChartDays,
            RecentDays = Laganor.Persistence.Statistics.OverviewWindows.RecentDays,
            DrillDays = Laganor.Persistence.Statistics.OverviewWindows.DrillDays,
            GrowthDays = Laganor.Persistence.Statistics.OverviewWindows.GrowthDays,
            Days = [.. result.Days.Select(d => new OverviewRunDayDto(d.Day, d.Runs, d.Failed))],
            Runs = result.Runs,
            SucceededRuns = result.SucceededRuns,
            Sources = [.. result.Sources.Select(s => new OverviewSourceRateDto(s.SourceId, s.Runs, s.Succeeded))],
            Durations = [.. result.Durations.Select(d => new OverviewKindDurationDto(d.Kind, d.Runs, d.AverageSeconds))],
            Failures = [.. result.Failures.Select(f => new OverviewFailureCauseDto(f.Phase.Length == 0 ? null : f.Phase, f.Count))],
            ThroughputBytesPerSecond = result.BackupMilliseconds > 0 ? result.BackedUpBytes / (result.BackupMilliseconds / 1000d) : null,
            ProtectedBytes = result.ProtectedBytes,
            ProtectedUnits = result.ProtectedUnits,
            GrowthBytesPerDay = result.GrowthBytesPerDay,
            GrowthUnits = result.GrowthUnits,
            GrowthIsEstimate = true,
            StoredBytes = result.StoredBytes,
            Artifacts = result.Artifacts,
            EncryptedArtifacts = result.EncryptedArtifacts,
            Drills = result.Drills,
            SucceededDrills = result.SucceededDrills,
            LastDrillUtc = result.LastDrillUtc,
            LongestRestore = Measured(result.LongestRestore),
            Readiness = [.. result.Readiness.Select(r => new OverviewReadinessDto(r.SourceId, r.LastRestoreUtc, r.LastOutcome, r.LastWasDrill, r.LastSeconds, Measured(r.Longest)))],
            Targets = [.. result.Targets.Select(t => new OverviewTargetActivityDto(t.TargetId, t.AddedBytes, t.RemovedBytes, t.LockedCopies, t.LockedUntilUtc))],
        });
    }

    private static OverviewMeasuredRestoreDto? Measured(Laganor.Persistence.Statistics.MeasuredRestore? restore)
        => restore is null ? null : new OverviewMeasuredRestoreDto(restore.SourceId, restore.SourceName, restore.DatabaseName, restore.Seconds, restore.DatabaseBytes, restore.FinishedUtc);

    private static async Task<IResult> GetAsync(
        HttpContext context,
        IServerProfileRepository profiles,
        IStorageTargetRepository targets,
        IRunHistoryStore history,
        ICatalogReader catalog,
        IKeyring keyring,
        ISecretVault vault,
        IKeyEscrowStore escrows,
        JobScheduler schedule,
        OperationManager operations,
        IOptionsMonitor<LaganorOptions> options,
        ClockService clock,
        IDatabaseEngineRegistry engines,
        IBackupJobRepository jobRepository,
        IJobStateStore jobStates,
        Scheduling.HeartbeatService heartbeat,
        Updates.UpdateService updates,
        TimeProvider time)
    {
        var ct = context.RequestAborted;
        var now = time.GetUtcNow();
        var settings = options.CurrentValue;
        var warnings = new List<OverviewWarningDto>();
        if (heartbeat.GetStatus().State == Scheduling.HeartbeatStates.Failed)
        {
            warnings.Add(Warning(OverviewCodes.HeartbeatFailed, DiagnosticSeverity.Warning, null));
        }

        var sources = await profiles.ListAsync(ct).ConfigureAwait(false);
        var storedTargets = await targets.ListStoredAsync(ct).ConfigureAwait(false);
        var stats = (await catalog.SourceStatsAsync(ct).ConfigureAwait(false)).ToDictionary(s => s.SourceId, StringComparer.Ordinal);
        var copyCounts = (await catalog.CountCopiesPerTargetAsync(ct).ConfigureAwait(false)).ToDictionary(c => c.TargetId, StringComparer.Ordinal);
        var jobs = (await schedule.DescribeAsync(ct).ConfigureAwait(false))
            .GroupBy(j => j.ServerId, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal);

        var jobRows = await jobRepository.ListAllAsync(ct).ConfigureAwait(false);
        var skips = (await jobStates.ListAsync(ct).ConfigureAwait(false)).ToDictionary(s => (s.SourceId, s.JobId));
        var sourceDtos = new List<SourceOverviewDto>();
        foreach (var stored in sources.OrderBy(s => s.Profile.Id, StringComparer.Ordinal))
        {
            var profile = stored.Profile;
            var success = await LatestAsync(history, profile.Id, [RunOutcome.Succeeded], ct).ConfigureAwait(false);
            var failure = await LatestAsync(history, profile.Id, _failures, ct).ConfigureAwait(false);
            var latest = await LatestAsync(history, profile.Id, null, ct).ConfigureAwait(false);
            var stat = stats.GetValueOrDefault(profile.Id);
            var untracked = new List<UntrackedDto>();
            var engine = engines.TryResolve(profile.Engine, out var resolved) ? resolved : null;
            var kinds = new List<KindStatusDto> { new(ArtifactNames.FullBackup, success?.Id, success?.Report.StartedUtc, failure?.Id, failure?.Report.StartedUtc) };
            foreach (var kind in new[] { BackupKind.Differential, BackupKind.Log })
            {
                var name = ArtifactNames.KindName(kind);
                if (engine is null || !engine.Capabilities.Supports(kind, BackupUnit.Database))
                {
                    untracked.Add(new UntrackedDto("backupKinds." + name, OverviewCodes.NotSupportedByEngine));
                    continue;
                }

                var kindJobs = profile.Jobs.Where(j => j.Kind == kind).Select(j => j.Id).ToList();
                if (kindJobs.Count == 0)
                {
                    untracked.Add(new UntrackedDto("backupKinds." + name, OverviewCodes.NoJobOfKind));
                    continue;
                }

                var kindSuccess = await LatestOfJobsAsync(history, profile.Id, kindJobs, [RunOutcome.Succeeded], ct).ConfigureAwait(false);
                var kindFailure = await LatestOfJobsAsync(history, profile.Id, kindJobs, _failures, ct).ConfigureAwait(false);
                kinds.Add(new KindStatusDto(name, kindSuccess?.Id, kindSuccess?.Report.StartedUtc, kindFailure?.Id, kindFailure?.Report.StartedUtc));
            }

            foreach (var storedJob in jobRows.Where(j => j.SourceId == profile.Id))
            {
                var job = storedJob.Job;
                var jobSuccess = await LatestOfJobsAsync(history, profile.Id, [job.Id], [RunOutcome.Succeeded], ct).ConfigureAwait(false);
                if (JobAlerts.Evaluate(job, jobSuccess?.Report.FinishedUtc, storedJob.CreatedUtc, now, profile.Enabled) is not null)
                {
                    warnings.Add(Warning(OverviewCodes.JobNoRecentSuccess, DiagnosticSeverity.Warning, profile.Id + "/" + job.Id));
                }

                skips.TryGetValue((profile.Id, job.Id), out var skip);
                if (JobAlerts.MissedStart(job, skip?.LastSkippedUtc, skip?.LastSkipReason, jobSuccess?.Report.StartedUtc, profile.Enabled) is not null)
                {
                    warnings.Add(Warning(OverviewCodes.JobStartMissed, DiagnosticSeverity.Warning, profile.Id + "/" + job.Id));
                }
            }

            DateTimeOffset? next = jobs.TryGetValue(profile.Id, out var sourceJobs)
                ? sourceJobs.Where(j => j.NextFireUtc is not null).Select(j => j.NextFireUtc).Min()
                : null;
            if (next is null)
            {
                untracked.Add(new UntrackedDto("nextRunUtc", OverviewCodes.NotScheduled));
            }

            if (profile.DirectWrite is not null)
            {
                warnings.Add(Warning(OverviewCodes.DirectWrite, DiagnosticSeverity.Warning, profile.Id));
            }

            long? exposure = success?.Report.FinishedUtc is { } finished ? (long)Math.Max(0, (now - finished).TotalSeconds) : null;
            if (exposure is null)
            {
                untracked.Add(new UntrackedDto("exposureSeconds", OverviewCodes.NeverSucceededReason));
                if (profile.Enabled)
                {
                    warnings.Add(Warning(OverviewCodes.NeverSucceeded, DiagnosticSeverity.Warning, profile.Id));
                }
            }

            if (latest is not null && _failures.Contains(latest.Outcome))
            {
                warnings.Add(Warning(OverviewCodes.LastRunFailed, DiagnosticSeverity.Error, profile.Id));
            }

            if (profile.IsPaused(now))
            {
                warnings.Add(Warning(OverviewCodes.SourcePaused, DiagnosticSeverity.Warning, profile.Id));
            }

            sourceDtos.Add(new SourceOverviewDto(
                profile.Id,
                profile.DisplayName,
                profile.Engine,
                profile.Enabled,
                operations.IsActive(SourceEndpoints.RunKey(profile.Id)),
                kinds,
                next,
                exposure,
                stat?.Artifacts ?? 0,
                stat?.CommittedPlaintextBytes ?? 0,
                untracked));
        }

        var targetDtos = new List<TargetOverviewDto>();
        foreach (var stored in storedTargets.OrderBy(t => t.Target.Id, StringComparer.Ordinal))
        {
            var target = stored.Target;
            var counts = copyCounts.GetValueOrDefault(target.Id) ?? new TargetCopyCounts(target.Id, 0, 0, 0, 0, 0);
            if (counts.Failed > 0)
            {
                warnings.Add(Warning(OverviewCodes.CopiesFailed, DiagnosticSeverity.Warning, target.Id));
            }

            if (counts.Missing > 0)
            {
                warnings.Add(Warning(OverviewCodes.CopiesMissing, DiagnosticSeverity.Error, target.Id));
            }

            targetDtos.Add(new TargetOverviewDto(target.Id, target.DisplayName, target.Kind, target.Enabled, counts.Committed, counts.Failed, counts.Missing, counts.CommittedBytes));
        }

        if (!storedTargets.Any(t => t.Target.Enabled))
        {
            warnings.Add(Warning(OverviewCodes.NoStorageTarget, DiagnosticSeverity.Error, null));
        }

        if (!settings.Schedule.Enabled)
        {
            warnings.Add(Warning(OverviewCodes.ScheduleDisabled, DiagnosticSeverity.Warning, null));
        }

        if (clock.Cached is { State: ClockStates.Skewed })
        {
            warnings.Add(Warning(OverviewCodes.ClockSkewed, DiagnosticSeverity.Warning, null));
        }

        if (updates.Cached is { State: Updates.UpdateStates.Available } update)
        {
            warnings.Add(update.Security
                ? Warning(OverviewCodes.SecurityUpdateAvailable, DiagnosticSeverity.Warning, update.LatestVersion)
                : Warning(OverviewCodes.UpdateAvailable, DiagnosticSeverity.Information, update.LatestVersion));
        }

        var keys = await KeysAsync(keyring, vault, escrows, catalog, settings, now, warnings, ct).ConfigureAwait(false);
        return TypedResults.Ok(new OverviewDto(
            now,
            sourceDtos,
            targetDtos,
            keys,
            warnings,
            [
                new UntrackedDto("targets.freeBytes", OverviewCodes.TooExpensive),
                new UntrackedDto("auditChain", OverviewCodes.TooExpensive),
                new UntrackedDto("preflightWarnings", OverviewCodes.NotTracked),
            ]));
    }

    private static async Task<KeyOverviewDto> KeysAsync(
        IKeyring keyring,
        ISecretVault vault,
        IKeyEscrowStore escrows,
        ICatalogReader catalog,
        LaganorOptions settings,
        DateTimeOffset now,
        List<OverviewWarningDto> warnings,
        CancellationToken cancellationToken)
    {
        if (vault.GetStatus().ErrorCode is not null)
        {
            warnings.Add(Warning(OverviewCodes.KeyringUnavailable, DiagnosticSeverity.Error, null));
            return new KeyOverviewDto(false, null, 0, []);
        }

        var keys = keyring.List();
        var active = keys.FirstOrDefault(k => k.State == MasterKeyState.Active);
        if (active is null && settings.Encryption.Enabled)
        {
            warnings.Add(Warning(OverviewCodes.NoActiveKey, DiagnosticSeverity.Error, null));
        }

        var escrow = (await escrows.ListAsync(cancellationToken).ConfigureAwait(false)).ToDictionary(e => e.KeyId, StringComparer.Ordinal);
        var live = (await catalog.KeyUsageAsync(cancellationToken).ConfigureAwait(false))
            .Where(u => u.LiveCopies > 0)
            .Select(u => u.KeyId)
            .ToHashSet(StringComparer.Ordinal);
        var unconfirmed = new List<string>();
        foreach (var key in keys.OrderBy(k => k.Id.ToString(), StringComparer.Ordinal))
        {
            var id = key.Id.ToString();
            if (key.State != MasterKeyState.Active && !live.Contains(id))
            {
                continue;
            }

            var standing = KeyLifecycle.Standing(settings.Encryption, escrow.GetValueOrDefault(id)?.ConfirmedUtc, now);
            if (standing == EscrowStanding.Confirmed)
            {
                continue;
            }

            unconfirmed.Add(id);
            if (settings.Encryption.EscrowWarning)
            {
                warnings.Add(Warning(standing == EscrowStanding.NotConfirmed ? OverviewCodes.EscrowUnconfirmed : OverviewCodes.EscrowConfirmationDue, DiagnosticSeverity.Warning, id));
            }
        }

        return new KeyOverviewDto(true, active?.Id.ToString(), keys.Count, unconfirmed);
    }

    private static async Task<RunHistoryEntry?> LatestAsync(
        IRunHistoryStore history,
        string sourceId,
        IReadOnlyCollection<RunOutcome>? outcomes,
        CancellationToken cancellationToken)
    {
        var page = await history.QueryAsync(new RunHistoryQuery { ServerId = sourceId, Outcomes = outcomes, Limit = 1 }, cancellationToken)
            .ConfigureAwait(false);
        return page.Items.Count > 0 ? page.Items[0] : null;
    }

    private static async Task<RunHistoryEntry?> LatestOfJobsAsync(
        IRunHistoryStore history,
        string sourceId,
        IReadOnlyList<string> jobIds,
        IReadOnlyCollection<RunOutcome> outcomes,
        CancellationToken cancellationToken)
    {
        RunHistoryEntry? latest = null;
        foreach (var jobId in jobIds)
        {
            var page = await history.QueryAsync(new RunHistoryQuery { ServerId = sourceId, JobId = jobId, Outcomes = outcomes, Limit = 1 }, cancellationToken)
                .ConfigureAwait(false);
            if (page.Items.Count > 0 && (latest is null || page.Items[0].Report.StartedUtc > latest.Report.StartedUtc))
            {
                latest = page.Items[0];
            }
        }

        return latest;
    }

    private static OverviewWarningDto Warning(string code, DiagnosticSeverity severity, string? subject)
        => new(code, severity, DiagnosticText.Message(code), subject);
}
