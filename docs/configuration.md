# Configuration and persistence

Laganor has two kinds of configuration:

- **Bootstrap settings** are needed before the database can be opened, or
  describe where it is. They come from the configuration file and environment
  variables and are never stored in the database.
- **Stored settings** are everything an operator manages at run time: server
  profiles and the global settings sections. They live in the SQLite database
  `private/laganor.db` (see [data-directory.md](data-directory.md)) and are
  changed through the repositories (later through the API, the web UI and the
  command-line tool).

The split is defined in code by `Laganor.Persistence.Configuration.ConfigurationSplit`.

## Bootstrap settings

### Sources and precedence

Bootstrap settings are read, from lowest to highest precedence, from:

1. `laganor.json` in the data directory root (optional; JSON with comments and
   trailing commas allowed; at most 1 MiB). Laganor only reads this file; an
   administrator writes it.
2. Environment variables `LAGANOR_<Section>__<Key>`, with `__` separating the
   levels and array indexes, for example `LAGANOR_SERVER__LISTEN__0=0.0.0.0:8443`
   or `LAGANOR_SECRETS__PROTECTOR=env`. `LAGANOR_HOME` sets the data directory.
   The single-word variables `LAGANOR_VAULT_KEY`, `LAGANOR_VAULT_KEY_FILE`,
   `LAGANOR_VAULT_PROTECTOR` and `LAGANOR_LANG` are read by their owners and are
   never part of the configuration, so a vault key cannot leak through it.
3. The command line of `laganord`: `--home <dir>` and `--Section:Key=value` (or
   `--Section:Key value`), for example `--Server:Listen:0=127.0.0.1:9443`.

The network fields `Server:Listen`, `Server:Tls:Mode`, `Server:Tls:HostNames`,
`Server:Tls:CertificatePath`, `Server:Tls:KeyPath`, `Server:Tls:PasswordFile`,
`Server:Proxy:KnownProxies` and `Server:Proxy:KnownNetworks` have one more,
lowest-precedence source: `private/network.json`, which only the web console
and the API write (see
[network-and-tls.md](network-and-tls.md#changing-the-address-from-the-console)).
For these fields the command line and the environment win over `laganor.json`,
which wins over `private/network.json`, which wins over the defaults; a field
is taken as a whole from the first source that sets it, and fields set by the
first three are reported as locked. `BootstrapConfiguration.ReadNetworkFile`
accepts only those keys and a `Version` number; any other key stops start-up
with `core.bootstrap-unknown-key`.

The data directory itself comes from `--home`, then `LAGANOR_HOME`, then the
platform default ([data-directory.md](data-directory.md)); `laganor.json` is
looked up there and cannot set it.

**Unknown keys are refused**: a key in `laganor.json` or a `LAGANOR_..__..`
variable that is not in the table below stops start-up with exit code 2
(`core.bootstrap-unknown-key`), so a typo such as `Server:Listn` cannot silently
fall back to a default. Command-line keys are checked the same way when they
start with `Server`, `Logging`, `Secrets` or `Persistence`; other command-line
keys (for example `--environment`) are left to the hosting framework. A
malformed file stops start-up with `core.bootstrap-file-invalid`, an unreadable
one with `core.bootstrap-file-unreadable`. Error messages name the key, never
its value.

The command-line tool `laganor` reads `laganor.json` and the environment
variables the same way for its local commands (`setup-token`,
`reset-password`, `reset-second-factor`, `network show`, `network reset`,
`catalog rebuild`), so it opens the same vault and database as the service.

Example `laganor.json`:

```json
{
  "Server": {
    "Listen": [ "0.0.0.0:8443" ],
    "Tls": { "Mode": "self-signed", "HostNames": [ "backup.example.com" ] },
    "ShutdownGracePeriod": "00:05:00"
  },
  "Logging": { "Level": "Information", "File": { "RetainedDays": 60 } },
  "Secrets": { "Protector": "auto" }
}
```

### Keys

| Key or variable | Default | Meaning |
|---|---|---|
| `LAGANOR_HOME`, `--home` | per platform | data directory root |
| `Server:Listen:<n>` | `localhost:8443` | listen addresses, see [network-and-tls.md](network-and-tls.md) |
| `Server:Tls:Mode` | `self-signed` | `self-signed`, `provided` or `none` |
| `Server:Tls:HostNames:<n>` | machine name | names in the self-signed certificate |
| `Server:Tls:CertificatePath`, `Server:Tls:KeyPath`, `Server:Tls:PasswordFile` | | files of a provided certificate |
| `Server:Proxy:KnownProxies:<n>`, `Server:Proxy:KnownNetworks:<n>` | none | reverse proxies whose forwarded headers are trusted |
| `Server:ShutdownGracePeriod` | `00:01:00` | how long shutdown waits for running backups before cancelling them (at most 6 hours) |
| `Logging:Level` | `Information` | `Verbose`, `Debug`, `Information`, `Warning`, `Error` or `Fatal` |
| `Logging:Overrides:<category>` | see below | level per logger category prefix |
| `Logging:Console:Format` | `auto` | `auto`, `text`, `json`, `systemd` or `off` |
| `Logging:File:Enabled` | `true` | rolling log files in `private/logs` |
| `Logging:File:MaxFileSizeBytes` | 10485760 | a file rolls over at this size |
| `Logging:File:RetainedFileCount` | 31 | older files are deleted |
| `Logging:File:RetainedDays` | 30 | files older than this are deleted |
| `Logging:EventLog:Enabled`, `Logging:EventLog:Level` | on as a Windows service; `Warning` | Windows Event Log, see [monitoring.md](monitoring.md#operating-system-log) |
| `Logging:Syslog:Host`, `Logging:Syslog:Port`, `Logging:Syslog:Protocol`, `Logging:Syslog:Facility`, `Logging:Syslog:Level` | off; 514; `udp`; `daemon`; `Information` | syslog server, see [monitoring.md](monitoring.md#syslog) |
| `Secrets:Protector`, `Secrets:KeyFile`, `Secrets:LockTimeout` | | secret vault, see [secret-vault.md](secret-vault.md) |
| `Secrets:KeyCacheMinutes` | 60 | how long a vault key unwrapped by a key management service is kept in memory, 0 to 1440 ([secret-vault.md](secret-vault.md#45-key-management-services)) |
| `Secrets:AwsKms:KeyId`, `Region`, `ServiceUrl` | none | the `aws-kms` protector |
| `Secrets:AzureKeyVault:KeyId`, `Algorithm` | none, `RSA-OAEP-256` | the `azure-key-vault` protector |
| `Secrets:HashiCorpTransit:Address`, `KeyName`, `Mount`, `Namespace`, `TokenFile`, `RoleId`, `SecretIdFile`, `AuthMount`, `CaFile` | `Mount` `transit`, `AuthMount` `approle` | the `hashicorp-transit` protector; files hold the token or the AppRole secret ID, never the settings themselves |
| `Secrets:GcpKms:KeyName` | none | the `gcp-kms` protector |
| `Secrets:PrivateDirectoryAccounts:<n>` | none | accounts that are expected to have access to `private/` besides SYSTEM, Administrators and the current account (Windows only) |
| `LAGANOR_VAULT_PROTECTOR`, `LAGANOR_VAULT_KEY`, `LAGANOR_VAULT_KEY_FILE`, `CREDENTIALS_DIRECTORY` | | vault key sources |
| `Persistence:DatabasePath` | `private/laganor.db` | overrides the database file |
| `Persistence:BusyTimeout` | `00:00:10` | how long a writer waits for another writer |
| `private/network.json` | none | network fields saved from the web console, see above |

Durations use the invariant `[d.]hh:mm:ss` format.

## The server host

`laganord` composes Core, Platform, Persistence, the SQL Server engine and the
file system storage provider ([storage.md](storage.md)).

### Start-up sequence and exit codes

Start-up runs these stages in order and stops at the first failure with a
typed error, a one-line message on standard error naming the stage and the
code, and a non-zero exit code:

| Stage | Does | Exit code |
|---|---|---|
| bootstrap | reads and validates the bootstrap settings, including the TLS and listen rules | 2 |
| data directory | creates the root with its own ACL or mode if missing, creates and hardens `private/`, refuses a `private/` owned by a foreign account, takes the exclusive lock `private/locks/server.lock` for as long as the server runs (a second server on the same data directory stops with `server.data-directory-in-use`), creates `staging/` and `private/logs`, starts writing log files | 3 |
| vault | opens the secret vault, creating it on first start | 4 |
| database | creates or migrates the database (with a safety copy before migrating) | 5 |
| keyring | checks for an active backup key; a missing key is logged as a setup state, not a failure | 6 |
| identity | decides whether setup is required and prepares the setup token | 7 |
| TLS | loads or creates the certificate | 8 |
| scheduler | starts the job scheduler, which reads the jobs of every source and the last start it handled per job | 9 |
| listener | binds the listen addresses; an address in use is `server.listen-failed` | 10 |

An unexpected failure exits with 1. Error messages never contain secret values;
they pass through the same redaction as the logs.

### Run modes

The same binary runs as a console application, a Windows service (service name
`laganord`) or a systemd service with `Type=notify` (readiness is reported once
the listener is up, stopping follows `SIGTERM`). The mode is detected
automatically by `Laganor.Platform`; nothing needs to be configured.

```ini
[Service]
Type=notify
User=laganor
ExecStart=/usr/lib/laganor/laganord
TimeoutStopSec=120
LoadCredentialEncrypted=laganor-vault-key:/etc/credstore.encrypted/laganor-vault-key
```

Keep `TimeoutStopSec` (systemd) longer than `Server:ShutdownGracePeriod` plus
about 45 seconds, so the service manager does not kill a backup that is being
cancelled cleanly.

### Graceful shutdown

On stop, Laganor stops accepting requests, stops the scheduler (no new runs
start), then waits up to `Server:ShutdownGracePeriod` for running backups.
Backups still running after that are cancelled through their cancellation token
and get up to 30 seconds to clean up and record a cancelled run; then the
process exits.

### Logging

Logs are structured (Serilog) and go to the console and to rolling files in
`private/logs/laganord-<date>.log`, one JSON object per line (compact log event
format with the rendered message). Files roll over daily and at
`Logging:File:MaxFileSizeBytes`, and are deleted after
`Logging:File:RetainedFileCount` files or `Logging:File:RetainedDays` days. They
inherit the permissions of `private/`. Log lines are written in UTC.

The console format is chosen automatically: plain text in a console, the
systemd format (`<priority>` prefixes, no timestamps, one line per event) under
systemd so that journald records priorities, and no console output as a Windows
service.

Default levels: `Information`, with `Warning` for `Microsoft`,
`Microsoft.AspNetCore`, `Microsoft.EntityFrameworkCore`, `System.Net.Http` and
`Quartz`, and `Information` for `Microsoft.Hosting.Lifetime`.

Serilog was chosen over the built-in providers because the framework has no
file provider; rolling files with size and age limits would otherwise be custom
code. Serilog and its sinks are Apache-2.0 licensed.

**Redaction.** Every event passes a redaction stage before it reaches any sink:
property values whose name looks sensitive (containing `password`,
`passphrase`, `secret`, `token`, `credential`, `connectionString`, `apiKey`,
`privateKey`, `authorization`, `cookie`, `csrf`, or ending in `key`) are
replaced by `[redacted]`; in all other text (messages, templates, properties
and exception messages and stack traces) `key=value` and `"key": "value"` pairs
with such keys, `Bearer`/`Basic` credentials, passwords in URLs, PEM private
key blocks and Laganor tokens (`lgn_`, `lgs_`) are masked. This is a safety net:
code still must not log secrets.

### Scheduler

The scheduler starts the backup jobs of every enabled source; jobs, their
schedules, missed starts, pause, backup window and concurrency are specified in
[jobs-and-chains.md](jobs-and-chains.md#13-scheduler). It is a hosted service
driven by `TimeProvider` (no scheduling library): it sleeps until the next due
start, at most 15 minutes, and wakes at once when sources, jobs or settings
change through the repositories. Schedules are read in the IANA time zone
`Schedule.TimeZone`; `Schedule.Enabled = false` stops all scheduled starts.

**No overlap**: two runs of the same job never overlap; a due start of a job
that is still running is skipped and logged. Runs of different jobs share the
limits `Schedule.MaxConcurrentRuns` (default 4) and
`Schedule.MaxConcurrentRunsPerSource` (default 2, at most 64 each); a start
beyond them waits in a first-in first-out queue.

**Misfire policy.** A start that could not run within 5 minutes of its time
(the process was stopped, busy or suspended) is skipped and logged, unless the
job asks to run missed starts (`rules.runMissedStart`); such a job runs once
for all of its missed starts. The last start handled is stored per job in
`backup_job_states`, so this also holds across restarts.

### Health and system information

`GET /healthz` is unauthenticated and returns only `{"status":"ok"}`.

`GET /api/v1/system/info` (any signed-in user or token) returns:

| Field | Content |
|---|---|
| `product`, `version`, `hostName`, `operatingSystem`, `startedUtc`, `uptimeSeconds`, `runMode`, `setupRequired` | `hostName` is the machine name of the server; `operatingSystem` is `windows`, `linux` or `macos` |
| `dataDirectory` | root path, free bytes on its volume (`freeBytes`, null when unknown); for `private/` and `staging/` the path, whether the check passed, and finding codes |
| `database` | whether it exists and is current, applied and pending migration counts, latest migration |
| `vault` | protector, format version, number of secrets, error code |
| `keyring` | whether an active key exists, its key id, number of keys |
| `network` | listen addresses, whether any is reachable from the network, TLS mode, number of trusted proxies, certificate source, subject, SHA-256 fingerprint, validity and names |
| `scheduler` | state, whether scheduling is enabled, time zone, the concurrency limits and how many runs are running and waiting, servers currently backing up, per job the server, job id, name and kind, the schedule in canonical form (`cron`), time zone, next and previous start and whether its source is paused |

It never contains secret values or secret names.

### Clock check

`GET /api/v1/system/clock` (read policy) compares the clock of this machine
with a time server through a minimal SNTP client (one UDP request of 48 bytes,
3-second timeout, no dependency). It answers the server's UTC time, `state`
and the measured `offsetSeconds`:

| State | Meaning |
|---|---|
| `synchronised` | the offset is at most 5 seconds (`skewThresholdSeconds`) |
| `skewed` | the offset is larger than 5 seconds; the overview shows `overview.clock-skewed` |
| `unreachable` | the time server did not answer, the name did not resolve or the answer was invalid |
| `disabled` | the check is turned off; no request is sent |

The settings section `clock` holds `enabled` (default `true`) and `server`
(default `pool.ntp.org`, a host name or address with an optional `:port`).
Results are cached per server for one minute, so the endpoint cannot be used to
flood the time server; changing the server measures again. The overview uses
only the cached result and never sends a request. This SNTP query and the
daily check for [new versions](#new-versions) are the only outbound traffic
Laganor starts on its own; turn both off in closed networks.
Notification channels and the external heartbeat send only to addresses an
administrator stored, and the heartbeat is off until it is switched on. Single
sign-on talks only to the identity provider an administrator configured, and
only while it is switched on or an administrator runs its test.

### New versions

Once a day, starting three minutes after Laganor starts, the server downloads
the release announcement `release.json` and its signature `release.json.sig`
from the address in the settings section `updates` and compares the version
with its own. The request is a plain HTTPS `GET` with the user agent `Laganor`:
it carries no identifier, version or other detail of the installation, and no
cookie. The section holds `enabled` (default `true`) and `feed` (default
`https://github.com/logonsys/laganor/releases/latest/download/release.json`;
an `https` address without user name, query or fragment, `updates.feed` is the
validation field path). The signature is read from the same address with
`.sig` appended, so a mirror on your own server needs both files.

The announcement is read only when its ECDSA P-256 signature (SHA-256, DER)
matches one of the public keys built into Laganor (`ReleaseKeys` in
`Laganor.Core`); the private key exists only as a secret of the release
workflow. A document that does not verify, is larger than 64 KB, or does not
match schema 1 is refused as a whole, so a changed or substituted announcement
can neither claim a version nor point at a file. A build without a built-in key
(a development build) sends no request at all.

`GET /api/v1/system/updates` (read policy) answers the last result without
sending a request; `POST /api/v1/system/updates/check` (administer) checks now,
at most once a minute. Both answer `state`, `currentVersion`, and once an
announcement was read `latestVersion`, `published`, `security`, `notes` (the
release page) and `checkedUtc`, with `error` for the last three states:

| State | Meaning |
|---|---|
| `current` | this is the newest version |
| `available` | a newer version is out; `security` is true when its changelog section has a *Security* heading |
| `unchecked` | no check has run since Laganor started |
| `disabled` | the check is turned off, or this build has no key (`error` `updates.no-key`); no request is sent |
| `unreachable` | the announcement could not be downloaded (`updates.unreachable`) |
| `invalid` | the announcement was refused (`updates.signature-invalid`, `updates.document-invalid`, `updates.too-large`, `updates.feed-invalid`) |

A newer version adds `overview.update-available` (information) or, when it
fixes security problems, `overview.security-update-available` (warning) to the
overview, with the version as subject, and is logged once per version. Laganor
only reports a new version: an administrator installs it (the MSI, deb or rpm
of the new version, or a new container image), and the data stays in place.

### Time zone for schedules

The settings section `schedule` holds `timeZone`, the IANA time zone in which
job schedules are read (default `UTC` when the section was never written),
`enabled`, `cron` (the schedule of the default job of a source created through
the API without a schedule, default `0 0 3 * * ?`), `maxConcurrentRuns` and
`maxConcurrentRunsPerSource` (1 to 64; `schedule.maxConcurrentRuns` and
`schedule.maxConcurrentRunsPerSource` are the validation field paths).
`GET /api/v1/system/time-zones` (read policy) lists the valid IANA ids with
their current UTC offsets and `machine`, the zone of this machine converted to
an IANA id (UTC when it has none); the setup wizard preselects it.

## Stored settings

`LaganorOptions` is the in-memory shape the rest of Laganor reads through
`IOptionsMonitor<LaganorOptions>`. With `AddLaganorPersistence()` that monitor
is `DatabaseOptionsMonitor`: `CurrentValue` is built from the database, and
`OnChange` listeners run after every successful write through
`IServerProfileRepository`, `ISettingsRepository` or `IConfigurationTransfer`
in the same process. A `Laganor` section in the configuration file, or
`services.Configure<LaganorOptions>(...)`, has no effect once persistence is
registered. A write that fails (validation, conflict, busy database) does not
notify.

| `LaganorOptions` member | Stored as |
|---|---|
| `Servers` | rows of `server_profiles`, each with its jobs from `backup_jobs` |
| `Backup` | settings section `backup` |
| `Encryption` | settings section `encryption`: besides the format settings, `escrowWarning` (warn on the overview until the escrow copy of every needed key is confirmed, default on), `escrowReconfirm` and `escrowReconfirmMonths` (ask for a new confirmation after that many months, default off and 6), `rotationEnabled` and `rotationIntervalMonths` (rotate the active key that many months after it was created, default off and 12) |
| `Schedule` | settings section `schedule` |
| `Retention` | settings section `retention` |
| `History` | settings section `history` (run history retention, default 400 days) |
| `Security` | settings section `security`: session idle and absolute timeouts, account lockout threshold, base and maximum duration, `requireSecondFactor`, `minimumPasswordLength` and `apiTokenMaxLifetimeDays` (see [Sign-in rules](identity-and-access.md#sign-in-rules)) |
| `Clock` | settings section `clock`: whether the clock is checked against a time server, and the server |
| `Heartbeat` | settings section `heartbeat`: `enabled` (default `false`), `intervalMinutes` (1 to 1440, default 5), `allowHttp`, `withholdOnAlarm`; the address is the vault secret `heartbeat-url` ([notifications.md](notifications.md#external-heartbeat)) |
| `MailServer` | settings section `mailServer`: `host`, `port` (default 587), `security` (`starttls`, `tls`, `none`), `user` and `from` of the mail server that e-mail channels with `server: system` use; the password is the vault secret `mail-server-password` ([notifications.md](notifications.md#mail-server)) |
| `Updates` | settings section `updates`: `enabled` and `feed` of the daily check for [new versions](#new-versions) |
| `Sso` | settings section `sso`: the identity provider, claims, role mappings and password sign-in rule of single sign-on; the client secret is the vault secret `sso-client-secret` ([identity-and-access.md](identity-and-access.md#single-sign-on)) |

Storage targets are not part of `LaganorOptions`: they are rows of
`storage_targets`, managed through `IStorageTargetRepository` and read by the
backup pipeline through `IStorageTargetStore`; see [storage.md](storage.md). A
server profile lists the ids of the targets it writes to in `storageTargets`
(empty: every enabled target).

Notification channels are not part of `LaganorOptions` either: they are rows of
`notification_channels`, managed through `INotificationChannelRepository`; see
[notifications.md](notifications.md).

A settings section is one JSON document with a schema version. A section that
was never written reads as its defaults with version 0. Reading a document with
a schema version this build does not know fails with
`persistence.settings-schema-unsupported`.

### Optimistic concurrency

Every server profile and settings section has a `Version`, starting at 1 and
increased by every write. An update or delete passes the version it read; if
someone else wrote in between, the call fails with
`persistence.concurrency-conflict` and changes nothing. Creating a settings
section that does not exist yet uses version 0.

### Secrets

The database never holds a password, key or token. Server profiles hold the
*name* of a secret in the vault (`PasswordSecretName`).
Engine settings whose key looks like a secret (`password`, `token`,
`credential`, ...) are rejected with `persistence.secret-value-not-allowed`;
use a `...SecretName` key that names a vault secret instead. Storage target
settings are checked the same way at any depth of their JSON
(`storage.secret-value-not-allowed`); a target's secrets live only in the vault
under `storage-<target id>-<secret name>`. Notification channels follow the
same rule with `notify-<channel id>-<field>`. The address of the external
heartbeat is the vault secret `heartbeat-url`, and the password of the mail
server is the vault secret `mail-server-password`.

## Database

SQLite through EF Core, one file, used by one server process.

| Setting | Value | Why |
|---|---|---|
| `journal_mode` | `WAL` | readers do not block the writer and vice versa |
| `synchronous` | `FULL` | every commit is durable across power loss; write volume (configuration changes, one row per backup run, audit records) is far too low for the cost to matter, and an acknowledged audit record must not disappear |
| `foreign_keys` | on | run rows cascade to their per-database rows |
| `busy_timeout` | `Persistence:BusyTimeout` | a second writer waits instead of failing at once; after the timeout it fails with `persistence.database-busy` |

Microsoft.Data.Sqlite has no truly asynchronous I/O: an `...Async` call that
waits for a busy database blocks its thread for up to the busy timeout.

### Time

All timestamps are stored as **INTEGER milliseconds since the Unix epoch, UTC**
(`UtcMillisecondsConverter`). This sorts and compares correctly in SQL, so
ordering and range queries run in the database regardless of the offset the
value had in memory, and the values are readable with
`datetime(column / 1000, 'unixepoch')`. Values read back have offset zero and
millisecond precision; durations are stored as milliseconds as well.

### Migrations and start-up

The schema is created and upgraded only by `IDatabaseInitializer.InitializeAsync`,
which the host calls at start-up. Repositories never create or migrate the
database; using them before initialization fails with
`persistence.database-not-initialized`.

`InitializeAsync`:

1. creates `private/` (hardened) and the database file (private permissions)
   if they are missing;
2. refuses to continue with `persistence.database-newer-than-code`
   (`DatabaseVersionException`) if the database has a migration this build does
   not know, so an older Laganor never runs against a newer schema;
3. switches the database to WAL;
4. if migrations are pending on an existing database, writes a consistent copy
   to `laganor.db.pre-migration-<yyyyMMddTHHmmssfffZ>` (SQLite online backup)
   before applying them;
5. applies the pending migrations.

`GetStatusAsync` reports applied, pending and unknown migrations without
changing anything.

To add a migration (the `dotnet-ef` tool is pinned in `dotnet-tools.json`):

```sh
dotnet tool restore
dotnet ef migrations add <Name> --project src/Laganor.Persistence --startup-project src/Laganor.Persistence --output-dir Migrations
```

Then remove the generated comments and `#pragma` lines; the folder is marked
as generated code in `.editorconfig`, so analyzers do not run on it.

### Schema

| Table | Purpose | Notable columns and indexes |
|---|---|---|
| `server_profiles` | one row per server profile | `id` (primary key), `name`, `normalized_name` (unique; trimmed, NFKC, upper-case invariant display name), connection columns with `connection_password_secret_name`, `database_selection` and `engine_settings` as JSON, `storage_target_ids` (JSON array, `[]` for every enabled target), `backup_window` (JSON or null: `days`, `from`, `to`), `objective_max_data_loss_minutes`, `objective_max_downtime_minutes`, `paused_until_utc`, `version` |
| `backup_jobs` | backup jobs of a source | primary key `(source_id, id)`, `source_id` (cascade from `server_profiles`), `name`, `normalized_name` (unique per source), `kind` (`full`, `differential`, `log`), `enabled`, `schedule`, `scope`, `rules`, `retry` and `targets` (JSON; target retention as in `storage_targets.retention`), `parallelism`, `stop_after_seconds`, `alert_after_seconds`, `created_utc`, `updated_utc`, `version` |
| `drill_runs` | one row per restore drill: source, trigger, who, when, outcome, error code, settings (JSON: target, selection, check, time limit) and items (JSON per database: drill database, restore run id, outcome, error code, accepted warnings), `version`; indexes on `(source_id, started_utc)` and `outcome` |
| `restore_runs` | one row per console restore: source, engine, database, target source and database, mode, point, options, steps (JSON: artifact, kind, target, times, download bytes), sizes, outcome, failed phase and step, error code and detail (English, truncated to 2000 characters), condition, check result, whether staging was removed, who, when, phase timings in milliseconds, `version`; no foreign keys, so the history survives deleted sources; indexes on `(source_id, started_utc)`, `(target_source_id, started_utc)`, `(engine_id, outcome, finished_utc)` |
| `backup_job_states` | the last start the scheduler handled per job | primary key `(source_id, job_id)` (cascade from `backup_jobs`), `last_scheduled_utc`, `last_started_utc`, `last_skipped_utc` and `last_skip_reason` (the latest scheduled start that did not run, and why), `alerted_utc` (when the overdue alarm of the job was sent; empty while no alarm is open), `version`; written with atomic upserts that never move `last_scheduled_utc` or `last_skipped_utc` backwards |
| `settings` | one row per settings section | `section` (primary key), `schema_version`, `document` (JSON), `version` |
| `backup_runs` | one row per backup run | `server_id`, `job_id`, `job_name`, `job_kind`, `stop_reason`, `trigger` (`scheduled`, `manual`, `missed`), `outcome` (`succeeded`, `completed-with-errors`, `failed`, `cancelled`), `started_utc`, `finished_utc`, counts, `started_by` (user name of a manual run, null for the schedule), `retention_error` (code when retention after the backup failed); indexes on `(started_utc, id)`, `(server_id, started_utc)`, `(outcome, started_utc)`, `(trigger, started_utc)` |
| `backup_run_databases` | one row per database in a run | `run_id` (cascade), `ordinal` (unique per run), `status` (`success`, `partial`: stored on some of the targets, `failed`: stored nowhere), paths, `plain_sha256`, storage object, `size_bytes`, `duration_ms`, error fields, `backup_kind` (the kind taken), `attempts`, `chain_code`, `artifact_id` (indexed, the catalog artifact; not a foreign key, so history and catalog can be pruned independently), `copies` (JSON: per-target outcome) |
| `audit_log` | append-only audit records | `sequence` (primary key, contiguous from 1), `occurred_utc`, actor, `action`, target, `outcome`, `detail` (JSON), `source_address`, `previous_hash`, `hash` |
| `users` | local user accounts | `id`, `user_name`, `normalized_user_name` (unique; trimmed, NFKC, upper-case invariant), `display_name`, `role` (`administrator`, `operator`, `viewer`), `enabled`, `password_hash` (PBKDF2 verifier, never the password), `created_utc`, `updated_utc`, `password_changed_utc`, `last_sign_in_utc`, `failed_sign_in_count`, `lockout_until_utc`, `language` (`en`, `tr` or null), `second_factor_enabled_utc`, `second_factor_last_step` (last accepted TOTP step, never the secret), `version`; index on `(role, enabled)` |
| `recovery_codes` | recovery codes of the second sign-in step | `id`, `user_id` (cascade), `code_hash` (SHA-256, never the code), `created_utc`, `used_utc`; unique `(user_id, code_hash)` |
| `setup_state` | one row: progress of the first-time setup | `id` (always 1), `escrow_skipped_utc`, `escrow_skipped_by`, `network_confirmed_utc`, `network_confirmed_by`, `authenticator_requested`, `finished_utc`, `finished_by`, `version` |
| `sessions` | browser sessions | `id`, `token_hash` (SHA-256 of the cookie value, unique), `user_id` (cascade), `created_utc`, `last_seen_utc`, `source_address`, `user_agent` |
| `storage_targets` | storage targets | `id` (primary key, never changes), `name`, `normalized_name` (unique), `kind` (indexed), `settings` (JSON, non-secret), `enabled`, `retention` (JSON or null: the tiers `keepDaily`, `keepPerDay`, `keepWeekly`, `keepMonthly`, `keepYearly`, or the day rule `days` and `keepLastPerUnit`), `bandwidth_limit_bytes_per_second`, `bandwidth_window` (JSON or null: `days`, `from`, `to`), `retry` (JSON), `created_utc`, `updated_utc`, `version` |
| `notification_channels` | notification channels | `id` (primary key, never changes), `name`, `normalized_name` (unique), `kind`, `settings` (JSON, non-secret), `enabled`, `language`, `events` (JSON list), `source_ids` (JSON list or null), `created_utc`, `updated_utc`, `version`; secrets live in the vault as `notify-<id>-<field>` |
| `notification_deliveries` | one row per message sent or given up | `id`, `channel_id` (indexed, no foreign key: the log outlives a deleted channel), `channel_name`, `channel_kind`, `event_kind`, `source_id`, `outcome`, `error_code`, `detail` (at most 300 characters, never an address or a secret), `attempts`, `occurred_utc`, `finished_utc`; the newest 200 per channel are kept |
| `catalog_artifacts` | backup artifacts | `artifact_id` (primary key), `source_id`, `engine_id`, `unit`, `unit_kind`, `backup_kind`, `method_id`, `started_utc`, `finished_utc`, `plaintext_size`, `plaintext_sha256`, `encrypted`, `key_id` (public key id), `chunk_size`, `product_version`, `parent_artifact_id` (the artifact a differential or log depends on), `copy_only`, `job_id`, `engine_metadata` and `parts` (JSON); indexes on `(source_id, unit, started_utc)` and `started_utc` |
| `catalog_copies` | one row per artifact and target | `id`, `artifact_id` (cascade), `target_id`, `state` (`uploading`, `committed`, `failed`, `deleted`, `missing`), `manifest_key`, `data_object_key` (storage object names), `ciphertext_size`, `ciphertext_sha256`, `parts` (JSON), `created_utc`, `committed_utc`, `state_changed_utc`, `error_code`, `retain_until_utc`; unique `(artifact_id, target_id)`, index `(target_id, state)` |
| `key_escrows` | escrow state per encryption key | `key_id` (primary key, public key id), `exported_utc`, `exported_by`, `confirmed_utc`, `confirmed_by`, `version`; never key material or passphrases |
| `check_acknowledgements` | warnings and checks that did not run, acknowledged when a source was saved from the console | `id`, `source_id` (cascade from `server_profiles`), `kind`, `finding` (check codes), `acknowledged_by`, `acknowledged_utc`, `version`; unique `(source_id, kind, finding)` |
| `storage_target_acknowledgements` | warnings and checks that did not run, acknowledged when a storage target was saved from the console | `id`, `target_id` (cascade from `storage_targets`), `kind`, `finding`, `acknowledged_by`, `acknowledged_utc`, `version`; unique `(target_id, kind, finding)` |
| `source_check_runs` | the last check run of each saved source | `source_id` (primary key, cascade from `server_profiles`), `run_utc`, `started_by`, `checks` (JSON: kind, status, finding, arguments, detail of each check; localized when read), `errors`, `warnings`, `version` |
| `api_tokens` | API tokens | `id`, `user_id` (cascade), `name`, `token_prefix` (non-secret display prefix), `token_hash` (SHA-256, unique), `role`, `created_utc`, `expires_utc`, `last_used_utc`, `last_used_address`, `revoked_utc` |

The identity tables were added by the migration `Identity`; the storage and
catalog tables, `server_profiles.storage_target_ids` and the two new
`backup_run_databases` columns by `StorageCatalog`. Existing profiles get an
empty target list and existing run rows have no artifact.
`backup_job_states.last_skipped_utc`, `last_skip_reason` and `alerted_utc` were added by the migration `JobAlarmState`. `key_escrows` was added by the migration `KeyEscrows`; `recovery_codes`,
`setup_state` and the user columns `language`, `second_factor_enabled_utc` and
`second_factor_last_step` by `SetupAndSecondFactor`; `check_acknowledgements` by `CheckAcknowledgements`; `storage_targets.bandwidth_window` and `storage_target_acknowledgements` by `StorageTargetConsole`. Existing targets keep their day rule and have no window, so their behaviour does not change. `backup_runs.started_by`, `backup_runs.retention_error` and `source_check_runs` were added by `BackupConsole`; older runs have neither. `BackupJobs` added `backup_jobs`, `backup_job_states`, the window, objective and pause columns of `server_profiles`, the job columns of `backup_runs`, `backup_run_databases.backup_kind` (`full` for older rows), `attempts` (1), `chain_code`, and `catalog_artifacts.copy_only` and `job_id`; it gave every source the job `full` with the source's former schedule, attributed existing runs and artifacts to it and removed `server_profiles.cron` (see [jobs-and-chains.md](jobs-and-chains.md#6-migration-of-existing-sources)). `RestoreRuns` added `restore_runs`. `RestoreDrills` added `drill_runs` and `server_profiles.restore_drill` (the drill plan as JSON, empty for existing sources, which keep drills off).
`catalog_artifacts.key_id`, `key_escrows.key_id`, `catalog_copies.manifest_key` and
`catalog_copies.data_object_key` hold public key ids and storage object names
and are also listed in `SecretColumnGuardTests`. `password_hash`, `token_hash`, `code_hash` and `token_prefix` are the only columns whose names look secret; they hold one-way hashes or a public prefix and are listed in `SecretColumnGuardTests`.

Enumerations are stored as stable kebab-case names, not numbers. Run history
does not reference `server_profiles`, so history survives deleting a profile.

## Run history

`IRunHistoryStore` (also registered as Core's `IRunHistory`) stores each
`BackupRunReport` as rows, queries by server, time range (`[from, to)`),
outcome and trigger with offset paging (newest first, at most 500 per page),
lists the runs of one source with the artifacts they wrote (`ListKeysAsync`,
used to group the catalog by run), reads several runs by id, and prunes runs
older than `History.RetentionDays` (`PruneAsync`) or a given cutoff.

The outcome of a run is derived from its report:

| Outcome | When |
|---|---|
| `cancelled` | the run was cancelled |
| `failed` | the run stopped before backing anything up (`failure`: `connection-failed`, `no-storage-target`, `unknown-engine`, `backup-method-unsupported`, `nothing-selected` when the selection holds no database, `run-already-in-progress`), or no database was stored on any target |
| `completed-with-errors` | at least one database failed or was stored on only some of the targets (`partial`), and at least one was stored |
| `succeeded` | every database was stored on every usable target |

A failure of the retention that follows the backup does not change the
outcome; it is recorded in `retention_error` and shown with the run.

`IRestoreRunStore` keeps the console restores in `restore_runs`
([jobs-and-chains.md](jobs-and-chains.md#25-restoring-from-the-console)):
a row is written when a restore starts (outcome `running`) and finished with
its outcome; at start-up rows still `running` are marked `failed` with
`core.restore-interrupted`. They are not pruned with the run history.

## Audit log

`IAuditLog` appends records and queries them by time, actor and action (exact
or prefix), newest first. It is tamper-evident:

- Each record's `hash` is HMAC-SHA256, keyed with the vault secret
  `audit-chain-key` (32 random bytes, created on first use), over the record's
  fields and the previous record's hash (32 zero bytes for the first record).
- `VerifyAsync` walks the chain and reports the first break: a sequence gap, a
  `previous_hash` that does not match, or a `hash` that does not match.
- `SaveChanges` refuses modified or deleted audit records
  (`persistence.audit-record-immutable`), and the triggers
  `trg_audit_log_no_update` and `trg_audit_log_no_delete` refuse `UPDATE` and
  `DELETE` from any connection.

What this does not protect against: someone with the vault key can rewrite the
whole chain, and removing records from the end of the log leaves a shorter but
valid chain. Detecting truncation needs an anchor outside the database (for
example the last sequence and hash in notifications or in an external log).

Canonical form of a record (big-endian; a string field is `0x00` for null or
`0x01 || uint32 length || UTF-8 bytes`):

```
0x01 || int64 sequence || int64 occurred_utc (ms) || actor_id || actor_name || action
     || target_type || target_id || outcome || detail || source_address || previous_hash (32 bytes)
```

## Export and import

`IConfigurationTransfer` exports all server profiles, all storage targets, all
notification channels and every settings section (defaults for sections never written) as one JSON
document and imports such a document into an empty database:

```json
{
  "format": "laganor-configuration",
  "version": 5,
  "exportedUtc": "2026-12-01T08:00:00+00:00",
  "productVersion": "1.0.0",
  "servers": [ { "id": "erp", "name": "ERP", "engine": "sqlserver", "connection": { "passwordSecretName": "db-password-erp", ... }, "storageTargets": [ "nas" ], "jobs": [ { "id": "full", "name": "Full backup", "kind": "full", "schedule": { "repeat": "cron", "cron": "0 0 3 * * ?" }, ... } ], "window": null, "objective": null, ... } ],
  "storageTargets": [ { "id": "nas", "name": "NAS", "kind": "filesystem", "settings": { "root": "\\\\nas\\backups" }, "enabled": true, "retention": { "keepDaily": 7, "keepWeekly": 5, "keepMonthly": 12, "keepYearly": 0 }, "bandwidthLimitBytesPerSecond": 40000000, "bandwidthWindow": { "days": ["monday", "friday"], "from": "08:00:00", "to": "18:00:00" }, "retry": { ... } } ],
  "notificationChannels": [ { "id": "ops", "name": "Operations", "kind": "email", "settings": { "host": "smtp.example.com", "port": 587, "security": "starttls", "from": "laganor@example.com", "to": [ "ops@example.com" ] }, "enabled": true, "language": "en", "events": [ "backup.failed", "restore.failed" ], "sourceIds": null } ],
  "settings": { "retention": { "schemaVersion": 1, "value": { "localDays": 3, ... } }, ... },
  "secretNames": [ "db-password-erp", "storage-nas-password" ]
}
```

The document contains secret names, never secret values. `secretNames` (version 5)
lists the names of the secrets that had a value at export time, of the source
passwords, storage targets and notification channels in the document; it is
left out when the vault was not available. No secret value is ever exported;
all of them must be set again after an import, and the import answers with the
list of them (`secretsToEnter`). The imported names are kept in the table
`imported_secrets` (names only, replaced by the next import), so that the
recovery steps still know after a restart which values are missing. The recovery procedure that uses this is in
[recovery.md](recovery.md). The delivery log is not exported. Import accepts
versions 1 to 7 (version 6 and older have no drill plan per server, so drills
stay off; version 5 and older have no secret sources and references;
version 4 and older have no `secretNames` list; version 1 has no storage targets; versions 1 to 3 have no
notification channels, and their former settings section `notifications` is
ignored;
versions 1 and 2 have a `cron` per server instead of jobs, and each server gets
the job `full` with that cron or the document's schedule cron, as the
migration does),
validates the whole document first (format, version, every profile, job,
target, channel and section, duplicate ids and names, provider settings; a
channel may name only sources of the same document) and writes everything in
one transaction, or nothing. Importing into a database that already has
profiles, storage targets or notification channels fails with
`persistence.import-target-not-empty`. Settings that already exist, for
example the time zone and clock check stored by the setup wizard, are replaced
by the sections in the document (their `Version` goes up by one); sections the
document does not have keep their current value.

## Error codes

| Code | Meaning |
|---|---|
| `persistence.database-newer-than-code` | the database was migrated by a newer Laganor |
| `persistence.database-not-initialized` | the database file or its schema is missing |
| `persistence.database-busy` | another writer held the database longer than the busy timeout |
| `persistence.validation-failed` | `PersistenceValidationException`; `Errors` lists field and `persistence.value-*` code (or the `storage.*` / `<kind>.*` code of a storage target setting) |
| `persistence.value-immutable` | a field that cannot change, such as the kind of a storage target |
| `persistence.not-found`, `persistence.already-exists`, `persistence.duplicate-name` | profile lookups and uniqueness |
| `persistence.concurrency-conflict` | the expected version is not the current one |
| `persistence.settings-schema-unsupported`, `persistence.settings-document-invalid` | a stored settings document cannot be read |
| `persistence.audit-record-immutable` | an attempt to change or delete an audit record |
| `persistence.import-target-not-empty`, `persistence.import-document-invalid`, `persistence.import-version-unsupported` | import |
| `identity.user-name-taken`, `identity.last-administrator`, `identity.setup-already-completed`, `identity.too-many-tokens` | user, session and token stores |
| `core.bootstrap-unknown-key`, `core.bootstrap-file-invalid`, `core.bootstrap-file-unreadable`, `core.bootstrap-value-invalid` | bootstrap configuration |
| `core.no-storage-target` | a run was refused because its source has no enabled, valid storage target |
| `core.copy-failed`, `core.cancelled` | a copy of a backup failed on at least one target; a copy was cancelled |
| `core.manifest-invalid`, `core.manifest-version-unsupported`, `core.manifest-too-large`, `core.manifest-unencrypted`, `core.manifest-mismatch` | manifests ([manifest-format.md](manifest-format.md)) |
| `core.artifact-not-found`, `core.no-copy-available`, `core.hash-mismatch` | restore |
| `notify.*` | notification channel validation and delivery failures ([notifications.md](notifications.md)), for example `notify.setting-required`, `notify.insecure-address`, `notify.unreachable`, `notify.rejected` |
| `storage.*` | storage contract errors and target validation ([storage.md](storage.md)), for example `storage.invalid-key`, `storage.not-found`, `storage.unavailable`, `storage.object-immutable`, `storage.integrity-mismatch`, `storage.secret-value-not-allowed`, `storage.unknown-provider`, `storage.target-not-found`, `storage.target-disabled` |
| `azure-blob.*` | Azure Blob Storage provider settings and errors ([storage-azure-blob.md](storage-azure-blob.md)), for example `azure-blob.container-not-found`, `azure-blob.blob-archived`, `azure-blob.immutability-not-enabled`, `azure-blob.clock-skew` |
| `filesystem.*` | file system provider settings and keys, for example `filesystem.root-required`, `filesystem.root-missing`, `filesystem.unsupported-key`, `filesystem.link-refused`, `filesystem.case-collision` |
