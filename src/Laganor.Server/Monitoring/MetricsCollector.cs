using Laganor.Core;
using Laganor.Core.Backup;
using Laganor.Core.Configuration;
using Laganor.Core.Crypto;
using Laganor.Core.Jobs;
using Laganor.Core.Notifications;
using Laganor.Core.Secrets;
using Laganor.Core.Secrets.External;
using Laganor.Persistence;
using Laganor.Persistence.Catalog;
using Laganor.Persistence.History;
using Laganor.Persistence.Jobs;
using Laganor.Persistence.Notifications;
using Laganor.Persistence.Targets;
using Laganor.Server.Scheduling;
using Laganor.Server.Time;
using Microsoft.Extensions.Options;

namespace Laganor.Server.Monitoring;

public sealed class MetricsCollector
{
    private readonly IOptionsMonitor<LaganorOptions> _options;
    private readonly IBackupJobRepository _jobs;
    private readonly IJobStateStore _states;
    private readonly IRunHistoryStore _history;
    private readonly ICatalogReader _catalog;
    private readonly IStorageTargetRepository _targets;
    private readonly INotificationChannelStore _channels;
    private readonly INotificationDeliveryStore _deliveries;
    private readonly JobScheduler _scheduler;
    private readonly RunSlots _slots;
    private readonly HeartbeatService _heartbeat;
    private readonly ClockService _clock;
    private readonly IKeyring _keyring;
    private readonly ISecretVault _vault;
    private readonly ExternalSecretResolver _external;
    private readonly TimeProvider _time;

    public MetricsCollector(
        IOptionsMonitor<LaganorOptions> options,
        IBackupJobRepository jobs,
        IJobStateStore states,
        IRunHistoryStore history,
        ICatalogReader catalog,
        IStorageTargetRepository targets,
        INotificationChannelStore channels,
        INotificationDeliveryStore deliveries,
        JobScheduler scheduler,
        RunSlots slots,
        HeartbeatService heartbeat,
        ClockService clock,
        IKeyring keyring,
        ISecretVault vault,
        ExternalSecretResolver external,
        TimeProvider time)
    {
        _external = external;
        _options = options;
        _jobs = jobs;
        _states = states;
        _history = history;
        _catalog = catalog;
        _targets = targets;
        _channels = channels;
        _deliveries = deliveries;
        _scheduler = scheduler;
        _slots = slots;
        _heartbeat = heartbeat;
        _clock = clock;
        _keyring = keyring;
        _vault = vault;
        _time = time;
    }

    public async Task<IReadOnlyList<MetricFamily>> CollectAsync(CancellationToken cancellationToken)
    {
        var now = _time.GetUtcNow();
        var options = _options.CurrentValue;
        var families = new List<MetricFamily>
        {
            new MetricFamily("laganor_build_info", "The running Laganor version; the value is always 1.").Add(1, ("version", ProductInfo.Version)),
            new MetricFamily("laganor_scheduler_running", "1 while the job scheduler is running.").Add(_scheduler.IsRunning ? 1 : 0),
            new MetricFamily("laganor_runs_running", "Backup runs that hold a run slot now.").Add(_slots.Running),
            new MetricFamily("laganor_runs_waiting", "Backup runs waiting for a run slot now.").Add(_slots.Waiting),
        };

        var sources = new MetricFamily("laganor_sources", "Sources by state (enabled, disabled, paused).");
        sources.Add(options.Servers.Count(s => s.Enabled && !s.IsPaused(now)), ("state", "enabled"));
        sources.Add(options.Servers.Count(s => !s.Enabled), ("state", "disabled"));
        sources.Add(options.Servers.Count(s => s.Enabled && s.IsPaused(now)), ("state", "paused"));
        families.Add(sources);

        var sourceSuccess = new MetricFamily("laganor_source_last_success_timestamp_seconds", "When the last run of the source that succeeded finished, as Unix time; absent before the first.");
        var sourceFailed = new MetricFamily("laganor_source_last_run_failed", "1 when the latest run of the source failed or completed with errors; absent before the first run.");
        var sourceBytes = new MetricFamily("laganor_source_protected_bytes", "Size of the stored backups of the source before compression and encryption.");
        var sourceBackups = new MetricFamily("laganor_source_backups", "Backups of the source in the catalog.");
        var stats = (await _catalog.SourceStatsAsync(cancellationToken).ConfigureAwait(false)).ToDictionary(s => s.SourceId, StringComparer.Ordinal);
        foreach (var profile in options.Servers.OrderBy(s => s.Id, StringComparer.Ordinal))
        {
            var label = ("source", profile.Id);
            if (await LatestAsync(profile.Id, null, [RunOutcome.Succeeded], cancellationToken).ConfigureAwait(false) is { } success)
            {
                sourceSuccess.Add(PrometheusText.Seconds(success.Report.FinishedUtc ?? success.Report.StartedUtc), label);
            }

            if (await LatestAsync(profile.Id, null, null, cancellationToken).ConfigureAwait(false) is { } last)
            {
                sourceFailed.Add(last.Outcome is RunOutcome.Failed or RunOutcome.CompletedWithErrors ? 1 : 0, label);
            }

            stats.TryGetValue(profile.Id, out var stat);
            sourceBytes.Add(stat?.CommittedPlaintextBytes ?? 0, label);
            sourceBackups.Add(stat?.Artifacts ?? 0, label);
        }

        families.AddRange([sourceSuccess, sourceFailed, sourceBytes, sourceBackups]);

        var jobEnabled = new MetricFamily("laganor_job_enabled", "1 when the job and its source are enabled.");
        var jobSuccess = new MetricFamily("laganor_job_last_success_timestamp_seconds", "When the last run of the job that succeeded finished, as Unix time; absent before the first.");
        var jobDuration = new MetricFamily("laganor_job_last_run_duration_seconds", "Duration of the latest finished run of the job; absent before the first.");
        var jobNext = new MetricFamily("laganor_job_next_run_timestamp_seconds", "The next scheduled start of the job, as Unix time; absent when none is scheduled.");
        var jobOverdue = new MetricFamily("laganor_job_overdue", "1 while the job has had no successful backup for longer than its alert threshold.");
        var jobMissed = new MetricFamily("laganor_job_missed_start", "1 while a scheduled start of the job was skipped and no backup has succeeded since.");
        var states = (await _states.ListAsync(cancellationToken).ConfigureAwait(false)).ToDictionary(s => (s.SourceId, s.JobId));
        var profiles = options.Servers.ToDictionary(s => s.Id, StringComparer.Ordinal);
        foreach (var stored in (await _jobs.ListAllAsync(cancellationToken).ConfigureAwait(false)).OrderBy(j => j.SourceId, StringComparer.Ordinal).ThenBy(j => j.Job.Id, StringComparer.Ordinal))
        {
            if (!profiles.TryGetValue(stored.SourceId, out var profile))
            {
                continue;
            }

            var job = stored.Job;
            (string, string)[] labels = [("source", profile.Id), ("job", job.Id), ("kind", job.Kind.ToString().ToLowerInvariant())];
            jobEnabled.Add(job.Enabled && profile.Enabled ? 1 : 0, labels);
            var success = await LatestAsync(profile.Id, job.Id, [RunOutcome.Succeeded], cancellationToken).ConfigureAwait(false);
            if (success is not null)
            {
                jobSuccess.Add(PrometheusText.Seconds(success.Report.FinishedUtc ?? success.Report.StartedUtc), labels);
            }

            if (await LatestAsync(profile.Id, job.Id, null, cancellationToken).ConfigureAwait(false) is { Report.FinishedUtc: { } finished } last)
            {
                jobDuration.Add(Math.Max(0, (finished - last.Report.StartedUtc).TotalSeconds), labels);
            }

            if (_scheduler.NextRun(profile, job) is { } next)
            {
                jobNext.Add(PrometheusText.Seconds(next), labels);
            }

            states.TryGetValue((profile.Id, job.Id), out var state);
            jobOverdue.Add(JobAlerts.Evaluate(job, success?.Report.FinishedUtc, stored.CreatedUtc, now, profile.Enabled) is null ? 0 : 1, labels);
            jobMissed.Add(JobAlerts.MissedStart(job, state?.LastSkippedUtc, state?.LastSkipReason, success?.Report.StartedUtc, profile.Enabled) is null ? 0 : 1, labels);
        }

        families.AddRange([jobEnabled, jobSuccess, jobDuration, jobNext, jobOverdue, jobMissed]);

        var targetEnabled = new MetricFamily("laganor_storage_target_enabled", "1 when the storage target is enabled.");
        var targetBytes = new MetricFamily("laganor_storage_target_stored_bytes", "Bytes of the committed copies on the storage target.");
        var targetCopies = new MetricFamily("laganor_storage_target_copies", "Copies on the storage target by state (committed, failed, missing, uploading).");
        var counts = (await _catalog.CountCopiesPerTargetAsync(cancellationToken).ConfigureAwait(false)).ToDictionary(c => c.TargetId, StringComparer.Ordinal);
        foreach (var target in (await _targets.ListStoredAsync(cancellationToken).ConfigureAwait(false)).Select(t => t.Target).OrderBy(t => t.Id, StringComparer.Ordinal))
        {
            counts.TryGetValue(target.Id, out var count);
            (string, string)[] labels = [("target", target.Id), ("kind", target.Kind)];
            targetEnabled.Add(target.Enabled ? 1 : 0, labels);
            targetBytes.Add(count?.CommittedBytes ?? 0, labels);
            targetCopies.Add(count?.Committed ?? 0, [.. labels, ("state", "committed")]);
            targetCopies.Add(count?.Failed ?? 0, [.. labels, ("state", "failed")]);
            targetCopies.Add(count?.Missing ?? 0, [.. labels, ("state", "missing")]);
            targetCopies.Add(count?.Uploading ?? 0, [.. labels, ("state", "uploading")]);
        }

        families.AddRange([targetEnabled, targetBytes, targetCopies]);

        var channelFailed = new MetricFamily("laganor_notification_channel_last_delivery_failed", "1 when the latest message of the notification channel was not delivered; absent before the first message.");
        var latest = (await _deliveries.LatestPerChannelAsync(cancellationToken).ConfigureAwait(false)).ToDictionary(d => d.ChannelId, StringComparer.Ordinal);
        foreach (var channel in (await _channels.ListAsync(cancellationToken).ConfigureAwait(false)).OrderBy(c => c.Id, StringComparer.Ordinal))
        {
            if (latest.TryGetValue(channel.Id, out var delivery))
            {
                channelFailed.Add(delivery.Latest.Outcome == NotificationDeliveryOutcomes.Delivered ? 0 : 1, ("channel", channel.Id), ("kind", channel.Kind));
            }
        }

        families.Add(channelFailed);

        var heartbeat = _heartbeat.GetStatus();
        families.Add(new MetricFamily("laganor_heartbeat_state", "The state of the external heartbeat; the value is always 1.").Add(1, ("state", heartbeat.State)));
        var heartbeatSent = new MetricFamily("laganor_heartbeat_last_sent_timestamp_seconds", "When the receiver last accepted a heartbeat request, as Unix time; absent before the first.");
        if (heartbeat.LastSentUtc is { } sent)
        {
            heartbeatSent.Add(PrometheusText.Seconds(sent));
        }

        families.Add(heartbeatSent);

        var offset = new MetricFamily("laganor_clock_offset_seconds", "Offset of the system clock from the time server at the last check; absent when it is not known.");
        if (_clock.Cached?.OffsetSeconds is { } seconds)
        {
            offset.Add(seconds);
        }

        families.Add(offset);

        var keyAge = new MetricFamily("laganor_encryption_key_age_seconds", "Age of the active encryption key; absent when there is none or the vault is not available.");
        if (_vault.GetStatus().ErrorCode is null)
        {
            try
            {
                if (_keyring.List().FirstOrDefault(k => k.State == MasterKeyState.Active) is { } active)
                {
                    keyAge.Add(Math.Max(0, (now - active.CreatedUtc).TotalSeconds));
                }
            }
            catch (Exception ex) when (ex is KeyringException or SecretVaultException)
            {
            }
        }

        families.Add(keyAge);

        var externalAvailable = new MetricFamily("laganor_external_secret_available", "1 when the secret that comes from an external source has a usable value, 0 when it has none.");
        var externalStale = new MetricFamily("laganor_external_secret_stale", "1 when the last refresh of the external secret failed and its last value is still used.");
        foreach (var status in _external.Statuses().OrderBy(s => s.SecretName, StringComparer.Ordinal))
        {
            (string, string)[] labels = [("secret", status.SecretName), ("source", status.SourceId)];
            externalAvailable.Add(status.Available ? 1 : 0, labels);
            externalStale.Add(status.Available && status.ErrorCode is not null ? 1 : 0, labels);
        }

        families.Add(externalAvailable);
        families.Add(externalStale);
        families.Add(new MetricFamily("laganor_external_secret_fetches_total", "Reads from external secret sources since the start.", MetricType.Counter).Add(_external.Fetches));
        families.Add(new MetricFamily("laganor_external_secret_fetch_failures_total", "Failed reads from external secret sources since the start.", MetricType.Counter).Add(_external.FetchFailures));
        return families;
    }

    private async Task<RunHistoryEntry?> LatestAsync(string sourceId, string? jobId, IReadOnlyCollection<RunOutcome>? outcomes, CancellationToken cancellationToken)
    {
        var page = await _history.QueryAsync(new RunHistoryQuery { ServerId = sourceId, JobId = jobId, Outcomes = outcomes, Limit = 1 }, cancellationToken).ConfigureAwait(false);
        return page.Items.Count > 0 ? page.Items[0] : null;
    }
}
