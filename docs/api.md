# REST API v1

All endpoints live under `/api/v1`, take and return JSON (property names in
camelCase, enumerations as kebab-case strings) and require an authenticated
caller unless they are marked anonymous. Authentication, roles, sessions, CSRF
and API tokens are described in [identity-and-access.md](identity-and-access.md);
this document describes the conventions every resource follows and lists the
endpoints. The machine-readable description is `GET /api/v1/openapi.json`
(administer); `OpenApiContractTests` checks that every route is in it, with its
policy, and that responses match the documented schemas. A copy of the document
is kept in `src/Laganor.Web/api/openapi.json`, from which the web console
generates its TypeScript types; `WebConsoleTests` fails when the copy differs
from what the server produces (see [web-ui.md](web-ui.md)).

## Conventions

### Policies

Every endpoint names one policy; the OpenAPI document carries it in the
`x-laganor-policies` extension of each operation.

| Policy | Who | Used for |
|---|---|---|
| `laganor.read` | viewer and above | reading resources, runs, operations, the catalog and the overview |
| `laganor.operate` | operator and above | starting and cancelling runs, restores, checks and probes; reading one's own audit records |
| `laganor.administer` | administrator | changing configuration, keys, deletions, retention and rebuild, configuration export and import, the whole audit log |
| `laganor.session` | browser sessions only | combined with administer for the escrow export |

`AuthorizationMatrixTests` calls every route as every kind of caller
(anonymous, viewer, operator, administrator, administrator token, viewer token).

### Errors

Errors are `application/problem+json`:

```json
{
  "type": "urn:laganor:problem:catalog.copy-immutable",
  "title": "The copy is immutable until its retention date has passed.",
  "status": 409,
  "code": "catalog.copy-immutable",
  "traceId": "...",
  "errors": [{ "field": "settings.bucket", "code": "storage.setting-required", "message": "..." }],
  "diagnostics": [{ "code": "storage.failed", "severity": "error", "message": "...", "fix": "..." }],
  "retainUntilUtc": "2027-01-01T00:00:00+00:00"
}
```

- `code` is stable and namespaced (`<family>.<name>`); clients branch on it.
  `title` is the localized message (English or Turkish after
  `Accept-Language`). `errors` lists validation failures with a field path
  (`connection.port`, `engineSettings.SslMode`, `secrets.access-key`,
  `retention.localDays`). `diagnostics` and `retainUntilUtc` appear only when
  they apply.
- Engine, storage, restore, encryption and keyring failures pass through with
  their own code (`core.*`, `storage.*`, `<engine id>.*`, `<storage kind>.*`):
  a storage failure is 502 (or 409 for an immutable object), an unsupported
  engine capability 409, a keyring or escrow error 400, 404 or 409.
- Every code the server itself produces has English and Turkish text in
  `ApiText(.tr).resx`. Diagnostic codes are described by the engine's own
  resources (PostgreSQL, MySQL and MariaDB), then by `ApiText`, and otherwise
  by the generic `diagnostic.unknown` text; the code is always present.

### Diagnostics and severity

Validation and checks return diagnostics `{ code, severity, message, field?, fix? }`
with severity `error`, `warning` or `information`. Only errors block: a storage
target with warnings (for example `s3.tls-verification-disabled`) is valid and
usable, and the warnings are shown on the target and by its validation.
Preflight checks map `error`, `warning` and `ok`/`skipped` to the three
severities and carry a fix text for errors and warnings when one exists.

### Optimistic concurrency

Single-resource responses carry `ETag: "<version>"`. Every change to a source,
storage target or settings section needs `If-Match` with that value: missing
gives 428 `api.precondition-required`, stale gives 412
`api.precondition-failed`. A settings section that was never written has
version 0. Catalog records have no version: they are written by backups and
maintenance, and deleting a copy is idempotent.

### Lists

Lists are paged with `?offset=&limit=` (default 0 and 50, at most 500) and
return `{ "items": [], "offset", "limit", "total" }`; out-of-range values give
`api.paging-invalid`. Ordering is fixed: runs newest first by start time then
id, catalog artifacts newest first by start time then artifact id, audit
records by descending sequence, operations newest first. Filters are explicit
query parameters; an unknown enumeration value or a time range whose end is
not after its start is a validation error on that parameter. Small fixed sets
(sources, storage targets, keys, engines, storage kinds, settings sections) are
returned as plain arrays.

### Secrets are write-only

Passwords, storage secrets, administrative credentials and escrow passphrases
are accepted in request bodies, stored in the secret vault (or used once and
forgotten) and never returned or logged. Responses only say whether each named
secret is set:

```json
"secrets": [{ "name": "secret-access-key", "set": true }]
```

On update, a missing secret is unchanged, an empty string deletes it. Audit
records name the secret that changed, never its value.

Instead of a value, a secret of a source, storage target or notification
channel (and of their drafts) can point at an
[external secret source](external-secrets.md): send
`"secretReferences": { "<field>": { "sourceId", "path", "field" } }` (the field
of a source is `password`). A reference replaces a stored value and a typed
value replaces a reference; sending both for one field is a validation error.
The secret state then carries the reference, never a value:

```json
"secrets": [{ "name": "password", "set": true, "reference": { "sourceId": "corp-vault", "path": "apps/erp/database", "field": "password" } }]
```
`AdministrationApiTests.NoEndpointReturnsOrLogsASecretValue` drives every
secret-accepting endpoint and searches all responses, the log and the audit
log for the values.

### Operations

Long work is started with a `POST` that answers `202 Accepted` with an
operation and `Location: /api/v1/operations/{id}`:

```json
{ "id": "op-...", "kind": "backup", "state": "running", "sourceId": "erp", "startedBy": "admin", "createdUtc": "...", "cancelRequested": false }
```

Kinds: `backup`, `restore`, `globals-restore`, `verify`, `retention`, `sweep`,
`rebuild`, `preflight`, `probe`. States: `running`, then `succeeded`, `failed`
(with `errorCode`), `completed-with-errors` (with `errorCode`) or `cancelled`.
`errorMessage` is the localized text of `errorCode`, produced in the language
of the request. The finished operation carries its `result` and, for backups,
the `runId` in the run history.

A backup operation ends in the state of its run (see
[configuration.md](configuration.md#run-history)): `succeeded`, `failed` when
the run failed or stored nothing, `completed-with-errors` when some databases
or some targets failed, `cancelled`. `errorCode` is the first reason found: the
run's failure (`core.connection-failed`, `core.no-storage-target`,
`core.nothing-selected`, ...), otherwise the code of the first failed copy
(for example `filesystem.root-missing`, `storage.access-denied`), otherwise the
first failed database. The `result` (`RunResultDto`) carries the outcome, the
counts of stored, failed and partly stored databases, the retention error code
and every database with its copies.

While an operation runs, `progress` holds the data of its last `progress` or
`copy` event, so a page opened in the middle of a run shows the current state
at once.

- `GET /api/v1/operations/{id}` polls it.
- `GET /api/v1/operations/{id}/events` is a Server-Sent Events stream. Each
  event has an increasing `id`, an `event` type (`state`, `progress`, `check`,
  `copy`, `completed`) and `data` `{ id, type, occurredUtc, data }`. Backup
  progress carries the phase, unit, index and total, bytes, the percent of the
  phase, `runPercent` (an estimate for the whole run that never goes back:
  backing up is 60 % of a database, checksum and encryption 5 %, the upload
  the rest, averaged over the targets; retention starts at 96 %) and the
  storage target for per-copy events. Backup progress is throttled: an event
  is sent when the phase, the database or `runPercent` changes, and otherwise
  at most once a second. Restore progress carries the phase and bytes. The stream ends after `completed`. A client resumes with the
  `Last-Event-ID` header (or `?lastEventId=`) and receives only later events;
  a comment line keeps idle connections open.
- `POST /api/v1/operations/{id}/cancel` (operate) requests cancellation; a
  finished operation answers 409 `operation.already-finished`. It is audited
  as `operation.cancel-requested`; the end is audited as `operation.finished`
  with the state. A cancelled backup deletes its partial staging file and
  any uploaded data object of the cancelled copy; the catalog keeps the copy
  as `failed` with `core.cancelled`, and the database is not listed in the
  run.

Only one run of the same job runs at a time (the run lock that scheduled runs
use as well), and a run without a job (`POST /sources/{id}/runs` without
`jobId`) is exclusive per source: a second start answers 409
`run.already-running`. Different jobs of one source may run at the same time
within the concurrency limits of the `schedule` settings section. Backup
operations carry `jobId` and `jobName`; scheduled runs are operations too, and a run that
waits for a free slot first emits the state event `queued`. Restores and
verifications of the same artifact, and maintenance of the same storage target,
are exclusive in the same way (`operation.conflict`). Operations are kept in
memory, the last 500 finished ones; a restart forgets them, but backup runs
stay in the run history and every operation's outcome is in the audit log
(`operation.finished`). Shutdown cancels running operations.

### Audit

Every change is audited with the actor (user id and name), the client address
and the outcome; failures record the error code. Records never contain secret
values. Actions added by the API:

| Action | When |
|---|---|
| `source.created`, `source.updated`, `source.deleted`, `source.enabled`, `source.disabled`, `source.provisioned`, `source.preflight-started` | sources |
| `source.check-acknowledged` | a warning or a check that did not run was acknowledged in a source draft or in the last check run of a saved source (kind, finding, status; a refused acknowledgement is recorded as a failure with its code) |
| `source.staging-share-tested`, `source.staging-share-script-created` | a draft's staging share was tested (share, success, code) or its setup script was created (machine, share, account, mode); never a password |
| `source.staging-fix-applied` | the staging fix was applied for a source draft: scenario, account, share, folder, the commands that ran and the commands that undo them, and `appliedBy: cli` when `laganor local staging apply` ran them; failures carry the error code and what ran before it |
| `storage-target.created`, `.updated`, `.deleted`, `.enabled`, `.disabled` (written by the repository, with the actor name), `storage-target.probe-started` | storage targets |
| `storage-target.preflight-started`, `storage-target.saved-from-draft` | checks started for a storage target draft; a target saved from a draft, with its kind, whether it was enabled, the names (never the values) of the secrets moved to the vault, whether checks ran, how many failed and how many were acknowledged |
| `storage-target.check-acknowledged` | the warnings of a storage target draft were acknowledged (the checks, as `kind/finding`) or the acknowledgement was withdrawn |
| `source.drill-changed`, `drill.requested`, `drill.started`, `drill.finished` | the drill plan changed (its settings, never secrets); a drill was started by hand (with the operation) or by the schedule (actor `scheduler`), and finished with outcome, error and how many databases passed |
| `storage-target.authorized` | an account was connected to a storage target draft (or the connection failed, with the reason code); actor, source address, the draft's kind; never the granted token |
| `settings.updated` | a settings section, target id is the section name |
| `restore.started` (source restore), `restore.refused`, `restore.finished` | console restores ([Restores](#restores)): who, the source, database, point, target source and database, mode, drill, check, file placement and chosen folders, the artifacts used and the acknowledged warnings; refusals with the error code (`Denied` for an operator who tries to replace); the finish with outcome, condition, error, failed phase and step and the check result. Never passwords, keys or connection strings |
| `run.started`, `restore.started`, `restore.globals-started`, `catalog.verify-started`, `catalog.retention-started`, `catalog.sweep-started`, `catalog.rebuild-started` | operations started |
| `operation.cancel-requested`, `operation.finished` | operation life cycle, with kind, state and error |
| `catalog.copy-deleted`, `catalog.delete-refused`, `catalog.copies-marked` | early deletion and forced target deletion |
| `catalog.hold-set`, `catalog.hold-released` | legal hold of a backup |
| `catalog.download-prepared`, `catalog.artifact-downloaded` | download of a decrypted backup |
| `catalog.copy-started` | copy of a backup to another target |
| `key.created`, `key.rotated`, `key.imported`, `key.escrow-exported`, `key.escrow-confirmed` | encryption keys |
| `configuration.exported`, `configuration.imported` | configuration transfer |
| `notification-channel.created`, `.updated`, `.deleted`, `.enabled`, `.disabled` (written by the repository, with the actor name; the detail names the kind and which secrets changed, never their values), `notification-channel.tested` (outcome and error code) | notification channels |
| `heartbeat.address-set`, `heartbeat.address-cleared`, `heartbeat.tested` (failure outcome with the error code when the request was not accepted) | the address is never part of the record |
| `mail-server.password-set`, `mail-server.password-cleared`, `mail-server.tested` (with the outcome and error code of the test message) | the password is never part of the record |
| `support-bundle.created` | detail: number of files and whether logs were cut |
| `job.created`, `job.updated`, `job.deleted`, `job.enabled`, `job.disabled` | backup jobs; target id `<source id>/<job id>`, the detail names the changed fields |
| `job.run-started` | a job was run by hand |
| `source.objective-changed`, `source.window-changed`, `source.paused`, `source.resumed` | recovery objective, backup window and pause of a source |
| `source.direct-write-enabled`, `source.direct-write-disabled` | direct write to storage turned on (with the target, whether the database server encrypts natively, and `laganorEncryption: false`) or off; the actor is the person who accepted the risks |

## Endpoints

| Method and path | Policy | Notes |
|---|---|---|
| `GET /engines` | read | registered engines in display order: display name, default port, sign-in modes (`service-account`, `password`) with the localized label of the password mode, whether encryption is a choice and which setting holds a certificate authority file, the localized label of the per-database detail (`Recovery model` for SQL Server), backup methods, capabilities, whether globals can be restored, settings schema |
| `GET /storage-kinds` | read | registered storage providers in display order: capabilities, settings schema, secret names and a `description` with the localized display name, the connection fields (name, field kind, localized label and hint, required, default, localized choices, monospace, advanced, the choice it depends on, whether it is a secret), the protection the kind offers (kind, localized switch label, mode and days settings, localized modes with hints, suggested days, or for kinds that cannot lock a text and what to do instead), the parallel-upload and storage-class settings with their values and localized labels, whether it verifies a host key and whether it has a minimum access policy |
| `GET /sources` | read | all sources |
| `POST /sources` | administer | create; `id` optional (derived from the name), `password` write-only; the source gets the job `full` with the optional `cron` or the global schedule cron |
| `GET /sources/{id}` | read | with ETag |
| `PUT /sources/{id}` | administer | `If-Match`; fields left out keep their value; `cron` is refused with `api.value-not-allowed` (schedules belong to jobs); `password: ""` removes the password; `storageTargets` is the list of storage targets the source writes to (`[]`: every enabled target, including ones added later); each entry must name an existing target once (`source.storage-target-unknown`, `persistence.value-duplicate` on `storageTargets[i]`); a change is recorded in the `source.updated` audit detail |
| `DELETE /sources/{id}` | administer | `If-Match`; refused while a backup runs; removes the stored password; history and catalog stay |
| `POST /sources/{id}/enable`, `/disable` | administer | `If-Match` |
| `POST /sources/test-connection` | operate | tests unsaved settings; an optional `password` is used once. Without one, the stored password of the source named by `id` is used only when engine, host, port, user and engine settings equal the saved source |
| `POST /sources/{id}/test-connection` | operate | tests the saved source |
| `GET /sources/{id}/acknowledgements` | read | warnings acknowledged when the source was saved from a draft, with who and when |
| `GET /sources/{id}/units` | operate | databases, schemas and the globals unit with size, state, the engine's localized detail (`detailText`, with the column label in `detailLabel`) and whether the selection includes them, plus the engine environment |
| `GET /sources/{id}/protection` | read | what protects the source, answered from the catalog, the run history, the targets and the keyring: the targets it writes to with whether each is usable and, if not, the reason; whether encryption is on and the active key; latest and earliest restore point, number of restore points, plain and stored bytes; the last run and the last run that stored something; the running backup operation; the summary of the last check run; per database the latest restore point; the restore points of the last 7 days |
| `GET /sources/{id}/backups` | read | the backups of the source grouped by run, newest first, paged: each group is a run from the history (outcome, trigger, who started it, times, failure and retention error with localized reasons) with one item per database: status, failed phase, reason, duration, the catalog artifact (sizes, checksum, key) and its copies per target (state, size, attempts, lock date, reason, and for committed copies the retention rules that keep it with their dates, whether it is the newest of its database and whether it has expired). Catalog artifacts without a run in the history (pruned history, rebuilt catalog) form groups of their own |
| `GET /sources/{id}/runs/{runId}` | read | one group of the list above; 404 for a run of another source |
| `GET /sources/{id}/checks` | read | the last check run of the source (time, who ran it, the checks with localized texts, counts) and the acknowledgements; a source added from the console starts with the check run of its draft |
| `POST /sources/{id}/checks/acknowledgements` | administer | `{ kind, finding }` of a warning or a check that did not run in the last check run; 409 `source.check-not-acknowledgeable` otherwise; audited |
| `POST /sources/{id}/preflight` | operate | operation; result: checks with finding, severity, message and fix; the run is kept as the source's last check run |
| `POST /sources/{id}/provision` | administer | creates the backup login where the engine supports it (SQL Server: `db_backupoperator` in each selected database and `CREATE ANY DATABASE`, which `RESTORE VERIFYONLY` needs to verify backups); the administrative credential is used once and never stored; `newLoginPassword` is stored as the source password when provisioning succeeds |
| `POST /sources/{id}/runs` | operate | operation; optional `units` limits the run to named units; optional `jobId` runs that job (404 for an unknown job) |
| `GET /storage-targets` | read | with secret state and warnings |
| `POST /storage-targets` | administer | create; `secrets` write-only; `retention` is tiered (`keepDaily`, `keepPerDay`, `keepWeekly`, `keepMonthly`, `keepYearly`) or the day rule (`days`, `keepLastPerUnit`); `bandwidthWindow` (`days`, `from`, `to` as `HH:mm`) limits `bandwidthLimitBytesPerSecond` to a time window in the schedule time zone |
| `GET /storage-targets/{id}` | read | with ETag |
| `PUT /storage-targets/{id}` | administer | `If-Match` |
| `DELETE /storage-targets/{id}` | administer | `If-Match`; 409 `storage-target.has-copies` while copies exist; `?force=true` marks them `missing` with `storage.target-deleted` and records `catalog.copies-marked` |
| `POST /storage-targets/{id}/enable`, `/disable` | administer | `If-Match` |
| `POST /storage-targets/validate` | operate | validates unsaved settings; diagnostics with severity |
| `POST /storage-targets/{id}/validate` | operate | validates the saved target |
| `POST /storage-targets/{id}/probe` | operate | operation; write, read and delete probe |
| `GET /storage-targets/{id}/access-policy` | administer | the narrowest access the account Laganor uses needs (`mediaType`, `fileName`, `content`, `scope`, `notes`); 409 `target-draft.access-policy-not-supported` for kinds without one |
| `GET /storage-targets/{id}/acknowledgements` | read | warnings acknowledged when the target was saved from a draft, with who and when |
| `GET /settings` | read | sections with version |
| `GET /settings/{section}` | read | `schedule`, `retention`, `backup`, `encryption`, `history`, `security`, `clock`, `heartbeat`; with ETag |
| `PUT /settings/{section}` | administer | `If-Match`; validated with field paths such as `schedule.cron` |
| `GET /runs` | read | run history; filters `sourceId`, `jobId`, `state` (`succeeded`, `completed-with-errors`, `failed`, `cancelled`), `from`, `to` |
| `GET /runs/{id}` | read | per-unit results and per-copy outcomes; who started the run, the job (`jobId`, `jobName`, `jobKind`), `stopReason` when the job's stop-after limit ended it, per database the kind taken (`backupKind`), `attempts` and the `chain` reason when the chain decided anything, the counts of stored, failed and partly stored databases, and `reason` objects (`code`, localized `message` and `fix`, redacted technical `detail`) for the run failure, the retention error, every failed database and every failed copy |
| `GET /operations` | read | filters `kind`, `state`, `sourceId` |
| `GET /operations/{id}` | read | |
| `GET /operations/{id}/events` | read | Server-Sent Events |
| `POST /operations/{id}/cancel` | operate | |
| `GET /catalog/artifacts` | read | filters `sourceId`, `unit`, `unitKind`, `backupKind`, `targetId`, `state` (copy state), `from`, `to`, `keyId` |
| `GET /catalog/artifacts/{id}` | read | with copies and engine metadata; `compression` (`zstd`) and `decodedSize` when Laganor compressed the backup, in which case `plaintextSize` and `plaintextSha256` are those of the compressed file |
| `DELETE /catalog/artifacts/{id}` | administer | early deletion of all copies; 409 `catalog.newest-artifact-protected` for the newest successful artifact of its unit, 409 `catalog.copy-immutable` with `retainUntilUtc` |
| `GET /catalog/artifacts/{id}/context` | read | what the catalog pane shows about one backup beyond the artifact: the run that took it with its job, trigger and who started it (absent for a backup registered by a catalog rebuild), its parent in the chain, the number of stored backups that depend on it per kind, and per stored copy the retention standing (rules, newest, expiry) |
| `POST /catalog/artifacts/{id}/download` | administer | operation that fetches a stored copy, checks and decrypts it into the private temporary folder and answers `{ downloadId, fileName, size, expiresUtc }`; audited as `catalog.download-prepared` |
| `GET /catalog/downloads/{downloadId}` | administer | streams the prepared file once to the administrator who prepared it and removes it; anyone else and any second request get 404; a file not fetched within 30 minutes is removed, and leftovers are removed at start-up; audited as `catalog.artifact-downloaded` |
| `POST /catalog/artifacts/{id}/copies/{targetId}` | operate | operation that copies the backup to a target that does not hold it yet; optional body `{ fromTargetId }` names the stored copy to read first. 404 for an unknown target, 409 `core.copy-already-there`, `core.copy-in-progress`, `core.copy-same-target` or `storage.target-disabled`. The result is `{ artifactId, fromTargetId, toTargetId, size, retainUntilUtc }`; audited as `catalog.copy-started` |
| `PUT /catalog/artifacts/{id}/hold`, `DELETE /catalog/artifacts/{id}/hold` | administer | sets or releases the legal hold of a backup and answers the artifact with `heldUtc` and `heldBy`; retention never deletes a held backup or the backups it depends on, and early deletion answers 409 `catalog.artifact-held`; audited as `catalog.hold-set` and `catalog.hold-released` |
| `DELETE /catalog/artifacts/{id}/copies/{targetId}` | administer | one copy; the last committed copy of the newest artifact is protected |
| `POST /catalog/artifacts/{id}/copies/{targetId}/verify` | operate | operation; downloads that copy, checks hash and decryption, and runs the engine's native verification where available; a passing verification records `verifiedUtc` on the copy (absent until a copy was verified) |
| `POST /catalog/targets/{targetId}/retention` | administer | operation; applies retention to that target for every source |
| `POST /catalog/targets/{targetId}/sweep` | operate | operation; consistency sweep; `deleteOrphans: true` needs an administrator |
| `POST /catalog/targets/{targetId}/rebuild` | administer | operation; rebuilds the catalog from the target's manifests |
| `POST /restores` | operate | operation; restores a database artifact as a new database on a source of the same engine; `options` may set the engine's restore settings (`restoreOption` in the settings schema) |
| `POST /restores/globals` | administer | operation; restores a globals artifact (PostgreSQL roles and tablespaces, MySQL and MariaDB accounts) through the engine's own call; `confirmation` must repeat the source id |
| `GET /keys` | administer | id, state, creation time, number of artifacts encrypted with it, escrow state; never key material |
| `GET /keys/summary` | administer | everything the Encryption keys pane shows: each key with the period it was in use, its backups, escrow state, who created it and how, the sources and storage targets that use it and `neededUntil` (computed from the retention of the backups that still need it); the vault location and protector; the rotation settings with the next rotation time; the last proof that a backup opened elsewhere, absent when there is none |
| `GET /keys/reference/{file}` | administer | the format description and the reference decryption script shipped with the server, as downloads; only the two fixed file names are served |
| `DELETE /keys/{id}?confirmation={id}` | administer | removes a retired key that no stored backup needs; 409 `key.still-needed` while a backup copy needs it, the active key is never removable; the confirmation must repeat the key id; its escrow record goes with it |
| `POST /keys/rotate` | administer | creates the first key, or a new active key that retires the previous one |
| `POST /keys/{id}/escrow` | administer and session, rate-limited | returns a passphrase-protected escrow copy once as a download; the passphrase is not stored |
| `POST /keys/{id}/escrow/confirm` | administer, rate-limited | the caller sends the copy and passphrase back; the server checks that it opens and holds this key, records who confirmed and when, and forgets both |
| `POST /keys/import` | administer, rate-limited | imports an escrow copy; `activate` makes it the active key |
| `GET /audit` | operate | filters `from`, `to`, `actor`, `action` (prefix, for example `source.`), `targetType`, `targetId`, `outcome` (`success`, `failure`, `denied`); operators see only their own records |
| `GET /audit/verification` | administer | hash-chain verification |
| `GET /configuration/export` | administer | the secret-free configuration document ([configuration.md](configuration.md#export-and-import)) |
| `POST /configuration/import` | administer | imports it into an empty installation; answers with `sources`, `storageTargets`, `notificationChannels` and, for documents of version 5 and later, `secretsToEnter` (owner type, id, name and kind, and the field of every named secret) |
| `GET /system/recovery` | administer | the recovery steps ([recovery.md](recovery.md)): `activeKey`, `keys`, `configurationEmpty`, `sources`, every secret that has a value or was named by the last configuration import, with `present`, and every storage target with its committed `copies` in the catalog |
| `POST /system/support-bundle` | administer | a zip file for a support request ([recovery.md](recovery.md#support-bundle)) |
| `GET /overview` | read | status page data, see below |
| `GET /metrics` (not under `/api/v1`) | read | Prometheus metrics as text ([monitoring.md](monitoring.md#metrics)) |
| `GET /system/clock` | read | clock check against the configured time server, cached for one minute ([configuration.md](configuration.md#clock-check)) |
| `GET /system/updates` | read | the result of the last check for new versions, without sending a request ([configuration.md](configuration.md#new-versions)) |
| `POST /system/updates/check` | administer | checks for a new version now; a result less than a minute old is answered from the cache |
| `GET /system/heartbeat` | read | the external heartbeat ([notifications.md](notifications.md#external-heartbeat)): `state`, `addressSet`, `addressHost`, `lastAttemptUtc`, `lastSentUtc`, with a failure `errorCode`, `message` and `fix`, and `openAlarms` (jobs past their alert threshold; absent before the first evaluation). The address itself is never returned |
| `PUT /system/heartbeat/address` | administer | body `{ address }`; stores the address in the vault. An `http` address needs `allowHttp` in the `heartbeat` settings (`notify.insecure-address`) |
| `DELETE /system/heartbeat/address` | administer | removes the stored address |
| `POST /system/heartbeat/test` | administer | sends one request now, also while the heartbeat is switched off or withheld, and answers with the state |
| `GET /system/mail-server` | read | `configured` (host and sender are set in the `mailServer` settings) and `passwordSet`; the password itself is never returned |
| `PUT /system/mail-server/password` | administer | body `{ password }`; stores the password of the mail server account in the vault |
| `DELETE /system/mail-server/password` | administer | removes the stored password |
| `POST /system/mail-server/test` | administer | body `{ to }`; sends one test message through the mail server and answers with the delivery. 409 `notify.mail-server-not-set` while it is not set up |
| `GET /system/time-zones` | read | IANA time zones with their current offsets and the zone of this machine |
| `GET /system/machine` | administer | facts about the machine Laganor runs on: host name, domain, kind (`stand-alone`, `domain-member`, `domain-controller`, `linux`, `mac-os`, `container`), the account of the service and how it appears on the network |
| `GET /system/network` | administer | effective network configuration with the source of every field; ETag is the file version |
| `POST /system/network/preview` | administer and session | validates a proposed configuration; URL and certificate fingerprint |
| `PUT /system/network` | administer and session | `If-Match`; saves to `private/network.json` and rebinds without a restart ([network-and-tls.md](network-and-tls.md#changing-the-address-from-the-console)) |
| `GET /setup/progress`, `PUT /setup/escrow-skip`, `PUT /setup/authenticator`, `POST /setup/finish` | administer (changes: and session) | first-time setup wizard ([identity-and-access.md](identity-and-access.md#first-run-setup)) |

### Backup jobs

Jobs, chains, retention and the computed numbers are specified in
[jobs-and-chains.md](jobs-and-chains.md). Job changes need `If-Match` with the
job's version; objective, window and pause change the source and need the
source's version.

| Method and path | Policy | Notes |
|---|---|---|
| `GET /sources/{id}/jobs` | read | the source's jobs with the schedule time zone and offset, `pausedUntilUtc`, `window`, `objective` and `sourceVersion`; per job its fields, the targets it stores in (`storedIn`), the number of databases in scope, `lastRun` and `lastSuccess` (outcome, trigger, times, duration, counts, failed databases, reason, and for differential and log jobs `fullInstead`, the number of databases that took a full backup because the chain was broken, with the first `chainReason`), `nextRunUtc`, the running operation, `alert` and `missedStart` (a skipped scheduled start with no successful backup since: `code`, `message`, `fix`, `scheduledUtc`) |
| `POST /sources/{id}/jobs` | administer | create; `id` optional (derived from the name); fields as in jobs-and-chains.md section 1; validation codes on field paths such as `schedule.cron`, `rules.copyOnly` (`job.copy-only-full-only`, `job.copy-only-unsupported`), `kind` (`job.kind-unsupported`), `targets[i].targetId` (`job.target-unknown`); 409 for a duplicate id or name |
| `GET /sources/{id}/jobs/{jobId}` | read | one job, with ETag |
| `PUT /sources/{id}/jobs/{jobId}` | administer | `If-Match`; fields left out keep their value; `clearStopAfter` and `clearAlertAfter` remove the limits |
| `DELETE /sources/{id}/jobs/{jobId}` | administer | `If-Match`; history and catalog keep the job id |
| `POST /sources/{id}/jobs/{jobId}/enable`, `/disable` | administer | `If-Match` |
| `POST /sources/{id}/jobs/{jobId}/runs` | operate | operation; runs the job now, also when it is disabled or outside the window; 409 `run.already-running` while the job runs |
| `GET /sources/{id}/job-options` | read | per kind whether the engine supports it, the units it can cover (`units`: `database`, `instance`), what it means, the reason when not, and how many databases can take it; per database the kinds it cannot take with the engine's reason; whether copy-only exists; the targets; the parallelism limit |
| `GET /sources/{id}/schedule-plan` | read | the computed numbers for the saved jobs: `week`, `keep` per job and target, `give` |
| `POST /sources/{id}/schedule-plan/evaluate` | read | the same for an unsaved set: `jobs` (job requests; `id` optional), optional `window` and `objective`; nothing is stored; validation codes on `jobs[i]....` |
| `PUT /sources/{id}/objective` | administer | `If-Match` (source); `maxDataLossMinutes`, `maxDowntimeMinutes` (1 to 525600, or null) |
| `PUT /sources/{id}/backup-window`, `DELETE /sources/{id}/backup-window` | administer | `If-Match` (source); `days`, `from`, `to` (`HH:mm`; a window may cross midnight) |
| `POST /sources/{id}/pause`, `DELETE /sources/{id}/pause` | administer | `If-Match` (source); `untilUtc` must be in the future (`job.pause-in-past`) |
| `POST /schedules/preview` | read | the next `count` (1 to 100, default 10) starts of an unsaved `schedule` in the schedule time zone (`utc` and `local`) and its `canonical` form |
| `GET /sources/{id}/chains` | read | per database the current chain: `intact`, `breaks` (code, localized message, artifact, time), `base`, `members` (artifact, kind, times, parent, copy-only, job), earliest and latest restorable time, and per target whether the chain is complete there |
| `GET /sources/{id}/chains/{unit}/restore-plan` | read | `pointInTimeUtc` and `targetId` optional; the steps (full, differential, logs) with artifact, kind, times, sizes, target and key, whether the plan stops at the point, the counts and the bytes to download; 404 `chain.unit-not-found` when the catalog has no backup of the database, 422 `core.no-restore-point` when no stored chain reaches the point (before the earliest restorable time, or not stored on the requested target) |

Example `GET /sources/erp/jobs/full` (shortened):

```json
{
  "id": "full", "sourceId": "erp", "name": "Full backup", "kind": "full", "enabled": true,
  "schedule": { "repeat": "cron", "days": [], "at": "00:00", "interval": 0, "cron": "0 0 3 * * ?", "canonical": "0 0 3 * * ?" },
  "scope": { "mode": "all", "databases": [] }, "parallelism": 1,
  "rules": { "onlyInWindow": false, "verifyAfterBackup": true, "fullWhenChainBroken": true, "runMissedStart": false, "copyOnly": null },
  "retry": { "attempts": 0, "delayMinutes": 0 }, "alertAfterMinutes": 1560,
  "targets": [], "storedIn": [{ "id": "nas", "name": "NAS" }], "databaseCount": 4,
  "lastRun": { "id": 41, "outcome": "succeeded", "trigger": "scheduled", "startedUtc": "2026-12-02T03:00:00Z", "durationMilliseconds": 812000, "succeeded": 4, "failed": 0, "partial": 0, "total": 4, "failedUnits": [] },
  "nextRunUtc": "2026-12-03T03:00:00Z", "version": 3
}
```

Example answer of `POST /sources/erp/schedule-plan/evaluate` (shortened):

```json
{
  "sourceId": "erp", "timeZone": "Europe/Istanbul", "unsaved": true,
  "week": {
    "lanes": [{ "jobId": "full", "kind": "full", "starts": ["2026-11-30T00:00:00Z"], "averageDurationSeconds": 2460, "runsAveraged": 30, "durationBasis": "history" }],
    "window": [{ "startUtc": "2026-11-30T19:00:00Z", "endUtc": "2026-12-01T03:00:00Z" }],
    "fulls": [{ "jobId": "full", "typicalStart": "03:00", "typicalEnd": "03:41", "marginBeforeWindowClosesMinutes": 139, "startsInsideWindow": true, "endsInsideWindow": true }],
    "sharedStaging": [], "overlaps": []
  },
  "keep": [{ "jobId": "full", "targets": [{ "targetId": "nas", "retention": { "keepDaily": 7, "keepWeekly": 5, "keepMonthly": 12 }, "retentionSource": "target", "lock": { "supported": false, "kind": "none", "active": false }, "storedBytes": 5368709120, "projectedBytes": 12884901888, "projectionBasis": "history-average", "projectionIsEstimate": false, "projectedRestorePoints": 24, "oldestPointUtc": "2026-06-01T00:00:00Z" }] }],
  "give": {
    "objective": { "maxDataLossMinutes": 15, "maxDowntimeMinutes": 60 },
    "databases": [{ "database": "Sales", "worstCaseLossSeconds": 900, "coveredBy": ["full", "log"], "withinObjective": true }],
    "outsideObjective": [{ "database": "Temp", "worstCaseLossSeconds": 86400, "coveredBy": ["full"], "withinObjective": false, "reason": { "code": "sqlserver.recovery-model-simple", "message": "..." } }],
    "longestRestore": { "fulls": 1, "differentials": 1, "logs": 24, "database": "Sales" },
    "restoreDuration": { "reason": { "code": "job.no-restore-drill", "message": "..." } },
    "runsPerWeek": { "full": 7, "differential": 28, "log": 672 },
    "uploadBytesPerWeek": 40265318400, "uploadBasis": "estimate", "uploadIsEstimate": true, "unitsLive": true
  }
}
```

Example `GET /sources/erp/chains/Sales/restore-plan?pointInTimeUtc=2026-12-02T10:20:00Z` (shortened):

```json
{
  "unit": "Sales", "requestedPointUtc": "2026-12-02T10:20:00Z", "pointUtc": "2026-12-02T10:20:00Z", "stopsAtPoint": true,
  "fulls": 1, "differentials": 1, "logs": 2, "downloadBytes": 1287650000,
  "steps": [
    { "step": 1, "artifactId": "20261202T000000123Z-1a2b3c4d", "kind": "full", "targetId": "nas", "jobId": "nightly" },
    { "step": 2, "artifactId": "20261202T060000456Z-5e6f7a8b", "kind": "differential", "targetId": "nas", "jobId": "six-hourly" },
    { "step": 3, "artifactId": "20261202T101500789Z-9c0d1e2f", "kind": "log", "targetId": "nas", "jobId": "logs" },
    { "step": 4, "artifactId": "20261202T103000012Z-3a4b5c6d", "kind": "log", "targetId": "nas", "jobId": "logs" }
  ]
}
```

### Restores

Restoring a database from the console ([jobs-and-chains.md](jobs-and-chains.md#25-restoring-from-the-console)).
The request body of `evaluate` and of starting a restore is the same:
`database`, `point` (`kind`: `latest`, `time` with `utc`, `backup` with
`artifactId`), `readFrom` (storage target id or null for automatic),
`targetSourceId` (a source of the same engine; null for this source), `mode`
(`new-database` or `replace`), `newName`, `placement` (`server-default`,
`original`, `chosen`), `dataFolder`, `logFolder`, `check`, `leaveRestoring`,
`drill`; starting adds `confirmation` and `acknowledged`.

| Method and path | Policy | Notes |
|---|---|---|
| `GET /sources/{id}/restore/options` | operate | whether the engine restores from the console, its restore capabilities with the reason for every option it does not offer, the databases with stored backups (size, live or from the latest backup, earliest and latest restorable time, whether a point in time is possible and why not, the full and differential backups), the saved sources of the same engine, the storage targets with their read cost, and whether the caller may replace |
| `GET /sources/{id}/restore/timeline` | operate | `database`, `days` (1 to 60, default 8): every backup of the database in that window with kind, times, state (`stored`, `failed`, `missing`) and, for logs, whether it continues the previous one; failed attempts without an artifact come from the run history |
| `POST /sources/{id}/restore/evaluate` | operate | changes nothing; the plan (steps with download size, target, key and integrity: `drill` or `restore` with the time a successful restore used the backup, otherwise `checksum`), the fallback explanation, the read options with completeness and cost, the cheapest target, the restorable range, field errors (code and localized message on `database`, `point`, `point.utc`, `readFrom`, `targetSourceId`, `mode`, `newName`, `check`, `leaveRestoring`, `drill`, `placement`, `dataFolder`, `logFolder`), the pre-start rows (`code`, `status`, `variant`, values, localized `reason`), the codes that need acknowledging, the database name to type when replacing and `canStart` |
| `POST /sources/{id}/restores` | operate; replacing needs administer | operation of kind `restore`; evaluates again and refuses with 400 (field errors, or `confirmation` with `api.confirmation-required` when replacing without typing the target database name), 403 `restore.replace-needs-administrator`, 422 `restore.not-possible`, 409 `restore.blocked` (diagnostics name the failing rows), 409 `restore.acknowledgement-required` (diagnostics name the warnings), 409 `restore.target-busy` while another restore writes the same target database. Progress events: `phase` (`downloading`, `decrypting`, `verifying`, `restoring`, `checking`, `cleaning-up`), `step`, `steps`, `completed`, `total`, `percent`, `targetId`. The result: `restoreId`, `outcome`, `condition`, database, target, point, `drill`, `checkOutcome`, `checkErrors`, `failedPhase`, `failedStep`, `errorCode`, `stagingRemoved`; a failed restore ends `failed` and a cancelled one `cancelled`, both with that result |
| `GET /sources/{id}/restores` | read | paged restores from or into the source, newest first, with outcome, condition, reason, failed phase and step, check result, who and when |
| `GET /sources/{id}/drill` | read | the restore drill plan ([jobs-and-chains.md](jobs-and-chains.md#26-restore-drills)): `stored` (false while the defaults apply), `enabled`, `schedule`, `selection`, `databases`, `targetSourceId` and name, `check` with `checkAvailable`, `checkName` and `checkUnavailable`, `maxHours`, `notify`, `timeZone`, `nextRunUtc` (absent while off), `nextDatabases` (what the next drill takes), `candidates` (databases with `restorable` and `lastProvenUtc`), `servers` of the same engine, the `latest` run and `runningOperationId`; the ETag is the source version |
| `PUT /sources/{id}/direct-write` | administer | `If-Match`; `targetId`, optional `nativeEncryptionCertificate`, `acceptRisks: true` and `confirmSourceName` equal to the source name; field errors `core.direct-write-confirmation-mismatch`, `core.direct-write-engine-unsupported`, `core.direct-write-target-not-on-source`, `core.direct-write-target-unsupported`; records the accepting user and time in `directWrite`; audited as `source.direct-write-enabled` (see `storage.md` section 2.2) |
| `DELETE /sources/{id}/direct-write` | administer | `If-Match`; turns direct writing off; audited as `source.direct-write-disabled` |
| `PUT /sources/{id}/drill` | administer | `If-Match` with the source version; any of `enabled`, `schedule`, `selection`, `databases`, `targetSourceId` (empty: the source itself), `check`, `maxHours`, `notify`; field errors for an invalid schedule, `maxHours` outside 1 to 24, `chosen` without databases, and `targetSourceId` with `core.drill-target-missing` or `core.restore-engine-mismatch`; audited as `source.drill-changed` |
| `POST /sources/{id}/drills` | operate | operation of kind `drill` with the saved plan; 409 `core.drill-already-running`. Progress events name the database (`database`, `index`, `count`) and then carry the restore progress. The result: `drillRunId`, `outcome`, `databases`, `passed`, `errorCode`; the operation ends `succeeded`, `completed-with-errors`, `failed` or `cancelled` like the run |
| `GET /sources/{id}/drills` | read | paged drill runs, newest first: trigger (`schedule`, `manual`), who, when, outcome and error, target, selection, check, time limit, databases, passed and the longest successful restore in milliseconds |
| `GET /sources/{id}/drills/{runId}` | read | the drill report: the run, the engine, the check name and per database the drill database, outcome, error with fix, accepted warnings, restore run, restored point, `pointAgeSeconds`, download, restore, check and total milliseconds, download bytes, check outcome and errors, condition, whether staging was removed, the error detail and the backups used |

### Notifications

Channels, events and delivery are specified in
[notifications.md](notifications.md).

| Endpoint | Policy | Notes |
|---|---|---|
| `GET /notification-options` | read | the channel kinds with their fields (name, kind `text`, `number`, `secret`, `switch`, `choice` or `list`, whether required, default, choices), the events a channel can carry, the events a new channel carries by default, and the languages |
| `GET /notification-channels` | read | every channel with its settings, events, sources, language, the state of each secret (`set`, never the value), the last delivery and when a message was last delivered |
| `POST /notification-channels` | administer | body `{ name, kind, language, events, sourceIds, settings, secrets }`; `id` is optional and derived from the name. `sourceIds` absent or empty means every source. 201 with `Location`; 400 with field errors (`name`, `kind`, `language`, `events`, `sourceIds`, `settings.<field>`, `secrets.<field>`) |
| `GET /notification-channels/{id}` | read | one channel, with ETag |
| `PUT /notification-channels/{id}` | administer | `If-Match`; properties left out keep their value, and a secret left out stays as stored. The kind cannot change |
| `POST /notification-channels/{id}/enable`, `/disable` | administer | `If-Match` |
| `DELETE /notification-channels/{id}` | administer | `If-Match`; removes the channel and its secrets, the delivery log stays |
| `POST /notification-channels/{id}/test` | administer | sends one test message now, without retries, also to a channel that is switched off, and answers with the delivery: `outcome` (`delivered` or `failed`), `errorCode`, `errorMessage`, `detail` |
| `GET /notification-deliveries` | read | paged delivery log, newest first; `channelId` narrows it to one channel |

`POST /sources/{id}/restores` accepts `notify` (default `true`); `false` sends
no notification for that restore.

### Secret sources

Sources, references, reading and failure behaviour are specified in
[external-secrets.md](external-secrets.md).

| Endpoint | Policy | Notes |
|---|---|---|
| `GET /secret-source-options` | read | the kinds with their fields (name, kind `text`, `url`, `secret`, `secret-text`, `choice`, `switch` or `certificate`, required, default, choices, `advanced`, `visibleWhen`), `pathHasVersion`, `fieldRequired`, and the limits of the two times |
| `GET /secret-sources` | read | every source with its settings, the state of its credentials (`set`, never the value) and how many secrets come from it |
| `POST /secret-sources` | administer | body `{ name, kind, settings, secrets, refreshMinutes, maxStaleHours, enabled }`; `id` optional. 201; 400 with field errors (`settings.<field>`, `secrets.<field>`, `refreshMinutes`, `maxStaleHours`; a credential in `settings` is `secrets.secret-value-not-allowed`, a plain http address elsewhere than this machine `secrets.insecure-address`) |
| `GET /secret-sources/{id}` | read | one source, with ETag |
| `PUT /secret-sources/{id}` | administer | `If-Match`; properties left out keep their value, a credential left out stays as stored; the kind cannot change |
| `DELETE /secret-sources/{id}` | administer | `If-Match`; refused with `secrets.source-in-use` while a secret still comes from the source |
| `POST /secret-sources/probe` | administer | `{ sourceId?, source?, path, field? }`: reads the secret once from a saved source, or from the unsaved `source` (with its typed credentials, falling back to the stored ones of `sourceId`); answers `{ found, length, version, errorCode, errorMessage, errorFix }`, never the value. Audited as `secret-source.probed` |
| `GET /external-secrets` | read | every reference with its owner (`ownerType`, `ownerId`, `ownerName`, `ownerKind`, `ownerField`), source, path, field and state: `available`, `stale` (the last value is in use after a failed read), `version`, `fetchedUtc`, `lastAttemptUtc`, `errorCode`, `errorMessage` |
| `POST /external-secrets/refresh` | administer | reads every reference again now and answers like the list; audited as `secret-source.refreshed` |

### Source drafts

The console adds a source through a draft: an unsaved definition that lives in
memory on the server, belongs to the user who created it and expires after two
idle hours. Every endpoint needs the administer policy; applying the staging fix
also needs a browser session.

| Method and path | Notes |
|---|---|
| `POST /source-drafts`, `PUT /source-drafts/{id}` | the whole definition: `engine`, `name`, optional `id`, `connection` (`host`, `port`, `userName`), `signIn`, `encrypt`, `acceptUnverifiedCertificate`, `certificateAuthorityPath`, `databases`, `stagingDirectory`, `serverStagingDirectory`, `stagingShare` (`host`, `port`, `share`, `serverRoot`, `domain`, `userName`, write-only `password`, `requireEncryption`; left out: no share, the folder is on this machine), write-only `password` (left out: unchanged, empty: removed). The engine turns the sign-in and encryption choices into its own settings. The answer carries the derived `effectiveId`, an `idProblem` (`persistence.value-invalid-format`, `persistence.value-too-long`, `persistence.already-exists`), the default staging folder, the last check run with `current`, the acknowledgements, `canEnable` and `enableBlockedBy` |
| `GET /source-drafts/{id}`, `DELETE /source-drafts/{id}` | read or abandon the draft; deleting removes its secret |
| `POST /source-drafts/{id}/test-connection` | product name and version, edition, signed-in identity and elapsed time, or the failure with the driver's message |
| `GET /source-drafts/{id}/databases` | every database with state, size, whether it is a system database and the engine's detail (for SQL Server the recovery model, localized) |
| `GET /source-drafts/{id}/staging` | where the database server runs (`this-machine`, `other-machine`, `container`), its domain and platform, the account it writes as and how that account appears on this machine, the facts of this machine, the scenario and the suggested paths; for SQL Server on another Windows machine also `suggestedShare` (a share Laganor already has for that machine, or the default one) and `shareRecommended` |
| `POST /source-drafts/{id}/staging-share/test` | administer; signs in to the draft's staging share, creates the source's folder, writes and removes a test file. `{ success, code, text, fix, dialect, isEncrypted, isSigned, cipher, freeBytes }`; failures carry a `core.share-*` code. Writes `source.staging-share-tested` |
| `POST /source-drafts/{id}/staging-share/script` | administer; `{ mode: local-user\|existing-account }`. Reads the SQL Server facts, generates the setup script for that machine ([staging-share.md](staging-share.md)) and sets the draft's share. In `local-user` mode it stores a new random password in the vault; `existing-account` needs the share user and password set first. `{ fileName, script, steps, share }`; 409 `core.share-script-windows-only`, `core.share-cluster-unsupported` or `staging.invalid-name`. Writes `source.staging-share-script-created` |
| `POST /source-drafts/{id}/provision` | administer; `{ adminUserName, adminPassword, integratedAuthentication, loginName }`. Signs in once as a sysadmin (never stored), creates the login (default `laganor_backup`, or the draft's user) with a new random password, grants `db_backupoperator` in every selected online database and `CREATE ANY DATABASE`, and makes the draft sign in with it. `{ success, loginCreated, loginName, granted, failed, draft }`; 409 `source.provision-login-exists` when the login exists and the draft has no password for it. Writes `source.provisioned` with `draft: true` |
| `POST /source-drafts/{id}/preflight` | operation; runs the engine's checks against the unsaved definition. Every check carries a localized `name`, a `detail` filled with its arguments and the `fix` text |
| `POST /source-drafts/{id}/acknowledgements` | `{ kind, finding }` of a warning or a check that did not run in the current run; audited |
| `GET /source-drafts/{id}/staging-fix?layout=agent-share\|server-share` | the fix for the staging folder. Between two Windows machines it can be in one of two layouts: `agent-share` (the folder on this machine, shared to the database server) and `server-share` (the folder on the database server, shared to the account of the Laganor service). `layouts` lists the ones that work, the recommended one first; without `layout`, or for one that does not work, the answer is the recommended one, named in `layout`. It holds the scenario, summary text with values, whether Laganor can apply it (or why not), the commands and the commands that undo them for this machine and, where another machine is involved, for that machine, a checklist, the paths to use, and `steps`: the steps of this machine as structured data (`kind`, `shell`, `path`, `account`, `shareName`, `remote`) |
| `GET /source-drafts/{id}/staging-fix/script?part=agent\|server&layout=...` | the same commands as a PowerShell (`.ps1`) or POSIX shell (`.sh`) script for an administrator; it prints the commands that undo it |
| `POST /source-drafts/{id}/staging-fix/report` | administer; `{ applied, undo, shareCreated, errorCode }` from `laganor local staging apply`, which ran the steps with the rights of an administrator on this machine ([cli.md](cli.md#applying-a-staging-fix)). Every reported command must belong to the current plan (409 `staging.fix-not-applicable` otherwise); writes `source.staging-fix-applied` and, on success, uses the suggested paths for the draft |
| `POST /source-drafts/{id}/staging-fix/apply?layout=...` | administer and session; runs the commands of this machine and writes `source.staging-fix-applied`. A missing privilege answers 409 `staging.fix-privilege-required`; other failures `staging.share-name-taken`, `staging.account-not-found`, `staging.tool-missing`, `staging.fix-not-applicable` (409) or `staging.command-failed` (502) |
| `POST /source-drafts/{id}/save` | `{ enable }`; creates the source (`source.created`, with `draft: true`), moves the password from the draft secret to the source's secret and stores the acknowledgements. `enable: true` needs a current check run without failures in which every warning and every check that did not run is acknowledged: 409 `source-draft.checks-not-run`, `source-draft.checks-outdated`, `source-draft.checks-failed` or `source-draft.checks-unacknowledged` otherwise |

**Editing a saved source.** `POST /source-drafts` with only `{ fromSourceId }`
opens a draft that holds the saved source: the draft carries `editsSourceId`,
`passwordStored` (the source has a stored password) and `sourceEnabled`, and its
connection choices are read back from the engine settings by the engine
(`IDatabaseEngine.ConnectionChoicesFrom`). Tests and checks of this draft use
the stored password until a new one is typed. `engine` and `id` cannot change
(`persistence.value-immutable`); `fromSourceId` is refused in `PUT`. Engine
settings that are not connection settings, jobs, storage targets, window,
objective and the enabled state are kept. `POST /source-drafts/{id}/save`
(body `{}`) answers 200 with the updated source and writes `source.updated`
with `draft: true`; a new password replaces the stored one only then. While the
source is enabled the save needs a passing, acknowledged check run (the same
409 codes as `enable: true`); a source changed elsewhere since the draft was
opened answers 412. An expired edit draft is reopened by the console from the
source.

The draft's password is kept in the secret vault as `source-draft-<draft id>`,
never in the database or a log. Deleting, saving or expiring a draft removes
that secret; a sweep every minute removes expired drafts, and after a restart it
removes any `source-draft-` secret that no live draft owns.

All commands of the staging fix come from one generator in Core
(`StagingCommands`): the panel, the script and the executor render the same
steps. Account, share and folder names are validated before any command is
built. The executor passes values as argument lists to `icacls.exe` and
`setfacl`, and to PowerShell only through environment variables of a fixed
script; scripts quote every value as a single-quoted literal.

### Storage target drafts

The console adds a storage target through a draft, like a source: an unsaved
definition in memory that belongs to the user who created it and expires after
two idle hours. Every endpoint needs the administer policy.

| Method and path | Notes |
|---|---|
| `POST /storage-target-drafts`, `PUT /storage-target-drafts/{id}` | the whole definition: `kind`, `name`, optional `id`, `settings` (non-secret provider settings, including the lock, parallel-upload and storage-class settings), write-only `secrets` by name (left out: unchanged, empty: removed; names the kind does not use are refused with `api.secret-unknown`), `retention`, `bandwidthLimitBytesPerSecond`, `bandwidthWindow`, `retry`. Changing the kind forgets secrets the new kind does not use. The answer carries the derived `effectiveId` and `idProblem`, the secret state (never the values), the settings diagnostics, the schedule `timeZone` the window is read in, the last check run with `current`, whether its warnings are `acknowledged`, `canEnable` and `enableBlockedBy` |
| `GET /storage-target-drafts/{id}`, `DELETE /storage-target-drafts/{id}` | read or abandon the draft; deleting removes its secrets |
| `POST /storage-target-drafts/{id}/authorization` | for a kind that connects an account: `authorizationUrl` of the provider's consent page and the binding cookie `__Host-laganor-storage-auth`; 400 with the provider's code while a needed setting or secret is missing, 409 `storage.authorization-not-supported` otherwise. The draft answer reports `authorization` (`redirectUri`, `connected`, `failure`) for such kinds |
| `GET /storage/{kind}/callback` | anonymous, rate limited: the provider's answer. Accepted once, within 10 minutes, only with the binding cookie of the browser that started it; stores the granted secret in the draft, audits `storage-target.authorized` and redirects to the wizard with `authorization=connected` or `authorization-error=<code>`; an answer that belongs to no connection redirects to `/storage-targets?authorization-error=storage.authorization-state-invalid` |
| `POST /storage-target-drafts/{id}/host-key` | the key the server presents (`algorithm`, `fingerprint`, `keyLength`) and whether it matches the confirmed one, read without signing in; 409 `target-draft.host-key-not-supported` for kinds without a host key |
| `POST /storage-target-drafts/{id}/test-connection` | writes, reads back and deletes a 1 MiB test object: `success`, `reachable`, `probeBytes`, `elapsedMilliseconds`, `freeBytes`, or the `diagnostic` and the redacted detail |
| `GET /storage-target-drafts/{id}/protection` | the protection facts read from the real bucket or container: `supported`, `versioning`, `lockEnabled`, default retention mode and days, container policy, legal hold |
| `GET /storage-target-drafts/{id}/access-policy` | the least-privilege grant for this target: `mediaType`, `fileName`, `content`, the `scope` it applies to and localized `notes`; 409 `target-draft.access-policy-not-supported` |
| `POST /storage-target-drafts/{id}/preflight` | operation; runs the storage checks against the unsaved definition. Every check carries a localized `name`, `detail` and `fix` |
| `PUT /storage-target-drafts/{id}/acknowledgement` | `{ acknowledged }`; `true` acknowledges every warning and every check that did not run in the current run (409 `target-draft.nothing-to-acknowledge` when there is none), `false` withdraws it; audited |
| `POST /storage-target-drafts/{id}/save` | `{ enable }`; creates the target, moves the draft's secrets to the target's secrets and stores the acknowledgements. `enable: true` needs a current check run without failures in which every warning and check that did not run is acknowledged: 409 `target-draft.checks-not-run`, `target-draft.checks-outdated`, `target-draft.checks-failed` or `target-draft.checks-unacknowledged` otherwise |

**Editing a saved target.** `POST /storage-target-drafts` with only
`{ fromTargetId }` opens a draft of the saved target with `editsTargetId`,
`targetEnabled`, `storedSecrets` (the names of the secrets the target has) and
`committedCopies`. Tests and checks use a stored secret until a new value is
typed; `kind` and `id` cannot change. When the target holds committed copies,
the check run adds *Existing backups* (`storage.existing-copies`): up to three
of the newest copies recorded for the target are looked up at the edited
location, which is `storage.existing-copies-found` when all are there,
`storage.existing-copies-partial` (a warning) when some are, and
`storage.existing-copies-missing` (a failure) when none is, so that a target is
not pointed away from its backups by mistake. Saving (body `{}`) answers 200,
moves typed secrets over the stored ones and writes
`storage-target.saved-from-draft` with `edit: true`; an enabled target needs a
passing, acknowledged check run, and a target changed elsewhere answers 412.

The draft's secrets are kept in the vault as `target-draft-<draft id>-<secret name>`,
never in the database, a log or an audit record. Saving moves them, deleting or
expiring the draft removes them, and the draft sweep removes any
`target-draft-` secret that no live draft owns after a restart.

### Overview

`GET /api/v1/overview` answers from the database, the schedule and the
keyring without contacting sources or storage:

- per source: last successful and last failed run (failed or completed with
  errors) per backup kind that has a job (the runs of that kind's jobs), the
  next scheduled run of any job, the exposure
  (seconds since the last successful run finished), stored plaintext bytes and
  artifact count of committed artifacts, and whether a backup is running;
- per storage target: committed, failed and missing copies and stored bytes;
- keys: active key, number of keys, keys without a confirmed escrow copy;
- warnings with code, severity, localized message and subject
  (`overview.no-active-key`, `overview.keyring-unavailable`,
  `overview.escrow-unconfirmed`, `overview.no-storage-target`,
  `overview.schedule-disabled`, `overview.source-never-succeeded`,
  `overview.last-run-failed`, `overview.copies-failed`,
  `overview.copies-missing`, `overview.clock-skewed` from the cached result of
  the last clock check; the overview never contacts the time server itself;
  `overview.job-no-recent-success` with the subject `<source id>/<job id>` for
  a job past its alert threshold; `overview.job-start-missed` with the same
  subject for a job with a skipped start and no successful backup since;
  `overview.heartbeat-failed` when the last heartbeat request failed;
  `overview.source-paused` for a paused source).

`GET /api/v1/overview/statistics` (read) answers the figures of the Overview
page from the run history, the catalog and the restore history, again without
contacting sources or storage. It reads only the columns it needs of the runs
of the last 14 days, of the committed artifacts and copies, and of the newest
2,000 finished restores, and aggregates them in memory; nothing is cached.

- `days`: finished runs and failed runs (failed or completed with errors) per
  UTC day for `chartDays` days; `runs`, `succeededRuns` and per source
  `sources` for the last `recentDays` days;
- `durations`: average run duration per backup kind of the successful runs of
  jobs; `throughputBytesPerSecond`: plaintext bytes divided by the time of the
  successful units from start to stored, absent when nothing was measured;
  `failures`: failed units per phase, and `before-any-unit` for runs that
  failed before any database was reached;
- `protectedBytes`: the size of the newest stored full backup of every unit;
  `growthBytesPerDay` is an estimate (`growthIsEstimate`) from the first and
  last full backup of each unit within `growthDays` days and is absent until a
  unit has two full backups at least a day apart (`growthUnits` says how many
  units it is based on);
- `storedBytes`, `artifacts`, `encryptedArtifacts`; per target the bytes
  committed and removed in the last `recentDays` days and the copies a target
  reports as locked;
- `drills`, `succeededDrills` and `lastDrillUtc` for `drillDays` days,
  `longestRestore` and per source `readiness` (last restore, its outcome and
  duration, the longest successful restore) from the restores run from the
  console. A value without history is absent, never zero.

Values the services cannot produce are absent and listed in `untracked` with a
reason: differential and log backup kinds the engine does not have
(`overview.not-supported-by-engine`) or that no job of the source takes
(`overview.no-job-of-kind`),
the next run of an unscheduled source (`overview.not-scheduled`), the exposure
of a source that never succeeded (`overview.never-succeeded`), free space per
target and the audit chain state (`overview.too-expensive`; use the probe and
`/audit/verification`), and preflight warnings, which are not stored
(`overview.not-tracked`).
