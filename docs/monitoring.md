# Monitoring

Laganor reports its own state in four ways: the health endpoint, Prometheus
metrics, the operating system's log (Windows Event Log, journald) and a syslog
server. Alarms that Laganor sends itself are described in
[notifications.md](notifications.md); the external heartbeat there covers the
case that the service or the machine is down.

Nothing on this page makes Laganor contact another system on its own. The
metrics are served when a monitoring system asks for them, and syslog is off
until a host is configured.

## Health

`GET /healthz` answers `200` with `{ "status": "ok" }` as soon as the web server
accepts requests. It needs no sign-in, also before setup, and says nothing
about backups. Use it for the liveness check of a container, a load balancer or
a service manager.

## Metrics

`GET /metrics` answers the Prometheus text format (version 0.0.4). It needs the
`read` permission: create an API token for a user with the Viewer role
(*Users and roles*, or `POST /api/v1/tokens` with that user's `ownerId`) and let Prometheus
send it as a bearer token. The values are computed from the database when the
endpoint is asked; a scrape every 30 to 60 seconds is plenty.

```yaml
scrape_configs:
  - job_name: laganor
    scheme: https
    metrics_path: /metrics
    authorization:
      type: Bearer
      credentials_file: /etc/prometheus/laganor.token
    static_configs:
      - targets: ['backup-01.example.com:8443']
```

Sources, jobs, storage targets and notification channels are labelled with
their ids (`source`, `job`, `target`, `channel`), which never change, not with
their names. A metric whose value is not known is absent; it is never reported
as 0.

| Metric | Labels | Meaning |
|---|---|---|
| `laganor_build_info` | `version` | the running version; always 1 |
| `laganor_scheduler_running` | | 1 while the job scheduler is running |
| `laganor_runs_running` | | backup runs that hold a run slot now |
| `laganor_runs_waiting` | | backup runs waiting for a run slot now |
| `laganor_sources` | `state` (`enabled`, `disabled`, `paused`) | number of sources |
| `laganor_source_last_success_timestamp_seconds` | `source` | when the last successful run of the source finished (Unix time); absent before the first |
| `laganor_source_last_run_failed` | `source` | 1 when the latest run failed or completed with errors; absent before the first run |
| `laganor_source_protected_bytes` | `source` | size of the stored backups before compression and encryption |
| `laganor_source_backups` | `source` | backups of the source in the catalog |
| `laganor_job_enabled` | `source`, `job`, `kind` | 1 when the job and its source are enabled |
| `laganor_job_last_success_timestamp_seconds` | `source`, `job`, `kind` | when the last successful run of the job finished; absent before the first |
| `laganor_job_last_run_duration_seconds` | `source`, `job`, `kind` | duration of the latest finished run; absent before the first |
| `laganor_job_next_run_timestamp_seconds` | `source`, `job`, `kind` | the next scheduled start; absent when none is scheduled |
| `laganor_job_overdue` | `source`, `job`, `kind` | 1 while the job is past its alert threshold ([jobs-and-chains.md](jobs-and-chains.md#5-alerts)) |
| `laganor_job_missed_start` | `source`, `job`, `kind` | 1 while a scheduled start was skipped and no backup has succeeded since |
| `laganor_storage_target_enabled` | `target`, `kind` | 1 when the storage target is enabled |
| `laganor_storage_target_stored_bytes` | `target`, `kind` | bytes of the committed copies on the target |
| `laganor_storage_target_copies` | `target`, `kind`, `state` (`committed`, `failed`, `missing`, `uploading`) | number of copies |
| `laganor_notification_channel_last_delivery_failed` | `channel`, `kind` | 1 when the latest message of the channel was not delivered; absent before the first message |
| `laganor_heartbeat_state` | `state` | state of the external heartbeat; always 1 |
| `laganor_heartbeat_last_sent_timestamp_seconds` | | when the receiver last accepted a heartbeat request; absent before the first |
| `laganor_clock_offset_seconds` | | offset of the system clock at the last clock check; absent when not known |
| `laganor_encryption_key_age_seconds` | | age of the active encryption key; absent without one |
| `laganor_external_secret_available` | `secret`, `source` | 1 when a secret that comes from an external secret source has a usable value, 0 when it has none |
| `laganor_external_secret_stale` | `secret`, `source` | 1 while the last refresh of the external secret failed and its last value is still used |
| `laganor_external_secret_fetches_total` | | reads from external secret sources since the start (counter) |
| `laganor_external_secret_fetch_failures_total` | | failed reads from external secret sources since the start (counter) |

`MonitoringDocumentTests` fails when a metric is added, renamed or removed
without this table, and when the example dashboard uses a metric that does not
exist.

### Example alert rules

```yaml
groups:
  - name: laganor
    rules:
      - alert: LaganorDown
        expr: up{job="laganor"} == 0
        for: 5m
      - alert: LaganorJobOverdue
        expr: laganor_job_overdue == 1
        for: 5m
      - alert: LaganorJobMissedStart
        expr: laganor_job_missed_start == 1
      - alert: LaganorLastRunFailed
        expr: laganor_source_last_run_failed == 1
      - alert: LaganorNoBackupFor26Hours
        expr: time() - laganor_source_last_success_timestamp_seconds > 26 * 3600
      - alert: LaganorCopiesFailedOrMissing
        expr: laganor_storage_target_copies{state=~"failed|missing"} > 0
      - alert: LaganorNotificationChannelFailing
        expr: laganor_notification_channel_last_delivery_failed == 1
        for: 15m
      - alert: LaganorExternalSecretUnavailable
        expr: laganor_external_secret_available == 0
      - alert: LaganorExternalSecretStale
        expr: laganor_external_secret_stale == 1
        for: 1h
```

### Example dashboard

[`reference/grafana/laganor-dashboard.json`](reference/grafana/laganor-dashboard.json)
is a Grafana dashboard for these metrics: import it and choose the Prometheus
data source. It shows the jobs that are overdue or missed a start, the time
since the last successful backup per job, the stored bytes per target, failed
and missing copies, running and waiting runs, the heartbeat and the age of the
encryption key.

## Operating system log

- **systemd.** Under systemd the console output uses the journald priority
  prefixes, so `journalctl -u laganord -p warning` works without any setting.
- **Windows Event Log.** When Laganor runs as a Windows service it writes
  events of level `Warning` and above to the *Application* log with the source
  `Laganor`; the event id is the id of the log message. The source has to be
  registered once by an administrator (the installer does it; by hand:
  `New-EventLog -LogName Application -Source Laganor`). When it is not
  registered and the service account may not register it, nothing is written
  there and the log files stay the complete record.

| Key | Default | Meaning |
|---|---|---|
| `Logging:EventLog:Enabled` | on as a Windows service, off otherwise | write to the Windows Event Log |
| `Logging:EventLog:Level` | `Warning` | lowest level written there |

## Syslog

With `Logging:Syslog:Host` set, every log event from `Logging:Syslog:Level` up
is also sent to that syslog server as an RFC 5424 message (application name
`laganord`, the message id is the id of the log message, UTC timestamps, one
line per event). Over UDP one message is one datagram; over TCP messages are
framed with their length (RFC 6587 octet counting). Messages are cut at 8192
bytes. The sender never blocks logging: it keeps at most 2000 messages in
memory, drops the oldest beyond that, and reconnects a broken TCP connection
every 5 seconds. Syslog over TLS is not offered yet; send to a local relay when
the network is not trusted.

| Key | Default | Meaning |
|---|---|---|
| `Logging:Syslog:Host` | none (off) | host name or address of the syslog server |
| `Logging:Syslog:Port` | 514 | port |
| `Logging:Syslog:Protocol` | `udp` | `udp` or `tcp` |
| `Logging:Syslog:Facility` | `daemon` | `kern`, `user`, `mail`, `daemon`, `auth`, `syslog`, `lpr`, `news`, `uucp`, `cron`, `authpriv`, `ftp`, `ntp`, `audit`, `alert`, `clock`, `local0` to `local7` |
| `Logging:Syslog:Level` | `Information` | lowest level sent |

Everything that reaches the Event Log or syslog went through the same
redaction as the log files ([configuration.md](configuration.md#logging)).
