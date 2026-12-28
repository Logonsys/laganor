# Storage targets, the backup pipeline and the catalog

This document describes where Laganor puts backups and how it finds them
again: the storage provider contract, storage targets, the upload pipeline,
the manifest and catalog, retention, restore and the file system provider. The
manifest format itself is specified in [manifest-format.md](manifest-format.md).

## 1. Providers and targets

A **storage provider** is a kind of storage (`filesystem`, `s3`, `azure-blob`,
`sftp`, `google-drive`). A **storage target** is one configured
place of that kind, for example "the NAS share in the server room". A source
(server profile) writes every backup to one or more targets.

- `azure-blob`: Azure Blob Storage, see [storage-azure-blob.md](storage-azure-blob.md).
- `s3`: Amazon S3 and S3-compatible services, see [storage-s3.md](storage-s3.md).
- `sftp`: an SFTP server, see [storage-sftp.md](storage-sftp.md).
- `google-drive`: My Drive of a Google account or a shared drive, see [storage-google-drive.md](storage-google-drive.md).

### 1.1 Provider contract

A provider lives in its own project `src/Laganor.Storage.<Name>` that references
`Laganor.Core` only, and registers itself with
`services.AddStorageProvider<TProvider>()` from an `AddLaganor<Name>Storage()`
extension. It implements `IStorageProvider` (`Laganor.Core.Storage`):

| Member | Meaning |
|---|---|
| `Kind` | Stable lower-case id: letters, digits, inner hyphens, at most 32 characters, not `core` or `storage`. Stored in every target; never rename it. |
| `Capabilities` | What the provider can do, as data (see below). |
| `SecretNames` | The names of the secrets a target of this kind needs, for example `secret-access-key`. Lower-case letters, digits and hyphens. |
| `Validate(target)` | Checks the target's settings and returns `StorageDiagnostic(code, field, severity)` entries. Codes are `storage.*` (shared) or `<kind>.*` (provider-specific), for example `filesystem.root-required`. The severity is `Error` (the default), `Warning` or `Information`; only errors make a target unusable. |
| `Settings` | Optional description of the provider's settings (`SettingDescriptor`: name, type, required, default, allowed values, range) for forms; the default is an empty list. |
| `Create(target, secrets)` | Returns an `IBackupStorage` for the target. Secrets are read through `IStorageSecretSource` by their short name. |
| `Description` | How the console shows the kind (`StorageProviderDescription`): the connection fields in order (setting or secret, field kind, required, default, choices, and the choice of another field it depends on), the protection the kind offers (none, S3 Object Lock or an immutability policy, with the mode and days settings and their choices), the parallel-upload and storage-class settings with the values the kind really has, whether it verifies a host key, and an order. The server resolves the display texts from `storage-kind.*`, `storage-field.*`, `storage-choice.*`, `storage-lock.*` and `storage-class.*` keys in `ApiText(.tr).resx`. The default is built from `Settings` and `SecretNames`. |

Optional interfaces add console features: `IStorageAccessPolicySource` on the
provider produces the least-privilege grant for a target (section 1.4),
`IStorageHostKeyScanner` reads a server's host key before it is trusted, and
`IStorageInspector` on the storage reads the protection facts of the bucket or
container and adds the kind's own checks.

`IStorageProviderRegistry` validates every provider at start-up (kind, secret
names, duplicates), resolves providers by kind, validates targets (Core rules
plus the provider's diagnostics) and creates storages. `Create`, target
selection for a run and the target repository refuse a target only for
error-level diagnostics; warnings are returned to the caller (the API shows them
on the target and in `POST /api/v1/storage-targets/validate`) and do not block.

**Capabilities** (`StorageCapabilities`):

| Flag | Meaning |
|---|---|
| `AtomicPublish` | A put becomes visible at once and completely, or not at all. |
| `SupportsImmutability` | The storage can refuse deletion of locked objects (object lock, immutable blobs). |
| `MaxObjectSizeBytes` | Largest object one put can store, or `null` for no limit. Core refuses an upload that cannot fit before sending anything (`storage.object-too-large`). |
| `StronglyConsistentListing` | A listing shows every object that was committed before it started. When false, the consistency sweep does not call recently committed copies missing. |
| `SupportsRangedReads` | `OpenReadAsync` honours an offset. |
| `ReportsChecksum`, `ChecksumAlgorithm` | `PutAsync` returns a checksum of what was stored. When it is `SHA256`, Core compares it with the hash of what it sent. |
| `ObjectLockPeriod` | When set, Core asks the storage to lock the data object and the manifest of every copy until the copy's start plus this period (`StoragePutOptions.RetainUntilUtc`) and records that date as the copy's retain-until in the catalog. |

### 1.2 Object store contract

`IBackupStorage` is a small object store; it is `IAsyncDisposable` and Core
disposes it at the end of each run.

| Operation | Contract |
|---|---|
| `PutAsync(key, stream, options)` | Reads the stream to its end and stores it under `key`. The stream is **not seekable and its length is unknown** (`options.ExpectedLength` is a hint). All or nothing: a put that fails or is cancelled leaves no object under the key and does not damage an object that was there before. A successful put over an existing key replaces it. Returns the stored size, modification time and, if declared, the checksum. |
| `OpenReadAsync(key, offset)` | A read stream; an offset past the end yields an empty stream. A missing object is a `NotFound` error. |
| `StatAsync(key)` | Size and time, or `null` when the object does not exist. |
| `ListAsync(prefix)` | Every object whose key starts with the string `prefix` (not only at `/` boundaries), as `IAsyncEnumerable`. No order is promised. |
| `DeleteAsync(key)` | Returns whether the object existed; deleting a missing object is not an error. |
| `ProbeAsync()` | Reachability, a write, read and delete round trip of a 1 MiB test object that leaves nothing behind (`ProbeBytes`), free space where the storage can tell, and the clock difference to the service where the protocol reveals it (`ClockSkew`). The probe never puts the target's lock on its test object. |

**Keys** are relative, `/`-separated paths validated by Core
(`StorageKey.Validate`): not empty, at most 1024 UTF-8 bytes, segments of at
most 255 bytes, no leading `/`, no empty, `.` or `..` segment, no backslash, no
control characters, no drive letter, Unicode normalization form C. Every
provider calls `StorageKey.Validate` and refuses invalid keys with
`storage.invalid-key` (permanent).

**Errors** are `StorageException` with a `Kind` and a stable `Code`:

| Kind | Core's reaction |
|---|---|
| `Transient` | Retried with backoff (network errors, timeouts, throttling, a size or checksum mismatch after a put). |
| `Permanent` | Not retried (bad settings, invalid key, object too large). |
| `Authentication` | Not retried (missing or rejected credentials). |
| `NotFound` | Not retried; on restore the copy is marked missing and the next copy is used. |
| `ImmutableRefused` | Not retried; retention records it with `RetainUntilUtc` and tries again after that date. |

Exceptions a provider lets escape are classified by
`StorageException.Classify`: I/O errors, timeouts and HTTP request errors are
transient, missing files are not-found, access denied is authentication,
everything else is permanent. Providers should classify their own SDK errors.

### 1.3 Targets

Targets are data, not bootstrap configuration. They live in the table
`storage_targets` and are managed through `IStorageTargetRepository`
(`Laganor.Persistence.Targets`):

| Field | Meaning |
|---|---|
| `id` | Slug (`a-z`, `0-9`, inner `-`, at most 32 characters). It never changes: it is part of secret names and of catalog entries. |
| `name` | Display name, unique (case-insensitive, normalized). |
| `kind` | Provider kind; cannot be changed after creation (`persistence.value-immutable`). |
| `settings` | Non-secret provider settings as a JSON object. A setting whose name looks like a secret (`password`, `secret`, `token`, `apiKey`, `accountKey`, `privateKey`, `credential`, `passphrase`, `connectionString`, at any depth) is refused with `storage.secret-value-not-allowed`; names ending in `SecretName` are allowed because they name a vault entry. |
| `enabled` | Disabled targets receive no backups and no retention, but can still be read for restore. |
| `retention` | The day rule `{ "days": 30, "keepLastPerUnit": 1 }` keeps every backup of the last `days` days and at least the newest `keepLastPerUnit`; it is the console's default for new targets (*Keep the last days*, 1 to 3650 days). Tiered: `{ "keepDaily": 7, "keepPerDay": 1, "keepWeekly": 5, "keepMonthly": 12, "keepYearly": 0 }` (*Daily, weekly, monthly*; at most 3650, 520, 1200 and 100, and at least one above zero; `keepPerDay` is how many of the newest backups of each of those days stay, 1 to 1440, and counts as 1 when left out). `null` means the global `Retention.RemoteDays` and `KeepLastPerDatabase`. |
| `bandwidthLimitBytesPerSecond` | `null` for unlimited, otherwise at least 1024. Shared by every upload to the target in the process. |
| `bandwidthWindow` | `null` to apply the limit at all times, or `{ "days": ["monday", ...], "from": "08:00:00", "to": "18:00:00" }` to apply it only inside that window, read in the schedule time zone (`Schedule.TimeZone`). A `to` before `from` is a window over midnight that belongs to the day it starts. A window needs a limit (`storage.setting-invalid` at `bandwidthWindow`). The throttle checks the window for every chunk it sends, so an upload that runs into the window slows down when it opens and speeds up when it closes. |
| `retry` | `{ "maxAttempts": 4, "initialDelay": "00:00:02", "maxDelay": "00:01:00" }` by default; at most 20 attempts and one hour. |
| `version`, `created_utc`, `updated_utc` | Optimistic concurrency and timestamps, as for server profiles. |

**Secrets** of a target live only in the secret vault, under
`storage-<target id>-<secret name>` (for example `storage-offsite-secret-access-key`),
set with `IStorageTargetRepository.SetSecretAsync`. Deleting a target deletes
its secrets. The database and the configuration export never contain them.

Every create, update, enable, disable, delete and secret change writes an audit
record (`storage-target.created`, `.updated`, `.enabled`, `.disabled`,
`.deleted`) with the target id, kind and name.

A changed limit, window, retry policy, parallelism, storage class or lock
setting takes effect at the next run without a restart: the orchestrator reads
the targets from the database at the start of every run and keeps a throttle
per target only while its limit, window and time zone stay the same.

### 1.4 Adding a target from the console

The console adds a target through a draft (`/api/v1/storage-target-drafts`, see
[api.md](api.md#storage-target-drafts)): an unsaved definition in memory, owned
by the administrator who created it, expiring after two idle hours. Its secrets
are kept in the vault as `target-draft-<draft id>-<secret name>`; saving moves
them to `storage-<target id>-<secret name>`, deleting or expiring the draft
removes them, and after a restart the draft sweep removes every such secret no
live draft owns.

A provider that connects an account (`IStorageAuthorizer`, a field of kind
`authorization`) starts the connection from the draft
(`POST /storage-target-drafts/{id}/authorization`); the provider's sign-in page
returns to `GET /api/v1/storage/{kind}/callback`, which stores the granted
secret in the draft and reports `authorization` (redirect address, connected,
failure) in the draft. See [storage-google-drive.md](storage-google-drive.md).

**Test connection** runs the provider's probe on the unsaved definition: it
writes a 1 MiB test object, reads it back, compares it and deletes it, and
reports the size and the elapsed time. For a kind that verifies a host key
(SFTP) without a confirmed key it first shows the key the server presents, to
compare and confirm.

**Checks** (`StoragePreflight` in Core) run on the unsaved definition and report
each check as it runs:

| Check | What it does |
|---|---|
| `storage.endpoint` | Whether the service answers at all. Without an answer every other check is skipped. |
| `storage.sign-in` | Whether the credentials are accepted (missing secret, refused key, unreadable private key, changed host key). |
| `storage.write-read-delete` | The 1 MiB round trip, with its size and time. |
| `storage.free-space` | Free space where the storage reports it; a warning when it is less than twice the largest backup in the catalog. |
| `storage.protection` | The lock setting against what the bucket or container really supports (S3 Object Lock and versioning; Azure version-level immutability, container policy and legal hold); for kinds that cannot lock it says so. Locking turned on where the bucket cannot lock is a failure. |
| `storage.lock-test` | With a lock: writes a small object locked for one minute (governance or an unlocked policy) and tries to delete it; the check passes only if the storage refuses. A later check run removes the object once its lock has ended. |
| `storage.large-uploads` | A two-part multipart upload (S3) or block upload (Azure) of a little over 5 MiB or 1 MiB, and whether the largest backup in the catalog fits within the part limit. |
| `storage.clock` | The clock difference to the service (S3 and Azure from the `Date` header, SFTP from the modification time of the test file); a failure above 15 minutes. |
| `storage.permissions` | Rights broader than needed, read without changing anything: an S3 key that can list every bucket or read the bucket policy or ACL; an Azure account key, an account SAS, a SAS with more than the needed permissions, or an identity that can list every container; an SFTP folder its group or everyone may write to; a folder that Everyone, Users, Authenticated Users, Guests or Anonymous may write to (Windows) or its group or others may write to (Unix). |
| `storage.host-key` | SFTP: the server proved it holds the confirmed key. |

Warnings and checks that did not run can be acknowledged; enabling needs every
check to pass or be acknowledged. An acknowledgement is audited when it is given
(`storage-target.check-acknowledged`) and stored per target with the account and
time when the target is saved (`storage_target_acknowledgements`).

**Minimum access policy** (`IStorageAccessPolicySource`) is the exact
least-privilege grant for the target, to copy or download:

- S3: an IAM policy document for the bucket and prefix: listing limited to the
  prefix, reading the versioning and Object Lock configuration, multipart
  clean-up, and object read, write and delete (with versions) under the prefix;
  `s3:PutObjectRetention` only when the target locks. It never grants
  `s3:BypassGovernanceRetention`, bucket configuration changes or bucket
  deletion. The partition (`aws`, `aws-cn`, `aws-us-gov`) follows the region.
- Azure Blob: a container SAS (`racwdxl`, plus `i` with an immutability policy)
  created with the Azure CLI, or for Microsoft Entra ID sign-ins a role
  assignment scoped to the container.
- Folder: an `icacls` command (Windows) or `chown` and `chmod 0700` (Unix) that
  give the account Laganor runs as, and nobody else, write access.
- SFTP: creating the folder owned by the account with mode 0700, and an
  `sshd_config` block that limits the account to SFTP.

**Which targets a source uses**: a server profile has a list `storageTargets`
of target ids. An empty list means every enabled target. A listed target that
does not exist, is disabled or fails validation is skipped with
`storage.target-not-found`, `storage.target-disabled` or its validation code.

**No silent half-run**: if a source has no usable target, the run is refused
before the database engine is contacted. The run is recorded as failed with
`failure = no-storage-target` and the detail `core.no-storage-target: ...`
listing why each target was skipped, a notification is sent as for any failed
run, and the audit log gets a `backup.refused` record.

## 2. The backup pipeline

**Units.** The engine's catalog lists the units of a source: its databases
(`DatabaseInfo.Unit = Database`) and, when the engine backs them up, one
`Globals` unit with the reserved name `@globals` for the server-wide objects
(PostgreSQL roles and tablespaces; MySQL and MariaDB accounts, roles and
grants). Each engine has a source setting to leave the globals out
(`BackupGlobals`: on by default for PostgreSQL, off for MySQL and MariaDB).
The selection rules apply to every unit: units other than databases pass the
system-database filter and an explicit include list, `Databases.Exclude`
containing `@globals` skips the globals, and a run limited to named databases
includes the globals only when `@globals` is named. The orchestrator picks the
engine's full method for each unit's kind, skips units the engine has no
method for, and backs up the globals before the databases of the same run.

A unit is identified by its kind and name together: catalog queries can filter
by `UnitKind`, and retention groups and protects copies per (unit kind, unit
name). A database literally named `@globals` is therefore a separate unit
from the globals and has its own retention. Restore tells the engine the unit
kind of the artifact (`StagedArtifact.UnitKind`), together with the engine
metadata recorded at backup (`StagedArtifact.Metadata`).

For every unit:

1. The engine writes the backup into the staging directory, and verifies it
   when configured.
2. When the `backup` setting `compression` is on (the default) and the engine
   did not compress its own output (`BackupArtifact.Compressed`: a SQL Server
   backup taken `WITH COMPRESSION`, a compressed `pg_dump` archive, a gzip
   `pg_basebackup` or WAL backup), Core compresses the staging file with zstd
   (level 3, one frame) into `<file>.zst` and removes the original. Encrypted
   data cannot be compressed afterwards, so this is the only chance. MySQL and
   MariaDB dumps, binary logs, PostgreSQL globals and SQL Server backups of
   editions without backup compression are compressed this way. The part keeps
   the `.zst` name, which is how every reader knows to decompress it, and
   records the size before compression (`decodedSize`), which the restore
   page's staging row adds because the compressed and the decompressed file
   exist side by side for a moment.
3. Core hashes the staging file once (plaintext SHA-256 and size) and records
   the **artifact** in the catalog.
4. Every target gets its own **copy**, all in parallel:
   1. The copy is recorded as `uploading`.
   2. The staging file is opened for reading and streamed through a fresh
      encryptor (new salt and nonce prefix, format v1), through a counting and
      hashing stream (ciphertext SHA-256 and size), through the target's
      bandwidth limiter, into `PutAsync`. Nothing is written to local disk on
      the way.
   3. Core checks that exactly the artifact's plaintext was read, that the
      stored size equals what was sent and, if the provider reports a SHA-256,
      that it matches. A mismatch is a transient error.
   4. The manifest is built, encrypted with the same key (as a separate
      format v1 file with its own salt) and put last; its presence commits the
      copy.
   5. The copy is recorded as `committed`, with its ciphertext hash.
5. When every copy has committed or failed, the staging file is deleted. The
   one exception is a log backup that no target stored, see 2.3.

Transient errors are retried per target with exponential backoff and jitter
(the delay before attempt *n* is between half and all of
`min(initialDelay * 2^(n-2), maxDelay)`), up to `maxAttempts`. Every attempt
re-reads the staging file and encrypts it again with a new header, so a header
is never reused. All waiting (backoff and bandwidth) uses `TimeProvider`.

If a copy fails, its data object is deleted when it was already written (best
effort; the consistency sweep finds what remains), the copy is recorded as
`failed` with its error code, and the database result is `failed` with
`core.copy-failed` and the failing targets in the detail. The copies that did
commit are kept and usable; the run ends as *completed with errors*.
Cancellation stops all copies promptly and leaves no object behind.

Progress is reported per copy through `BackupProgress`: phase `Uploading`,
`TargetId`, `TransferredBytes` and `Percent`, with `SizeBytes` set to the exact
ciphertext size.

### 2.1 Why concurrent independent passes

Each target reads the staging file on its own and encrypts it on its own. The
alternative, reading the file once and teeing the ciphertext to all targets,
cannot work here because every copy must have its own header, and teeing
plaintext into several encryptors couples all targets to the slowest one or
needs unbounded buffering. Independent passes mean a slow or failing target
never holds back or breaks another, a retry is just another pass, and the cost
is reading the local file once per target (from the page cache in practice)
plus one encryption per copy.

**Memory bound**: per copy in flight, one plaintext chunk and one sealed chunk
(`2 x Encryption.ChunkSize + 16` bytes, 8 MiB with the default 4 MiB chunks)
plus the provider's own buffer (1 MiB for the file system provider). With *T*
targets the pipeline holds at most *T* times that, independent of the backup
size. The manifest (at most 1 MiB) is built in memory.

### 2.2 Direct write to storage

A source can let its database server write backups straight to one S3
target instead of going through the pipeline above. It is off by default and
only an administrator can turn it on, through `PUT /sources/{id}/direct-write`
or the *Direct write to storage* box of the source. The administrator must
accept each risk one by one and type the source name; the person and the time
are stored on the source (`directWrite.acknowledgedBy`, `acknowledgedUtc`),
written to the audit log, shown in a banner on every tab of the source and
reported as the overview warning `overview.source-direct-write`. Every
preflight run reports it as a warning, never as passed.

What is given up:

- Laganor does not encrypt the backup (`encrypted: false` in the catalog and
  the manifest). The database server may encrypt it natively with a key or
  certificate it holds (`nativeEncryptionCertificate`); Laganor neither keeps nor
  escrows that key.
- There is one copy, on the chosen target. Other targets of the source get
  nothing.
- Laganor cannot check the backup before it is stored. After the server has
  written it, Laganor reads the object back to record its size and SHA-256,
  writes the manifest and commits the copy in the catalog; the server's own
  verification (`RESTORE VERIFYONLY` for SQL Server) runs when verification is
  on.
- The access key of the target is handed to the database server for the
  duration of each backup.
- The target cannot use object lock.

Requirements: the engine declares `SupportsDirectWrite`, and the storage
provider can describe the target for the database server
(`IStorageProvider.DescribeForServerWrite`). For S3 that means an HTTPS
endpoint whose certificate the database server trusts, an access key and
secret without a colon, and no object lock. If the target stops qualifying,
runs fail with `core.direct-write-unavailable` and back up nothing; they never
fall back to an unencrypted or partial path silently.

Restores read these backups without downloading them when the source being
restored into has direct writing on to the same target: for each step of the
chain whose backup is unencrypted, not compressed by Laganor and committed on
that target, the engine reads the object itself
(`IArtifactFetcher.ResolveServerReadAsync`, `ChainRestoreStep.Remote`). The
restore checklist then needs no staging space for those steps; when the server
reads every step, the staging and download rows say so (variant
`server-reads`) and no shared staging folder is needed. Every other restore,
the download of a backup and a restore into a source without direct writing
fetch the object through Laganor as usual. Retention, copies to other targets
and catalog rebuilds treat these backups like any unencrypted backup.

SQL Server (2022 or later, not Express) writes with `BACKUP ... TO URL` to
`s3://<host>:<port>/<bucket>/<prefix>/<key>`. For each backup Laganor creates
a credential named after the backup folder (or the bucket when that name would
exceed 128 characters) with `IDENTITY = 'S3 Access Key'`, and drops it when
the backup ends, whether it succeeded or not. With compression the transfer
size is 20 MiB, which limits one backup to about 195 GiB (about 97 GiB without
compression); the preflight warns about larger databases
(`sqlserver.direct-write-too-large`). Native encryption uses
`ENCRYPTION (ALGORITHM = AES_256, SERVER CERTIFICATE = ...)` and needs
Enterprise, Standard or Developer; the preflight checks the certificate exists
in `master`. On Linux, SQL Server trusts the CA certificates in
`/var/opt/mssql/security/ca-certificates`, read at start-up. Restores read
with `RESTORE ... FROM URL` (file list, full, differential and log steps) under
the same per-folder credentials, created before the first step and dropped
when the restore ends, whatever its outcome.

### 2.3 Log backups that no target stored

A full or differential backup that could not be stored is simply taken again.
A log backup cannot be: the server hands out each stretch of its log once, so
throwing the file away would leave a hole in the chain. A log backup that no
target stored therefore stays in the staging folder, its copies are recorded
as `failed`, and the error detail of the database says that the file waits
there.

- A retry within the same run uploads the waiting file again instead of taking
  another log backup.
- The next run of the job uploads the waiting files first, the oldest first,
  and then goes on with the chain. While the target stays down, the following
  log backups wait as well and continue the same chain.
- The logs of a job that was deleted or switched off are uploaded by the next
  run of any job of the source.
- Before the upload the file is compared with the checksum in the catalog; a
  file that changed is never uploaded. It is encrypted with the key that is
  active at the time of the upload.
- Stopping a run after the log backup was taken does not throw it away: the
  file is finished, recorded and kept.
- When a waiting file is gone or cannot be used, the chain is broken
  (`core.chain-base-failed`) and the next run starts a new one with a full
  backup, if `rules.fullWhenChainBroken` allows it.
- Local retention leaves waiting files alone until a newer full backup of the
  same database is stored; after that they are deleted after
  `Retention.LocalDays` like any other leftover.

Once one target has stored the log, the staging file is deleted as for every
other backup.

A log backup can also stop **before** it is ready for the upload. Laganor
writes a small state file, `<backup file>.pending.json`, into the staging
folder before it asks the server for a log, and refuses to take the log when
that file cannot be written. The state file names the backup, its chain and
what the server answered; it holds no password. A log that the server handed
out and that could not be finished is kept with it, the error detail of the
database says so, and a retry or the next run of the job finishes it first:

| What happened | What the next run does |
| --- | --- |
| The staging share refused the file, or Laganor could not see it where the server wrote it | fetches it, verifies and stores it, then deletes it from the share |
| The verification failed | verifies the same file again |
| SQL Server wrote the log straight to the target, but the checksum, the verification or the manifest failed | reads the object again and writes its manifest; the consistency sweep leaves the object alone meanwhile |
| The connection broke, the command timed out or the service died while SQL Server took the log | asks `msdb`, then the backup header, whether the log was finished; a finished one is stored, an unfinished one is deleted and a new log is taken |
| The log sequence numbers could not be read | reads them again |

While such a log cannot be finished, the chain counts as broken
(`core.chain-base-failed`) and the next run takes a full backup, if
`rules.fullWhenChainBroken` allows it; the log is still finished when it can
be. A log that can never be finished is deleted once a newer full backup is
stored and `Retention.LocalDays` have passed. PostgreSQL keeps the WAL of an
interrupted backup in its own way, see
[engine-postgresql.md](engine-postgresql.md#111-taking-them); MySQL and MariaDB keep
their binary logs on the server, so an interrupted copy is simply taken again.

## 3. Object layout, manifest and catalog

The key layout and the manifest are specified in
[manifest-format.md](manifest-format.md). Object names contain the storage
prefix (or source id), the database name and the time: they are visible to
anyone who can list the storage.

The **catalog** is a cache of the manifests in the database:

| Table | Content |
|---|---|
| `catalog_artifacts` | One row per artifact: id, source, engine, unit, kind, method, times, plaintext size and SHA-256, encryption key id and chunk size, product version, parent, engine metadata (JSON), parts (JSON). |
| `catalog_copies` | One row per artifact and target: state (`uploading`, `committed`, `failed`, `deleted`, `missing`), manifest key, data key, ciphertext size and SHA-256, parts (JSON), times, error code, retain-until. Cascades with its artifact. |

`backup_run_databases.artifact_id` links a run's database result to its
artifact, and `backup_run_databases.copies` keeps the per-target outcome of the
run.

### 3.1 Rebuild

`ICatalogMaintenance.RebuildAsync(targetId)` lists the target, decrypts and
validates every manifest, and upserts the artifact and the copy (committed, or
missing when a data object is absent). Nothing is deleted. A manifest that
cannot be read is reported with its key and code and skipped. An empty database
plus the backup keys plus the storage therefore yields the same catalog; only
the link to run history cannot be recovered. The local command does the same
without the server:

```
laganor local catalog rebuild --target <id>
```

It exits with 0, with 16 when the target does not exist, 17 when the target
cannot be used, and 18 when some objects could not be used (they are listed on
standard error). A rebuild writes a `catalog.rebuilt` audit record.

### 3.2 Consistency sweep

`ICatalogMaintenance.SweepAsync(targetId, options)`:

- marks committed copies whose manifest or data object is no longer listed as
  `missing` (on storage without strongly consistent listing, only copies
  committed before the grace period);
- reports data objects in folders without a manifest whose modification time
  is older than the grace period (default 24 hours) as orphans, the remains of
  crashed or failed uploads, and deletes them when `DeleteOrphans` is set. A
  log that waits for its manifest (2.3) is not an orphan.

It writes `catalog.swept`, or `catalog.orphan-deleted` when it deleted
something.

## 4. Retention

A backup can be put on legal hold (`PUT /catalog/artifacts/{id}/hold`). The hold
is a flag on the catalog artifact (`held_utc`, `held_by`), kept when the
artifact is registered again. A held backup and every backup it depends on
(its parents in the chain) are never selected for deletion by retention on any
target, whatever the policy says, and early deletion refuses them with
`catalog.artifact-held`. The retention explanation names the rule `hold`.
Releasing the hold puts the backup under the retention rules again; it does
not delete anything by itself.

Retention runs after every backup run, per target, from the catalog:

- The policy is the retention the backup's job sets for this target
  (`targets[].retention` of the job, see
  [jobs-and-chains.md](jobs-and-chains.md#3-retention)), otherwise the
  target's `retention`, otherwise the global `Retention.RemoteDays` and
  `Retention.KeepLastPerDatabase`. Backups are grouped by the policy that
  applies to them, so the restore points one job keeps never thin out those
  of another job on the same target.
- A **tiered** policy keeps, per unit, the newest `keepPerDay` backups of each
  of the last `keepDaily` days, the first backup of each of the last
  `keepWeekly` weeks (weeks start on Monday), the first of each of the last
  `keepMonthly` months and the first of each of the last `keepYearly` years,
  counting the current day, week, month and year. Days, weeks, months and years
  are read in the schedule time zone. Everything else has expired. Example, a
  job at 08:00, 12:00 and 20:00 with `{ "keepDaily": 7, "keepPerDay": 2 }`:
  each of the last 7 days keeps its 12:00 and 20:00 backups. The weekly,
  monthly and yearly rows reach further back with fewer backups: 7 / 5 / 12
  goes back a year with 24 backups where the daily row alone would need 365.
- The **day rule** keeps, per unit, the newest `keepLastPerUnit` committed
  copies and every copy that started at most `days` days ago. `days <= 0`
  disables deletion on that target.
- Both work on **chains**: a backup with a parent (a differential or log backup,
  `ParentArtifactId`) belongs to the full backup at the start of its chain and
  is kept as long as that full backup is kept; a full backup is kept as long as
  anything kept depends on it, whichever rule keeps the dependent and however
  old the full backup is. A chain is deleted only when none of its backups is
  kept. The console explains a backup with the same computation that deletes
  it. The last copy of a backup also stays while a backup stored on another
  target depends on it; the console then names the chain as the reason and
  shows until when the dependent backups are kept. An expired chain is deleted
  dependents first, the deepest first; when a dependent cannot be deleted
  (locked or failed), the backups it depends on stay until the next run.
- **Locks win**: a copy whose retain-until date has not passed is not tried, and
  while any copy of a chain is still locked the whole chain waits. A rule that
  keeps backups for a shorter time than the lock therefore waits until the lock
  ends.
- Disabled targets are not touched.
- **The last committed copy of the newest successful artifact of a unit is
  never deleted**, whatever the policies say, and neither is anything that
  artifact depends on (its full backup, differential and earlier logs).
- A copy is deleted manifest first (so it stops being a committed backup at
  once), then its data objects, then marked `deleted` in the catalog. A failure
  in between leaves the copy committed and is retried on the next run; the
  deletes are idempotent.
- When the storage refuses because the object is immutable, the copy keeps its
  state, the refusal and the provider's retain-until date are recorded, an
  audit record `retention.immutable-refused` is written, the run is not failed,
  and the copy is not tried again before that date.
- Every deletion writes `retention.copy-deleted`.

Local staging files that a crashed run left behind are still deleted after
`Retention.LocalDays`, except log backups that wait for their upload or were
not finished (see 2.3).

Database names are compared exactly: `Orders` and `orders` are two databases
with their own restore points wherever the server allows both.

## 5. Restore

`IRestoreService.RestoreAsync` takes an artifact id and an optional preferred
target:

1. The committed copies of the artifact are ordered: the preferred target
   first, then the most recently committed.
2. For each copy: the manifest is read again and must describe the same
   artifact; the data object is streamed through a hashing stream, decrypted
   on the fly and written as plaintext to `<staging>/restore/<file>.laganor-partial`
   while the plaintext is hashed. No ciphertext is written to disk.
3. The ciphertext size and SHA-256 must match the manifest, and the plaintext
   size and SHA-256 must match the manifest and the catalog; otherwise the copy
   is rejected (`core.hash-mismatch`, `core.backup-corrupted`, ...), the partial
   file is deleted and the next copy is tried. A copy whose objects are gone is
   marked `missing`. Transient errors are retried on the same copy first.
4. A part whose name ends in `.zst` is decompressed in place after the hashes
   are checked, so the engine receives the file it wrote; a damaged frame is
   `core.hash-mismatch`. Copying an artifact to another target and a prepared
   download (`RestoreRequest.KeepCompressed`) keep the compressed part, so the
   downloaded file matches the size and checksum the catalog shows.
5. The plaintext file is renamed to its final name, verified and restored by
   the engine as before.

`RestoreResult.UsedTargetId` and `Attempts` record which copy was used and why
others were not; when every copy fails, `RestoreException.Attempts` lists them.

Console restores ([jobs-and-chains.md](jobs-and-chains.md#25-restoring-from-the-console))
fetch every step of a restore plan the same way into
`<staging>/restore/run-<id>/` and remove that folder afterwards. To choose the
target to read from, each provider states its read cost for a target with
`IStorageProvider.ReadCostOf` (default `network`): the file system provider
`local`, S3 `metered`, Azure Blob `metered` or `offline` when `accessTier` is
`archive`.

## 6. File system provider

Kind `filesystem` (`Laganor.Storage.FileSystem`), for a local folder, a mounted
share or a UNC path (`\\server\share\backups`).

| Setting | Meaning |
|---|---|
| `root` | Absolute path of the target folder. Required. It must exist; Laganor does not create it, so an unmounted share is not silently replaced by a local folder (`filesystem.root-missing`, transient). |
| `verifyReadBack` | `true` to read every written object back from disk and report its SHA-256, which Core compares with what it sent. Costs one extra read. |

Unknown settings are refused (`filesystem.unknown-setting`). The provider has no
secrets; access to a share is the service account's.

Behaviour:

- **Atomic publish**: a put writes `.laganor-partial-<random>` in the target
  directory, flushes it to disk, then renames it over the final name. A crashed
  run leaves only such partial files; the first put of the next run deletes
  partial files that have not been written to for an hour. Listings never show
  them.
- **Keys never escape the root**: besides the Core key rules, segments with
  characters that are not portable to Windows (`\ : * ? " < > |`), trailing dots
  or spaces, Windows device names and the reserved `.laganor-` prefix are
  refused (`filesystem.unsupported-key`); the resolved path must stay below the
  root (`filesystem.escapes-root`); symbolic links and junctions below the root
  are never followed (`filesystem.link-refused`); and a key that differs from
  an existing file or folder only in letter case is refused on every platform
  (`filesystem.case-collision`), so a catalog key always names exactly one file.
- Long paths work on Windows.
- New folders and files are created owner-only on Unix (0700 and 0600) through
  `IStorageFileSystem` in `Laganor.Platform`; on Windows they inherit the
  folder's ACL. Free space for the probe also comes from `Laganor.Platform`
  (`GetDiskFreeSpaceEx` on Windows, which also works for UNC paths).
- Deleting the last object of a folder removes the empty folders above it, up
  to the root.
- Capabilities: atomic publish, strongly consistent listing, ranged reads; no
  immutability; checksums only with `verifyReadBack`.

## 7. Writing another provider

- Reference `Laganor.Core` only; keep SDK types out of Core.
- Validate keys with `StorageKey.Validate` in every operation and map your
  SDK's errors to `StorageException` kinds; never put a secret into an error
  message.
- A put must be all or nothing for readers: use a single-shot or multipart
  upload that only becomes visible on completion, and abort it on failure and
  on cancellation.
- The put stream is not seekable and has no length; buffer at most one part at
  a time and state the bound.
- Declare capabilities honestly; Core relies on them.
- Add a test project that derives from `StorageContractTests`
  (`tests/Laganor.Storage.Contract`) and supplies a fresh, empty storage per
  test; the suite covers round trips, empty and multi-chunk objects,
  non-seekable sources, cancelled and failed puts, overwrites, prefix listing,
  deletes of missing objects, key validation, concurrency, ranged reads and the
  probe. The same library has `InMemoryStorageProvider` with fault injection
  (`StorageFaults`) and a `TestTimeProvider` with timers.
