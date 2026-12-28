# PostgreSQL engine

The PostgreSQL engine (engine id `postgresql`, project `Laganor.Engines.PostgreSql`)
takes logical backups with the PostgreSQL client tools: one `pg_dump` archive
in custom format per database, plus one `pg_dumpall --globals-only` script per
server for roles, role memberships and tablespaces. It also takes physical
backups of the whole server with `pg_basebackup` and copies its WAL with
`pg_receivewal`, from which one database can be restored to any moment
(section 11). Core hashes, encrypts and uploads every artifact like any other
(see [storage.md](storage.md)).

Supported servers: PostgreSQL **13 to 19**. Older servers are refused
(`postgresql.server-version-unsupported`); newer ones work with a preflight
warning (`postgresql.server-version-untested`).

## 1. What is backed up

| Unit | Unit kind | Artifact | Tool |
|---|---|---|---|
| each selected database | `database` | `<db>_<UTC time>Z-<id>.dump` (custom format) | `pg_dump --format=custom` |
| the server's globals | `globals` | `@globals_<UTC time>Z-<id>.globals.sql` (SQL script) | `pg_dumpall --globals-only` |
| the whole server, physical (full job covering the whole server) | `instance` | `@instance_<UTC time>Z-<id>.pgbase.tar` | `pg_basebackup --format=tar --wal-method=stream` |
| the server's WAL since the previous link (log job) | `instance` | `@instance_<UTC time>Z-<id>.wal.tar` | `pg_receivewal` through a replication slot |

`<id>` is the last eight digits of the backup's artifact id.

Differential backups are declared unsupported with
`postgresql.differential-not-supported`. Log backups exist only for the whole
server: a log job of a PostgreSQL source covers the whole server, and a full
job can cover each database (logical dumps) or the whole server (physical);
see section 11.

The catalog lists the globals unit with the reserved unit name `@globals` and
the unit kind `globals` as long as `BackupGlobals` is true (the default), and
it is backed up before the databases of every run. Set `BackupGlobals` to
false, or add `@globals` to the source's exclude list, to skip it; a manual run
limited to some databases includes it only when `@globals` is named. This is
the same globals model the MySQL and MariaDB engines use for accounts, roles
and grants.

**Captured by a database dump:** schemas, tables and their data, indexes,
constraints, sequences and their current values, views and materialized views,
functions and procedures, triggers, types, extensions (as `CREATE EXTENSION`,
not their binaries), large objects, comments, owners and privileges of objects
inside the database, row-level security policies, publications and
subscriptions definitions.

**Captured by the globals script:** roles with their attributes and, when the
backup role may read them, their password hashes; role memberships; per-role
and per-database settings (`ALTER ROLE ... SET`); tablespaces (definitions
only, not their files).

**Not captured:** server configuration (`postgresql.conf`, `pg_hba.conf`,
certificates), extension binaries, the contents of tablespace directories as
such, replication slots, and anything outside the selected databases.

**Consistency:** each dump is a consistent snapshot of one database
(`pg_dump` uses a repeatable-read transaction). Dumps of different databases
and the globals script are taken one after the other, so they are **not** a
consistent snapshot across databases.

## 2. Settings

Connection basics live in the server profile (`Connection.Host`, `Port` default
5432, `UserName`, `ConnectTimeoutSeconds`). The password is read from the
secret vault under `Connection.PasswordSecretName`, or `db-password-<id>`.
Engine settings (`ServerProfile.EngineSettings`, class `PostgreSqlSettings`):

| Key | Default | Meaning |
|---|---|---|
| `SslMode` | `prefer` | `disable`, `prefer`, `require`, `verify-ca`, `verify-full`. Same meaning as in libpq. |
| `RootCertificatePath` | none | CA certificate (PEM) used for `verify-ca` and `verify-full`. |
| `MaintenanceDatabase` | `postgres` | Database used for catalog queries and the globals dump. |
| `CommandTimeoutSeconds` | 300 | Timeout of catalog queries. |
| `ClientToolsPath` | none | One or more directories (separated like `PATH`) with the client tools, or a folder with one subfolder per major version. |
| `DumpCompression` | `gzip` | `none`, `gzip`, `lz4`, `zstd` (lz4 and zstd need `pg_dump` 16 or later). |
| `DumpCompressionLevel` | tool default | gzip 0-9, lz4 1-12, zstd 1-22. |
| `BackupTimeoutSeconds` | 43200 | A dump running longer is stopped (`postgresql.tool-timeout`); 0 disables the limit. |
| `LockWaitTimeoutSeconds` | 0 | When set, a dump that cannot lock a table in time fails (`postgresql.lock-timeout`) instead of waiting. |
| `RolePasswords` | `auto` | `auto` omits role passwords when the backup role cannot read them, `include` requires them, `omit` never stores them. |
| `RestoreJobs` | 1 | Parallel jobs of `pg_restore`. |
| `RestoreNoOwner`, `RestoreNoPrivileges` | false | Restore without `ALTER ... OWNER` / without `GRANT`. |
| `RestoreExitOnError` | true | Stop at the first error and remove the new database, or continue and collect every error. |
| `BackupGlobals` | true | List and back up the `@globals` unit (roles and tablespaces). |
| `RecoveryRuntime` | `local` | Where the temporary instance of a restore from a whole-server backup runs: `local` (the PostgreSQL server programs on the Laganor computer) or `container` (section 11.3). |
| `RecoveryContainerCommand` | `docker` | The container command for `container`, for example `podman`. |
| `RecoveryContainerImage` | `postgres:{major}` | The image for `container`; `{major}` is replaced by the major version of the backed-up server. |

**Compression.** Laganor encrypts the archive after the dump, and encrypted
data cannot be compressed afterwards, so the dump's own compression is the only
compression a PostgreSQL backup gets. It is therefore on by default and follows
the global `Backup.Compression` switch. The default is gzip, which every
`pg_restore` reads; zstd is faster and smaller but needs `pg_restore` 16 or
later built with zstd at restore time. If the chosen `pg_dump` was built
without lz4 or zstd, the dump is repeated with gzip and a warning is logged.

## 3. How the tools are run

- **Discovery.** Laganor looks for a directory that contains all of
  `pg_dump`, `pg_dumpall`, `pg_restore` and `psql`, in this order: the
  configured `ClientToolsPath` (each directory and its direct subdirectories,
  also `<sub>/bin` and `<sub>/pgsql/bin`), the usual install locations
  (`%ProgramFiles%\PostgreSQL\<n>\bin`, `/usr/lib/postgresql/<n>/bin`,
  `/usr/pgsql-<n>/bin`, `/usr/libexec/postgresql<n>`,
  `/opt/homebrew/opt/postgresql@<n>/bin`, `/usr/local/opt/postgresql@<n>/bin`,
  Postgres.app, `/usr/local/pgsql/bin`), then every `PATH` entry. The version
  of each set is read with `pg_dump --version` and cached.
- **Version rule.** The tools' major version must be at least the server's
  major version (pg_dump refuses older targets otherwise). Among the compatible
  sets Laganor picks the lowest major version, preferring configured over
  well-known over `PATH`, so an archive stays readable by the oldest possible
  `pg_restore`. A restore needs `pg_restore` at least as new as both the target
  server and the `pg_dump` that wrote the archive. Without compatible tools the
  operation is refused with `postgresql.client-tools-not-found` or
  `postgresql.client-tools-too-old`.
- **Credentials.** For every tool run Laganor writes two files with owner-only
  permissions through `Laganor.Platform` into the system temporary directory: a
  connection service file (host, port, user, database, TLS settings) and a
  password file (`PGPASSFILE`). Both are deleted when the tool ends. The
  password never appears on a command line, in an environment variable or in a
  log. Inherited `PG*` variables are removed from the tool's environment, and
  the tool messages are forced to English (`LC_ALL=C`) so they can be classified.
- **Files.** Tools run with the staging directory as their working directory
  and write to an ASCII temporary name that is renamed to the artifact name
  only after the dump and its verification succeeded. A cancelled, failed or
  timed-out dump is stopped together with its child processes and leaves no
  file behind.
- **Verification.** After every dump `pg_restore --list` must read the
  archive's table of contents. The object count, archive version, compression,
  extensions, server and tool versions, encoding and large object count are
  stored in the manifest's `engineMetadata` (`postgresql.*` keys). The globals
  script is checked for its header.
- **Errors.** Tool output is mapped to stable codes, for example
  `postgresql.authentication-failed`, `postgresql.connection-rejected`,
  `postgresql.permission-denied`, `postgresql.row-level-security`,
  `postgresql.lock-timeout`, `postgresql.standby-conflict`,
  `postgresql.tls-failed`, `postgresql.tool-version-mismatch`,
  `postgresql.staging-write-failed`. Every code has English and Turkish text and
  a fix in `PostgreSqlText(.tr).resx`.

## 4. Installing the client tools

The client tools are never bundled with Laganor. Install the major version of
your newest server (or newer); several versions may be installed side by side.

- **Windows:** download the "zip archive of binaries" from the EDB PostgreSQL
  download page, extract `pgsql\bin` to for example
  `C:\Program Files\PostgreSQL\19\bin` (found automatically) or any folder you
  name in `ClientToolsPath`. The full installer also works; choose only
  "Command Line Tools".
- **Debian / Ubuntu:** add the PGDG repository
  (`apt install postgresql-common && /usr/share/postgresql-common/pgdg/apt.postgresql.org.sh`),
  then `apt install postgresql-client-19`. Tools land in
  `/usr/lib/postgresql/19/bin`.
- **RHEL / Rocky / Alma:** install the PGDG repository RPM, then
  `dnf install postgresql19`. Tools land in `/usr/pgsql-19/bin`.
- **Container image:** add the client package to the image that runs Laganor,
  for example on a Debian base
  `RUN apt-get update && apt-get install -y postgresql-common && /usr/share/postgresql-common/pgdg/apt.postgresql.org.sh -y && apt-get install -y postgresql-client-19`,
  or on Alpine `RUN apk add postgresql19-client`.

## 5. The backup role

The backup role needs to connect to each database and read everything in it.

```sql
CREATE ROLE laganor_backup LOGIN PASSWORD '...';
-- PostgreSQL 14 and later: read every table, view and sequence
GRANT pg_read_all_data TO laganor_backup;
-- dump tables with row-level security completely instead of failing
ALTER ROLE laganor_backup BYPASSRLS;          -- needs a superuser
-- per database, when CONNECT was revoked from PUBLIC
GRANT CONNECT ON DATABASE app TO laganor_backup;
```

On PostgreSQL 13, which has no `pg_read_all_data`, grant per database and
schema instead:

```sql
GRANT USAGE ON SCHEMA public TO laganor_backup;
GRANT SELECT ON ALL TABLES IN SCHEMA public TO laganor_backup;
GRANT SELECT ON ALL SEQUENCES IN SCHEMA public TO laganor_backup;
```

Large objects: `pg_read_all_data` covers them only on newer servers (19 is
verified); on older servers grant `SELECT ON LARGE OBJECT <oid>` or use a
superuser for databases with large objects. The preflight tells you which.

Role passwords in the globals script need read access to `pg_authid`
(superuser, or `pg_read_all_data` where it covers system catalogs). Without it
roles are backed up without passwords (`--no-role-passwords`), the manifest
records `postgresql.rolePasswords = omitted`, and the preflight warns.

**Provisioning.** `IEngineProvisioner` creates this role from a one-time
administrative login (superuser or `CREATEROLE`) that is never stored: it
creates the role with a SCRAM-SHA-256 verifier computed by Laganor (the
plain-text password never reaches the server or its logs), grants
`pg_read_all_data` (14+), `BYPASSRLS` when the administrator may grant it, and
`CONNECT` on each selected database; on 13 it grants schema usage and `SELECT`
on tables and sequences in each database. An existing role is kept and only
granted what is missing.

## 6. Preflight

| Check | Codes |
|---|---|
| `core.connection` | `core.connected`, `core.connection-failed` (detail starts with the `postgresql.*` code) |
| `postgresql.tls` | `tls-verified`, `tls-unverified` (warning), `tls-not-used` (warning) |
| `postgresql.server-version` | `server-version-supported`, `-unsupported` (error), `-untested` (warning) |
| `postgresql.managed-service` | `self-managed`, `managed-service-detected` (warning, lists the limits) |
| `postgresql.client-tools` | `client-tools-ok`, `-not-found`, `-too-old` (errors) |
| `postgresql.standby` | `primary`, `standby-protected`, `standby-conflicts-possible` (warning) |
| `postgresql.globals` | `globals-with-role-passwords`, `globals-without-role-passwords` |
| `core.scope` | as for every engine |
| `core.backup-permission` | `backup-permission-superuser`, `backup-permission-read-all-data`, `core.backup-permission-granted`, `tables-not-readable`, `database-connect-denied` |
| `postgresql.row-level-security` | `row-level-security-none`, `-bypassed`, `-blocks-dump` (error) |
| `postgresql.large-objects` | `large-objects-none`, `-readable`, `-not-readable` (error) |
| `core.staging`, `core.disk-space` | free space against the largest dumps staged at the same time: one, or as many as the most parallel enabled job backs up together; half a database when `pg_dump` compresses, and the dump plus its compressed copy while Laganor compresses an uncompressed dump. Each dump is deleted once it is uploaded |
| `postgresql.physical-backup` (only with an enabled whole-server job) | `physical-ready`; errors `wal-level-too-low`, `replication-privilege-missing`, `wal-senders-exhausted`, `physical-tools-not-found`, `replication-not-allowed`; with a log job `slot-not-yet-created` (warning), `slot-unbounded` (warning: `max_slot_wal_keep_size` is unlimited; the detail gives the WAL the slot holds), `wal-lost` (error) |
| `postgresql.recovery-runtime` (with a whole-server job) | `recovery-local-ready`, `recovery-container-ready`; `recovery-programs-not-found`, `recovery-container-unavailable` (warnings: backups work, restores would fail) |

Laganor never passes `--enable-row-security`: `pg_dump` then refuses a table
whose policies apply to the backup role instead of silently dumping a filtered
subset. The preflight finds such tables beforehand.

## 7. Managed services

Amazon RDS and Aurora, Azure Database for PostgreSQL, Google Cloud SQL and
AlloyDB are recognised by their administrator roles. They have no real
superuser, so: role password hashes cannot be read (globals are backed up
without passwords), physical backups are not possible, and `BYPASSRLS` may not
be grantable. Logical backups of databases work normally with
`pg_read_all_data`. Keep the provider's own snapshots as well.

## 8. Standby servers

Dumps can run on a hot standby. Long dumps there can be cancelled when WAL
replay needs to remove rows the dump still sees
(`postgresql.standby-conflict`). Turn on `hot_standby_feedback`, or set
`max_standby_streaming_delay` to `-1` or longer than a dump takes; the
preflight warns when neither is set. The manifest records
`postgresql.fromStandby`.

## 9. Restore

**A database** is always restored into a new database:

1. Laganor reads the archive with the newest installed `pg_restore` and
   refuses if the target database exists (`core.target-database-exists`).
2. Extensions the archive uses but the target server does not offer are
   listed and the restore stops before anything is created
   (`postgresql.extensions-missing`).
3. The database is created from template0 with the archive's encoding and
   locale (options a target older than the source does not know are left out
   when they are defaults, otherwise `postgresql.locale-unavailable`) and with
   the original owner when that role exists and the restoring role may use it.
4. `pg_restore` runs with the configured jobs and options. With
   `RestoreExitOnError` a failure removes the new database
   (`postgresql.restore-failed`); otherwise every error is collected and the
   restore ends with `postgresql.restore-completed-with-errors`, leaving the
   database in place for inspection.

Missing roles are the most common source of errors; restore the globals first,
or restore with `RestoreNoOwner` and `RestoreNoPrivileges`.

**From the console** (`PostgreSqlEngineRestore`, see
[jobs-and-chains.md](jobs-and-chains.md#25-restoring-from-the-console)) a
database is restored from one full backup:

- **New database**: steps 1 to 4 above; any `pg_restore` error fails the
  restore (`postgresql.restore-completed-with-errors`) and the new database is
  removed.
- **Replace**: the backup is restored into a temporary database
  `<name>_lgnr_<8 hex>` first. Only when that succeeded are the other
  connections to the existing database terminated, the existing database
  dropped and the temporary one renamed to its name. Until the drop the
  existing database is unchanged (`existing-unchanged`); a failed rename after
  the drop leaves it removed (`existing-removed`) and is logged with the
  temporary name. Replacing needs a superuser, or the owner of the database
  with `CREATEDB` (`postgresql.restore-replace-permission-missing`); a new
  database needs `CREATEDB` or a superuser
  (`postgresql.restore-create-permission-missing`).
- **Point in time**: from whole-server backups and their WAL, see section 11.
- **Declared unsupported**, with their text and fix in the engine's resources:
  restoring state
  (`postgresql.no-restoring-state`), consistency check
  (`postgresql.consistency-check-not-built-in`), file placement
  (`postgresql.no-file-placement`), target disk space
  (`postgresql.disk-space-not-reported`).
- Names `postgres`, `template0` and `template1` are refused
  (`postgresql.restore-name-reserved`); a name has 1 to 63 bytes.
- The inspection reads the sign-in, `rolsuper`, `rolcreatedb`, whether the
  database exists and is owned by the sign-in, other sessions and its size.

**Globals** are restored only on explicit request, because they change roles
for the whole server: download the `@globals` artifact (restore without a
target), then call `IPostgreSqlBackup.RestoreGlobalsAsync`. It runs the script
with `psql --no-psqlrc`, continuing past errors by default; roles that already
exist are counted separately. Scripts with psql meta-commands other than
`\restrict`/`\unrestrict` are refused (`postgresql.globals-script-unsafe`).

## 10. Limits

- Restoring a whole server (cluster-level disaster recovery) is a manual
  task: decrypt the `@instance` backup and the WAL backups with `laganor
  decrypt`, unpack `base.tar` into an empty data directory, put the WAL
  segments into `pg_wal`, create `recovery.signal` and start the server. The
  console restores one database at a time.
- Database, role and host names and passwords must not contain line breaks;
  names must not start or end with white space (`postgresql.unsupported-value`).
- A database literally named `@globals` is a separate unit from the globals
  (units are identified by kind and name), but `@globals` in the exclude list
  or in a run limited to named databases refers to both.
- On Windows, the client tools receive the maintenance database name on their
  command line for the globals dump; keep that name ASCII.

## 11. Whole-server backups and point-in-time restore

### 11.1 Backups

A full job that covers the whole server runs `pg_basebackup` in tar format,
streams the WAL of the backup into `pg_wal.tar`, and packs `base.tar`,
`pg_wal.tar`, one tar per tablespace and `backup_manifest` into the artifact.
The metadata records the WAL range of the backup from the manifest
(`postgresql.startLsn`, `postgresql.endLsn`), the timeline, the system
identifier (`IDENTIFY_SYSTEM`), the server's major version, its WAL segment
size and the list of databases it holds (`postgresql.databases`).
Verification compares every file of the manifest with the sizes in the tars.

When the source has an enabled log job covering the whole server, the full
backup creates the physical replication slot `laganor_<source id>` (or uses
it), so that the server keeps every WAL segment from the backup on, and the
end recorded is the slot's position after the backup. Without such a job an
existing Laganor slot is dropped, so an abandoned slot cannot fill the
server's disk.

A log job runs `pg_receivewal --slot --endpos --no-loop` from the slot's
position to the server's current WAL position and packs the segments
(gzip-compressed when backup compression is on; the last one is `.partial`).
Every segment is checked for its size. The segments are received into the
folder `laganor-wal-<slot>-<system identifier>-<timeline>` of the staging
folder. When the tool fails, times out or is stopped, the slot may already
have moved past the segments it delivered and the server may remove them, so
the finished segments stay there: the next WAL backup starts where the previous
link ended, uses them and receives only the rest. The folder is deleted once
the WAL backup is packed. `pg_receivewal` is always told where to start, by an
empty segment file in front of the first one it needs: with servers before
version 15 it would otherwise start at the server's current position and skip
the WAL since the previous backup. A WAL backup with fewer segments than its
start and end need is refused, and one that is already stored counts as a gap
(`core.chain-log-gap`), so restore plans stop before it and the next log job
starts a new chain. The chain check (`PostgreSqlChain`)
continues from the newest stored WAL backup, otherwise from the newest stored
whole-server full; a logical dump never starts a WAL chain. It breaks the
chain when the slot is gone (`postgresql.wal-slot-missing`), the server
removed WAL the chain needs and that no interrupted backup had received
(`postgresql.wal-lost`), the system identifier
changed (`postgresql.wal-server-changed`) or the timeline changed, for example
after a failover (`postgresql.wal-timeline-changed`); with the job rule a full
backup of the whole server is taken instead.

Requirements: `wal_level` `replica` or `logical`, `max_wal_senders` at least
2, an account with the `REPLICATION` attribute (or a superuser), a
`host replication <account> <Laganor address> scram-sha-256` line in
`pg_hba.conf`, and `pg_basebackup` and `pg_receivewal` of the server's major
version or newer next to the other client tools. Set `max_slot_wal_keep_size`
on the server: without it a log job that stops running lets the slot keep WAL
until the disk is full; the preflight warns and shows how much WAL the slot
holds.

### 11.2 Restoring one database to a moment

The restore page offers, for every database that a whole-server backup holds,
the whole-server chain next to its own dumps, and point in time once WAL
backups exist. The plan is one whole-server full and the WAL backups after it.
Laganor then:

1. unpacks the backup into a work folder inside the staging folder, readable
   only by the Laganor account, maps the tablespaces to their unpacked folders
   and puts the WAL segments into `pg_wal` (the newest copy of a segment wins,
   a complete one over a partial one; partial segments are padded to the
   segment size);
2. writes its own configuration (the server's `postgresql.conf` and
   `postgresql.auto.conf` are kept aside): no TCP listener, a Unix socket in
   the work folder, `local all all trust` only for that socket, archiving,
   replication and preloaded libraries off, `hot_standby` off, and the
   recovery target: `recovery_target_time` for a point in time (inclusive,
   to the microsecond), `immediate` for a full backup alone, none for the
   latest point; `recovery_target_action` is `promote`;
3. starts the temporary instance and waits for recovery to finish; a target
   the WAL does not reach is `postgresql.recovery-target-not-reached`, other
   failures `postgresql.recovery-failed` with the instance's log;
4. dumps the chosen database with `pg_dump --format=custom` as the cluster's
   bootstrap superuser (`postgresql.recovery-database-missing` when it did not
   exist at that moment), stops the instance, and restores the dump into the
   target like a logical backup: a new database, or replacing through a
   temporary database (section 9);
5. removes the work folder on success, failure and cancellation.

### 11.3 Where the temporary instance runs

A physical backup opens only with PostgreSQL server programs of the same major
version on the same operating system family as the source server, because the
data files refer to the server's locale and collation rules. `RecoveryRuntime`
chooses:

- `local`: `pg_ctl` and `postgres` of exactly that major version, found like
  the client tools (`ClientToolsPath`, the usual install folders, `PATH`). The
  server refuses to run as root on Linux; on Windows `pg_ctl` drops
  administrator rights itself. Missing programs are
  `postgresql.recovery-programs-not-found`. The socket path must stay under
  107 bytes, so keep the staging folder short.
- `container`: the container command starts `RecoveryContainerImage` (default
  `postgres:{major}`, pulled on first use by the container runtime), copies the
  prepared data folder into it, starts the instance and runs `pg_dump` inside
  it with `exec`, copies the dump out and removes the container. No port is
  published. Failures to start it are
  `postgresql.recovery-container-unavailable`. Use this when Laganor runs on
  another operating system than the database server, for example Laganor on
  Windows and PostgreSQL on Linux.

The work folder needs about the size of the whole server plus its WAL, twice
for `container` while the copy is made. The full backup records the size of
the data directory it holds (`postgresql.dataBytes`, the sum of the manifest's
files); the engine reports that size plus the WAL segments of the plan
(`IEngineRestore.WorkBytes`, doubled for `container`), and the restore page's
staging row asks for it on top of the download.
