# Backup jobs, backup chains and retention

This document specifies what a backup job is, how the scheduler starts it, how
differential and log backups form chains in the catalog, how retention treats
those chains, and how the numbers the console shows about a set of jobs are
computed. The REST endpoints are listed in [api.md](api.md#backup-jobs); the
storage pipeline in [storage.md](storage.md); stored settings in
[configuration.md](configuration.md).

## 1. Jobs

A source (server profile) has one or more named jobs. Every job belongs to one
source; the pair `(source id, job id)` identifies it.

| Field | Meaning |
|---|---|
| `id` | lower-case letters, digits and `-`, at most 32 characters; derived from the name when left out; never changes |
| `name` | display name, at most 128 characters, unique per source (trimmed, NFKC, case-insensitive) |
| `kind` | `full`, `differential` or `log` |
| `unit` | `database` (default): one backup per database in scope; `instance`: one backup of the whole server, offered only where the engine backs up a whole server as one (`GET /sources/{id}/job-options` lists the units per kind). A kind the engine takes only for the other unit is refused with `job.unit-unsupported` |
| `enabled` | a disabled job is never started by the scheduler; it can still be run by hand |
| `schedule` | when the job starts, see 1.1 |
| `scope` | which databases, see 1.2 |
| `parallelism` | how many databases of one run are backed up at the same time, 1 to 16 |
| `rules.onlyInWindow` | a scheduled start outside the source's backup window does not run (the run is recorded as cancelled with `job.outside-window`); manual runs are not limited |
| `rules.verifyAfterBackup` | run the engine's native verification after each backup |
| `rules.fullWhenChainBroken` | when the chain of a differential or log backup is broken, take a full backup instead (see 2.3); otherwise that database fails with `core.chain-broken` |
| `rules.runMissedStart` | a start missed while the service was stopped or busy runs once when the scheduler sees it (see 1.3) |
| `rules.copyOnly` | full jobs only: `true` takes a copy-only full that does not reset the engine's differential base, `false` a normal full, `null` uses the engine's default (for SQL Server the source setting `CopyOnly`); refused for other kinds (`job.copy-only-full-only`) and for engines without copy-only backups (`job.copy-only-unsupported`) |
| `retry.attempts`, `retry.delayMinutes` | a failed database is tried again up to `attempts` times (0 to 10), waiting `delayMinutes` (at most 6 hours) between attempts; each result records its attempts |
| `stopAfterMinutes` | the run is cancelled when it has run this long; the run ends `cancelled` with `stopReason` `core.stop-after-reached`; the database in progress is cleaned up like any cancelled backup (its staging file and partial upload are removed, the catalog keeps the copy as `failed` with `core.cancelled`; a log backup that was already taken stays in the staging folder and is uploaded by the next run, see [storage.md](storage.md#23-log-backups-that-no-target-stored)) and is not listed as stored, databases finished before the limit keep their results |
| `alertAfterMinutes` | when the job has not had a successful run (or, if it never had one, since it was created) for this long, the job and the overview carry the warning `job.no-recent-success` |
| `targets` | storage targets of this job: each with `targetId`, `enabled` and an optional `retention` that replaces the target's retention for backups of this job (see 3). Empty: the source's targets |

Existing sources were migrated to one job `full` named `Full backup` (see 6).
A source created through the API without jobs gets the same default job with
the cron of the request or of the global schedule.

### 1.1 Schedules

| `repeat` | Fields | Starts |
|---|---|---|
| `on-days` | `days` (one to seven days), `at` (`HH:mm`) or `times` (1 to 24 distinct `HH:mm` values; `at` is then the earliest) | on each listed day at the local time `at`, or at each of `times` |
| `every-hours` | `interval` (1 to 23), `at`, `days` | every `interval` hours, phase-anchored at `at` (the local times that differ from `at` by a multiple of the interval), on the listed days |
| `every-minutes` | `interval` (1 to 720), `at`, `days` | the same in minutes |
| `cron` | `cron` (Quartz syntax with seconds, at most 128 characters) | the cron expression |

All schedules are read in the IANA time zone of the `schedule` settings
section. Local times are converted with these rules:

- A local time that does not exist (the hour skipped when clocks go forward)
  is moved forward by the gap, so the start happens once, right after the
  change.
- A local time that exists twice (the hour repeated when clocks go back):
  `on-days` starts once, at the first instant; `every-hours` and
  `every-minutes` start at both instants, because each is a separate slot of
  the interval.
- Cron schedules follow Quartz's own rules for the zone.

`canonical` is the schedule as one string: the cron expression when the
schedule has a cron form (for example `0 0 0/6 ? * *` or `0 0 3 ? * MON`), and
otherwise `PT<minutes>M@HH:mm <days>` (for example `PT90M@03:00 *`). Several
times of day share one cron form when their minutes are equal (`0 0 8,12,16,22 ? * *`)
and are written `T@<times> <days>` otherwise (for example `T@08:00,12:30 MON,FRI`).
The response lists the times of an `on-days` schedule in `times`; a request with
`at` and without `times` sets one time.

### 1.2 Scope

| `mode` | Databases |
|---|---|
| `all` | the source's database selection; a database that cannot take the job's kind fails with `core.kind-not-eligible` and the engine's reason, so the gap is visible |
| `eligible` | the source's database selection without the databases that cannot take the kind (for example databases in the simple recovery model for log jobs) |
| `chosen` | exactly the databases in `databases`, even ones the source's selection leaves out; those that cannot take the kind fail with `core.kind-not-eligible` |

The engine says which databases can take which kind (`DatabaseInfo.Ineligible`,
a code per kind). For SQL Server: `sqlserver.recovery-model-simple` (no log
backups), `sqlserver.master-full-only` (`master` takes only full backups).

A job with `unit` `instance` ignores `scope` and `parallelism`: each run backs
up the one unit `@instance` (unit kind `instance`) holding every database of
the server. Its chain is the chain of `@instance`; for restores the engine
names the databases a whole-server full holds (`IEngineChain.DatabasesIn`),
and each of them gets that full and the log backups after it next to its own
backups (`ChainUnits.ForDatabases`).

### 1.3 Scheduler

The scheduler is a hosted service driven by `TimeProvider`:

- It computes the next start of every enabled job of every enabled source and
  sleeps until the earliest one (at most 15 minutes, and it wakes at once
  when sources, jobs or settings change).
- A start is due when its time has come. Two runs of the same job never
  overlap: a due start of a job that is still running is skipped
  (`skipped-running`, logged).
- Concurrency limits from the `schedule` settings section:
  `maxConcurrentRuns` (default 4) runs in total and
  `maxConcurrentRunsPerSource` (default 2) per source. A start beyond the limit
  waits in a first-in first-out queue; the operation exists at once with the
  state event `queued`.
- **Missed starts.** The last start the scheduler handled is stored per job
  (`backup_job_states`), so the schedule survives a restart. When the
  scheduler finds a start more than 5 minutes in the past (the service was
  stopped, the machine slept), a job with `rules.runMissedStart` runs it once
  (trigger `missed`), however many starts were missed; other jobs skip it
  (`skipped-misfire`, logged) and wait for their next start. A start that is
  late by less than 5 minutes runs normally.
- **Pause.** A source can be paused until a time (`pausedUntilUtc`, set
  through `POST /sources/{id}/pause`). Starts while paused are skipped
  (`skipped-paused`, logged); the next run time of every job is the first start
  after the pause. Manual runs are not blocked.
- The backup window (`rules.onlyInWindow`) is checked when the run starts, not
  when it waits in the queue.
- Scheduled runs are operations like manual runs: they appear in
  `GET /operations`, stream events, and can be cancelled.
- On shutdown the scheduler stops first, then running backups get
  `Server:ShutdownGracePeriod` to finish before they are cancelled.

`GET /system/info` lists each job with its next and previous start.

### 1.4 Run results

A run records the job (`jobId`, `jobName`, `jobKind`) and per database the kind
that was actually taken (`backupKind`: a log job that had to take a full
records `full`), the number of attempts and, when the chain decided anything,
the chain code (`chain.code`, for example `core.chain-no-base`). The run ends:

| State | When |
|---|---|
| `succeeded` | every database was stored on every target it was meant for, or skipped |
| `completed-with-errors` | some databases or copies failed and something was stored |
| `failed` | the run could not start or nothing was stored; `errorCode` names the first reason, the failed databases carry theirs |
| `cancelled` | cancelled by a user, by shutdown or by `stopAfterMinutes` (`stopReason`) |

A database the engine says not to back up on this server has the status
`skipped` with the engine's reason as its code (`DatabaseInfo.SkipCode`, for
example `sqlserver.ag-not-preferred-replica`). Skipping is not a failure: a
run whose databases were all skipped succeeds, notifications count skipped
databases apart from stored ones, and the run page lists them under *Skipped
here*.

Progress events carry `jobId`, `jobName`, the `kind` being taken and the
attempt.

### 1.5 SQL Server availability groups

When a source's database is in an availability group (`sys.databases.replica_id`
is set), the engine asks SQL Server for the replica's role
(`sys.fn_hadr_is_primary_replica`) and whether the group prefers this replica
for backups (`sys.fn_hadr_backup_is_preferred_replica`, which follows the
group's automated backup preference and replica priorities). Both functions
need no permission beyond what a backup needs.

- On a replica the group does not prefer, the database is skipped with
  `sqlserver.ag-not-preferred-replica` while the source setting
  `FollowBackupPreference` is on (the default). The same database is then
  backed up through a source for the preferred replica. Turning the setting off
  backs up every database on every replica, which the preflight warns about
  (`sqlserver.ag-preference-ignored`).
- On a secondary replica SQL Server allows only copy-only full backups and no
  differential backups: a full is taken `COPY_ONLY` whatever the job says, and
  differential jobs find the database not eligible
  (`sqlserver.ag-secondary-no-differential`). Log backups work on a secondary
  and continue the database's log chain, which every replica shares, so log
  backups taken on different replicas form one chain.
- The preflight check `sqlserver.availability-group` appears when databases in
  scope are in a group: `sqlserver.ag-backed-up-here`, or
  `sqlserver.ag-some-elsewhere` with the databases backed up on another
  replica in its detail.
- When the role cannot be read, the database is treated as not being in a
  group.

### 1.6 SQL Server edition features

The SQL Server engine decides backup features from the edition and version it
reads at the start of the preflight (`SqlServerEnvironment`), following
Microsoft's edition comparison for SQL Server 2017 to 2022:

| Feature | Enterprise, Developer, Evaluation | Standard | Web | Express |
|---|---|---|---|---|
| Backup compression | yes | yes | no | no |
| Native backup encryption | yes | yes | no | no |
| Backup to S3 (2022 or later) | yes | yes | yes | no |
| Availability groups | yes | basic only, no backups on the secondary | no | no |

Without compression Laganor compresses the backup itself (zstd) before it is
encrypted. A feature that a direct write needs and the server lacks is a
preflight error with its own code and a fix.

## 2. Chains

### 2.1 Engine contract

An engine that declares a differential or log method for the database unit
must provide `IDatabaseEngine.Chain` (`IEngineChain`); the registry refuses it
at start-up otherwise. Engines that do not support a kind declare it in
`EngineCapabilities.UnsupportedKinds` with a reason code that has display text
in the engine's resources; the API returns that reason
(`GET /sources/{id}/job-options`, `job.kind-unsupported`).

| Engine | Full | Differential | Log | Copy-only |
|---|---|---|---|---|
| SQL Server | yes | yes (`.bak`) | yes (`.trn`), databases in the full or bulk-logged recovery model | yes |
| PostgreSQL | yes: each database (logical) or the whole server (physical) | no: `postgresql.differential-not-supported` | yes (`.wal.tar`), the whole server only, through a replication slot; needs a full of the whole server | no |
| MySQL, MariaDB | yes | no: `mysql.differential-not-supported`, `mariadb.differential-not-supported` | yes (`.binlog.tar`), the binary logs since the previous link; needs binary logging in ROW format and a full with an exact position | no |

`IEngineChain`:

- `IsDifferentialBase(full, differential)` and `FitLog(previous, log)`
  (`continues`, `gap`, `before`) decide from the engine metadata stored with
  each artifact. SQL Server stores, under keys prefixed with its engine id,
  `sqlserver.firstLsn`, `sqlserver.lastLsn`, `sqlserver.checkpointLsn`,
  `sqlserver.databaseBackupLsn`, `sqlserver.differentialBaseLsn`,
  `sqlserver.differentialBaseGuid`, `sqlserver.backupSetGuid`,
  `sqlserver.recoveryModel`, `sqlserver.copyOnly`, `sqlserver.backupType`,
  `sqlserver.backupStartUtc` and `sqlserver.backupFinishUtc`, read from `msdb.dbo.backupset` for the file just written or,
  when that is not readable, from `RESTORE HEADERONLY`. A differential or log
  backup without that metadata fails with `sqlserver.chain-metadata-unavailable`
  rather than being stored unusable; the file of a log backup is kept and its
  metadata is read again by the next run.
- `CheckAsync` is asked before every differential and log backup with the
  candidates from the catalog (the newest full, differential and log artifacts
  of the database, each with whether it is committed on at least one target).
  It answers the parent artifact or a break code.
- `RestoreChainAsync` restores an ordered list of files (full, optional
  differential, logs) as a new database, with every step but the last
  `NORECOVERY`, optionally stopping at a point in time (`STOPAT`). The
  console restore uses the engine's `IEngineRestore` instead (2.5).
- SQL Server records the files of the database (`sqlserver.files`: logical
  name, physical path, type and size) with every backup, for restoring to the
  original locations.

### 2.2 Dependencies in the catalog

Every artifact records `backupKind`, `copyOnly`, `jobId` and
`parentArtifactId`:

- a differential's parent is the full it is based on;
- a log's parent is the previous log, or the full that restarted the chain
  when there is no earlier log in this segment;
- a full has no parent.

The same fields are written to the manifest (see
[manifest-format.md](manifest-format.md)) so a rebuilt catalog keeps the chain.

### 2.3 Breaks

The catalog answers, per database, the current chain (the newest stored full
and what depends on it), whether it is intact, and why not:

| Code | Meaning |
|---|---|
| `core.chain-no-base` | there is no full backup of the database to build on |
| `core.chain-base-failed` | a backup the chain depends on was not stored on any target and its file no longer waits in the staging folder |
| `core.chain-base-missing` | the base was stored but is no longer on any target (deleted, missing) |
| `core.chain-base-missing-on-target` | the chain is complete elsewhere but not on this target |
| `core.chain-log-gap` | two logs do not connect (a log is missing in between) |
| `core.chain-foreign-backup` | a backup taken outside Laganor moved the engine's base or log chain |
| `sqlserver.recovery-model-changed` | the recovery model was switched, which ended the log chain |
| `sqlserver.recovery-model-simple` | the database is in the simple recovery model |
| `sqlserver.log-chain-not-started` | the database has never had a full backup since its log chain began |

Before a differential or log backup, the orchestrator asks the engine. When
the chain is broken and `rules.fullWhenChainBroken` is set, it takes a full
backup instead (never copy-only, so it becomes the new base), records the
reason in `chain.code` and the kind `full`. Otherwise the database fails with
`core.chain-broken` and the reason in `chain.code`. Breaks the orchestrator
saw are also reported by `GET /sources/{id}/chains` for 35 days.

A log backup that no target accepted does not break the chain while its file
waits in the staging folder: the next run uploads it before it takes the next
log backup ([storage.md](storage.md#23-log-backups-that-no-target-stored)).
The same goes for a log that the server handed out and that Laganor could not
fetch, verify or finish: the next run finishes it first.

### 2.4 Restore plans

`GET /sources/{id}/chains/{unit}/restore-plan` answers the steps to restore a
database to its latest point or to `pointInTimeUtc`, optionally from one
target: the full, at most one differential (the newest one based on that full
before the point), then every log up to and including the first log that ends
after the point. Without a target the plan picks the target that holds every
step; if none holds all, the target that holds the most, with each step's
target named. The earliest restorable time is the end of the oldest full whose
chain is stored; the latest is the end of the newest stored member of the
current chain.

### 2.5 Restoring from the console

The restore pane (`/sources/{id}/restore`, endpoints in
[api.md](api.md#restores)) builds on the restore plan above:

- **What can be restored.** Every database of the source with at least one
  stored backup. The point is the latest restorable point, a point in time
  (only where the engine declares point-in-time restores, the engine has chain
  rules and the database has stored log backups; otherwise the reason code is
  shown, for example `core.restore-no-log-backups` or
  `mysql.binlog-position-not-exact`), or a specific full or
  differential backup (restored to the moment it finished; a log to the moment
  it started). A point in time outside `[earliest, latest]` is refused with
  `core.restore-point-before-earliest` or `core.restore-point-after-latest`;
  a point the stored logs do not reach with `core.restore-point-in-gap`.
- **Where it is read from.** Every storage target that holds at least one
  stored backup of the database is a read option. A target is complete when the
  plan restricted to it reaches the same point as the unrestricted plan. Each
  provider states its read cost for a target (`local`, `network`, `metered`,
  `offline`; Azure Blob targets in the archive tier are `offline`); the
  automatic choice is the complete target with the lowest cost, then the fewest
  bytes, then the id. Without a complete target each step is read from a
  target that holds it. A chosen target that is not complete is refused with
  `core.restore-target-incomplete`.
- **When the natural chain is not used.** The natural base is the newest full
  backup attempt at or before the point, including fulls that failed (run
  history) or are no longer stored. When the plan starts from an older full the
  pane says why (`core.restore-base-failed`, `core.restore-base-missing`,
  `core.restore-base-not-on-target`, `core.restore-base-chain-gap`) and what it
  costs: the differentials and the additional logs the plan uses compared with
  a chain from the natural base (all logs after it up to the plan's last log),
  the extra bytes (estimating the natural full at the size of the used one),
  and, when a duration basis exists (below), the extra time.
- **Before the start.** Every row is computed when the choices change and again
  when the restore is started; nothing is changed before that. Rows are `ok`,
  `info`, `warning` (must be acknowledged when starting) or `failure`
  (blocks the start):

| Row | Computation |
|---|---|
| `data-loss` | the restored point; replacing a database is a warning |
| `download` | per storage target the stored (encrypted) bytes and files |
| `staging` | plaintext bytes of all steps, plus the work space the engine reports for unpacking them (`IEngineRestore.WorkBytes`, for example the data directory of a whole-server PostgreSQL backup), against the free space of the staging volume of the target source: more than the free space is a failure, more than 75 % a warning, unreadable free space a warning |
| `key` | every key id of the steps against the keyring; a missing key is a failure (import it from its escrow file) |
| `permissions` | the engine's facts about the sign-in on the target server; an unreachable server or a missing permission is a failure; for a drill also a sign-in that could not remove the copy (`core.restore-removal-not-permitted`) |
| `consistency-check` | only when the check is chosen and the sign-in is known not to be allowed to run it on the copy: a note for a restore, which finishes without the check, and a failure for a drill (`core.restore-check-not-permitted`) |
| `target-disk` | only where the engine reports free disk space: the database size against the free space of the folder its data files go to (more is a failure, more than 80 % a warning); otherwise the engine's reason; when replacing, the free space only |
| `sessions` | when replacing: other connections to the database are closed (warning) |
| `log-chain` | when replacing the backed-up database itself on its own source and the engine has chains: its chain starts over (warning) |
| `restoring-state` | when the database is left restoring |
| `duration` | from the newest successful restore of the same engine whose plaintext size is at least 10 % of this one: download bytes / download rate + plaintext bytes / restore rate + database size / check rate (check only when chosen and measured). Without such a restore the row says there is no basis yet; a partial basis is stated as such |

- **Running.** Every file is downloaded and decrypted into
  `<staging of the target source>/restore/run-<id>/`, its size and SHA-256 are
  checked against the manifest (a copy that fails is marked and the next copy is
  tried), then the engine restores the steps in order, runs its consistency
  check when chosen, and for a drill removes the copy. The staging folder of the
  run is removed on success, failure and cancellation. The outcome is
  `succeeded`, `completed-with-errors` (check found errors or did not run, or the drill
  copy could not be removed), `failed` (with the phase and step) or `cancelled`; a
  drill whose check finds errors is `failed`. A check that cannot run never
  undoes a finished restore: the database stays, and the run says
  `core.restore-check-not-permitted` or `core.restore-check-not-run`.
- **The state left behind** is named by a condition: `created`,
  `created-restoring`, `replaced`, `replaced-restoring`, `drill-removed`,
  `drill-left`, `unchanged` (nothing changed before the failure),
  `new-database-removed`, `new-database-left`, `existing-unchanged`,
  `existing-restoring`, `existing-removed`, `existing-unknown`.
- **Engines** declare what they offer in `EngineCapabilities.Restore` and
  implement `IDatabaseEngine.Restore` (`IEngineRestore`: name validation,
  inspection of the target, restore of the steps, consistency check, drop,
  existence); an option an engine does not offer carries its reason code:

| | SQL Server | PostgreSQL | MySQL, MariaDB |
|---|---|---|---|
| Steps | full, differential, logs | one database dump, or a whole-server full and WAL backups | full, logs |
| Point in time | yes, `STOPAT` on the logs, with log backups | yes, from whole-server backups with WAL backups: recovered in a temporary instance, then the one database is copied | yes, with log backups: the binary logs are applied up to the first transaction after the chosen second |
| New database | yes | yes | yes |
| Replace | in place: other sessions are closed (`SINGLE_USER WITH ROLLBACK IMMEDIATE`), `RESTORE ... WITH REPLACE`; a failure after the first step leaves it restoring (`existing-restoring`), before it the database is set back to multi-user (`existing-unchanged`) | through a temporary database that is renamed | load into a scratch schema first, then drop and load |
| Leave restoring | yes (no final `RESTORE ... WITH RECOVERY`) | `postgresql.no-restoring-state` | `mysql.no-restoring-state` |
| Consistency check | `DBCC CHECKDB` | `postgresql.consistency-check-not-built-in` | `CHECK TABLE` on every table |
| File placement | server default folders, original folders (from `sqlserver.files`, recorded at backup; when replacing, the existing files by logical name), chosen folders (checked with `sys.dm_os_file_exists`) | `postgresql.no-file-placement` | `mysql.no-file-placement` |
| Target disk space | free space of the volume of the data folder (`sys.dm_os_volume_stats`) | `postgresql.disk-space-not-reported` | `mysql.disk-space-not-reported` |
| Permissions | new: `CREATE ANY DATABASE`; replace: `sysadmin`, `dbcreator` or the owner; consistency check: `sysadmin` or `db_owner` in the backed-up database; removing a drill copy: `dbcreator` too | `CREATEDB` or superuser; replace: superuser or owner with `CREATEDB` | global `CREATE`; replace: and `DROP` on the schema |

- **History.** Every restore is stored in `restore_runs` (source, database,
  target, point, options, steps, outcome, condition, check result, phase
  timings) and listed on the Backups tab of both sources; restores still
  running when the service stopped are marked `failed` with
  `core.restore-interrupted` at the next start. Phase timings are the basis of
  the duration estimate, and a successful restore or drill marks every backup it
  used as proven in the plan's integrity column.

### 2.6 Restore drills

A restore drill proves that the backups of a source can really be restored. It
runs through the same planning, evaluation and restore path as a console
restore (2.5), always as a new database, and is recorded in `drill_runs` with
one item per database and the restore run of each item in `restore_runs`
(`drill: true`).

**Plan.** Each source has one drill plan (`ServerProfile.Drill`, stored as
JSON in `server_profiles.restore_drill`, exported from configuration version 7):

| Setting | Values | Default |
|---|---|---|
| `enabled` | scheduled drills on or off; off, a drill runs only when started by hand | off |
| `schedule` | a job schedule (1.1) in the schedule time zone | Sunday 04:00 |
| `selection` | `one-at-a-time`, `all`, `chosen` (with `databases`) | `one-at-a-time` |
| `targetSourceId` | the source to restore on; another source must have the same engine | the source itself |
| `check` | the engine's consistency check (SQL Server `DBCC CHECKDB`, MySQL `CHECK TABLE`; PostgreSQL has none and says so) | on |
| `maxHours` | 1 to 24 | 4 |
| `notify` | `failures`, `always` | `failures` |

**Choosing databases.** `one-at-a-time` takes the one database with a stored
backup whose newest successful restore (drill or not) is oldest; a database
never restored goes first; ties go by name. `all` takes every database with a
stored backup; `chosen` takes the listed databases, and one without a stored
backup is skipped with `core.drill-database-not-restorable`.

**Each database.** The newest restore point (full, differential and log
backups as the chain needs) is restored as `<database>_laganor_drill`, or
`laganor_drill_<12 hex digits of the SHA-256 of the name>` when the engine
refuses that name. If a database with that name exists, it is removed only
when the latest restore that wrote it was a drill that left it behind
(`drill-left` or `new-database-left`); otherwise the item is skipped with
`core.drill-name-taken` and nothing is touched. Warnings of the evaluation are
accepted and recorded in the item; a blocking row fails the item with its
reason. After the check the copy is removed and the staging folder is cleaned
up, whatever the result.

**Time limit.** When the drill runs longer than `maxHours` (measured with the
service clock, checked every `DeadlineRecheck`, 30 seconds), the running
restore is cancelled, its copy is removed, the item is `timed-out` with
`core.drill-timed-out` and the databases not reached yet are `timed-out` too.

**Outcome.** Items are `passed`, `failed`, `skipped`, `timed-out`, `cancelled`
or `not-reached`. The run is `succeeded` when every item passed,
`completed-with-errors` when some passed, `cancelled` when it was cancelled,
otherwise `failed`, also when there was nothing to drill
(`core.drill-nothing-to-drill`) or the target source no longer exists
(`core.drill-target-missing`). The operation (kind `drill`) ends in the same
state. Only one drill per source runs at a time (`core.drill-already-running`).

**Schedule.** `DrillScheduler` starts a drill when the next time of the plan
after the later of the service start and the last plan change has passed. A
start missed while the service was down is not made up. A paused source
(`pausedUntilUtc`) skips its scheduled drill. Drills still running when the
service stopped are marked `failed` with `core.restore-interrupted` at the
next start.

**Notifications.** Each database restore of a drill publishes the restore
events (`restore.failed`, `restore.completed-with-errors`, and with
`notify: always` also `restore.succeeded`) to the channels that carry restore
results; a database that failed before any restore started publishes
`restore.failed` with its reason.

**Report.** `GET /sources/{id}/drills/{runId}` gives per database the restored
point, the age of that point when the restore started (the data loss a real
restore would have had), the download, restore and check times, the total
time, the bytes downloaded, the check result, the condition the target was
left in and the backups used. The console prints it and writes it as CSV.

## 3. Retention

Retention ([storage.md](storage.md#4-retention)) runs per target. With jobs:

- The rule for an artifact is the rule of its job on that target
  (`targets[].retention`) when the job sets one, otherwise the target's rule.
  Each rule keeps its own restore points: a monthly job with 12 monthly points
  and a nightly job with 7 daily points do not thin each other out.
- A chain is one unit: a differential or log is kept as long as the full it
  depends on is kept, and a full is kept as long as anything kept depends on
  it, also when the rule of its own job would have deleted it: logs kept for
  14 days keep a weekly full whose own rule is 3 days. Logs and differentials
  are deleted before the full they depend on.
- A copy with a lock (`retainUntilUtc` in the future) is never deleted, and
  everything it depends on is kept with it.
- The newest successful backup of every database is never deleted, together
  with everything it depends on.

## 4. Computed numbers

`GET /sources/{id}/schedule-plan` computes the numbers below from the saved
jobs; `POST /sources/{id}/schedule-plan/evaluate` computes the same shape for
an unsaved set of jobs (and optionally an unsaved window and objective) without
storing anything. Times are in the schedule time zone; "this week" runs from
Monday 00:00 local time.

### 4.1 The week of this schedule

- `lanes`: per job, every planned start of the week.
- `averageDurationSeconds`: the mean duration of the job's last 30 succeeded
  runs (`runsAveraged`); absent when the job has not succeeded yet.
- `window`: the backup window as time ranges of the week.
- `otherSources`: the lanes of other sources whose staging directory is on the
  same volume (the volume is the longest mount point that contains the
  directory); `sharedStaging` names them with their typical start and end.
- `fulls`: for each full job, its typical start (the most common local start
  time), typical end (start plus average duration), whether both fall inside
  the window and the margin before the window closes.
- `overlaps`: the first time each lane, taken as start plus average duration,
  overlaps a lane of another source on the same staging volume. Lanes without
  an average duration are not compared.

### 4.2 Per target of a job

- `retention` and `retentionSource` (`job`, `target` or `default`), `lock`
  (whether the target can lock copies, the mode and days set on it).
- `storedBytes` and `oldestPointUtc`: committed copies of this job on the
  target, from the catalog.
- `projectedBytes` and `projectedRestorePoints` when the full history exists.
  Method: the job's starts over the span the rule can keep (the largest of
  daily + 1 days, (weekly + 1) weeks, (monthly + 1) times 31 days and
  (yearly + 1) times 366 days, capped at 3660 days; yearly points beyond are added
  one each) are fed through the same retention planner that deletes backups,
  which gives the number of kept points. For a differential or log job the
  count is the number of kept fulls of the full job that writes to the same
  target times the number of the job's starts per full start, because the
  chain rule keeps them as long as their full. A full that is kept only because
  a differential or log job on the same target still needs it is counted as
  well. The size of one run is the
  average stored size of the job's last 30 artifacts per database, or for
  databases without history the estimate in 4.4. `projectionIsEstimate` is
  true whenever any part comes from the estimate, and `projectionBasis` says
  which (`history-average` or `estimate`). The projection assumes database
  sizes stay as they are today.

### 4.3 What the jobs give you

- `objective`: the recovery objective stored on the source
  (`maxDataLossMinutes`, `maxDowntimeMinutes`, changed through
  `PUT /sources/{id}/objective`).
- `databases[].worstCaseLossSeconds`: the longest gap between two consecutive
  starts this week of the jobs that protect the database (its full jobs and,
  when it has a full job of the same unit, its differential and log jobs it
  is eligible for; a whole-server job protects every database).
  This is the data lost if the database fails just before a backup starts; it
  ignores the time the backup itself takes. `loss` groups databases with the
  same value.
- `outsideObjective`: the databases whose worst case is above the objective,
  or that nothing protects, with the reason: `job.no-job-covers`,
  `job.no-full-base` (only differential or log jobs cover it), the engine's
  ineligibility code (for example `sqlserver.recovery-model-simple` for a
  database a log job leaves out) or `job.schedule-too-sparse`.
- `longestRestore`: the most backups a restore can need this week: one full,
  one differential if a differential job covers the database, and the most log
  backups between two bases.
- `restoreDuration`: not served (`job.no-restore-drill`). Restores and drills
  are measured now (2.5), but the schedule plan does not use those measurements
  yet; the restore pane states its own estimate with its basis.
- `runsPerWeek`: planned starts this week by kind.
- `uploadBytesPerWeek` with `uploadBasis` and `uploadByJob`: per job, the bytes
  uploaded by its runs in the last 7 days when its history reaches back a week
  (`history`); otherwise the mean upload of its recent runs times its starts
  this week (`history-average`); otherwise the estimate in 4.4 times its starts
  times the number of targets it writes to (`estimate`). `uploadIsEstimate` is
  true unless every job is `history`.

### 4.4 Estimates

Used only where there is no history, and always flagged:

| Kind | Estimated size per database and run |
|---|---|
| full | 50 % of the database size (compression) |
| differential | 10 % of the full estimate |
| log | 0.5 % of the full estimate per hour of the job's interval |

The database sizes come from the source (listed live with a 20-second limit and
cached for 5 minutes; when the source cannot be reached, the sizes recorded in
the catalog are used and `unitsLive` is false).

## 5. Alerts

`alertAfterMinutes` is evaluated when the job or the overview is read: the job
carries `alert` (`job.no-recent-success`, since when, the threshold) and the
overview a warning `overview.job-no-recent-success` with the subject
`<source id>/<job id>`. A disabled job or source raises no alert.

The alert is also sent. A watcher evaluates every job once a minute; when a
job passes its threshold it publishes the notification event `backup.overdue`
once and marks the job (`backup_job_states.alerted_utc`). The mark is removed
when the alert no longer holds (a backup succeeded, the threshold was raised,
the job or source was disabled), so the next time the threshold passes the
event is sent again. The mark survives a restart: a job that was already
reported is not reported twice.

**Missed starts.** When the scheduler skips a start (`skipped-misfire`: seen
more than 5 minutes late by a job without `rules.runMissedStart`;
`skipped-running`: the previous run of the job was still running), it stores
the start and the reason (`backup_job_states.last_skipped_utc`,
`last_skip_reason`: `job.start-too-late` or `job.previous-run-running`) and
publishes the notification event `backup.missed`. Until a backup of the job
that started at or after the skipped start succeeds, the job carries
`missedStart` (code, text, how to fix it, the skipped start) and the overview
the warning `overview.job-start-missed` with the subject
`<source id>/<job id>`. A start skipped because the source is paused is not a
missed start. A job that has never had a start handled has no stored position,
so starts that fell into a stop before its first start are not reported.

While the service itself is stopped nothing can be sent; that case is covered
by the external heartbeat ([notifications.md](notifications.md#external-heartbeat)).

## 6. Migration of existing sources

The migration `BackupJobs` gives every existing source one job:

- id `full`, name `Full backup`, kind `full`, enabled;
- schedule `cron` with the source's former cron, or when it had none the
  global `schedule.cron`, or `0 0 3 * * ?`; read in the same time zone, so the
  starts are exactly the former ones;
- scope `all`, parallelism 1, no retry, no stop-after, no alert, the source's
  targets;
- `verifyAfterBackup` from the former `backup` settings section,
  `fullWhenChainBroken` true, `runMissedStart` false (the former scheduler
  skipped missed runs), `copyOnly` null (the SQL Server source setting
  `CopyOnly` still decides, as before).

Existing catalog artifacts and runs are attributed to that job. The source's
cron column is removed. "Back up now" (`POST /sources/{id}/runs`) keeps working:
without `jobId` it runs the source as before; with `jobId` it runs that job.
Configuration documents of versions 1 and 2 import with the same rule.
