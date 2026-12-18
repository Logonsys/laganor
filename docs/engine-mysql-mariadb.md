# MySQL and MariaDB engines

Laganor backs up MySQL and MariaDB with two engines that share one project,
`Laganor.Engines.MySql`:

| Engine id | Products | Supported server versions |
|---|---|---|
| `mysql` | MySQL Community and Enterprise, Percona Server for MySQL, managed MySQL (Amazon RDS and Aurora MySQL, Azure Database for MySQL, Google Cloud SQL) | MySQL 8.0 and every later LTS and innovation release (8.4, 9.x, 26.x) |
| `mariadb` | MariaDB Server, managed MariaDB | MariaDB 10.6 and later |

The two products share a protocol and much of their SQL, but their dump
formats, client tools, replication positions and account models differ. The
engines therefore share code where the products agree and keep the differences
in one place (`EngineFlavor`). A source configured for one product refuses a
server of the other product (`mysql.server-product-mismatch`,
`mariadb.server-product-mismatch`) and never uses the other product's tools.

Integration tests run against `mysql:8.0.46`, `mysql:26.10.0`,
`mariadb:10.6.28` and `mariadb:13.1.2`.

## 1. What the engines do

| Capability | Value |
|---|---|
| Backup kind | Full, logical (SQL text), and log: the binary logs since the previous link (section 9.1). No differential backups: the engines declare them unsupported with `mysql.differential-not-supported` (`mariadb.` for MariaDB), which the API returns as the reason a job of that kind cannot be created. |
| Unit | A schema (`database` unit), plus an optional accounts artifact (`globals` unit, see section 7). |
| Artifact | One `.sql` file per unit, written by the agent into its local staging directory; a log backup is one `.binlog.tar` with the raw binary log files. |
| Shared staging | Not needed: the dump streams from the tool to the agent. |
| Verification | Yes (completion marker, plausibility, optional trial load). |
| Restore | Into a new schema, or replacing an existing schema from the console (section 9). Accounts are restored by a separate, explicit operation. |
| Provisioning | Yes: creates a least-privilege backup account. |

Physical backups (XtraBackup, mariabackup) are not part of these engines.
Every schema dump records the binary log position of its snapshot; with an
exact position (section 6.2) binary log backups continue from it and a schema
can be restored to any second between its backups (section 9.1).

## 2. Setting up a source

Connection basics live in the server profile:

| Field | Meaning |
|---|---|
| `Connection.Host`, `Connection.Port` | Server address; the port defaults to 3306. Ignored for sockets. |
| `Connection.UserName` | Backup account. |
| `Connection.PasswordSecretName` | Name of the vault secret with the password (default `db-password-<source id>`). The password is never stored anywhere else. |
| `Connection.ConnectTimeoutSeconds` | Connect timeout for Laganor and for the client tools. |

Engine settings (`ServerProfile.EngineSettings`, strings):

| Setting | Values | Default | Meaning |
|---|---|---|---|
| `Transport` | `tcp`, `socket`, `pipe` | `tcp` | Unix socket or Windows named pipe instead of TCP. |
| `SocketPath` | path or pipe name | | Required for `socket` and `pipe`. |
| `TlsMode` | `none`, `preferred`, `required`, `verify-ca`, `verify-full` | `preferred` | TLS for Laganor's own connection and for the tools. |
| `TlsCaPath` | file | | CA certificate; required for `verify-ca` and `verify-full`. |
| `AllowPublicKeyRetrieval` | `true`, `false` | `false` | Lets `caching_sha2_password` fetch the server's RSA key on connections without TLS. Open to a man in the middle; prefer TLS. |
| `CommandTimeoutSeconds` | 0 to 86400 | 600 | Timeout of Laganor's own queries. |
| `RunTimeoutMinutes` | 0 to 10080 | 720 | Longest a dump or load may run; the tool is then stopped (`<engine>.tool-timeout`). 0 means no limit. |
| `ClientToolsDirectory` | folder | | Where to look for the client tools first (section 5). |
| `Consistency` | `single-transaction`, `lock-tables` | `single-transaction` | Section 6. |
| `RecordBinaryLogPosition` | `true`, `false` | `true` | Record where each dump sits in the binary log. |
| `BackupGlobals` | `true`, `false` | `false` | Also back up accounts, roles and grants as the `@globals` unit (section 7). |
| `TrialLoad` | `true`, `false` | `false` | Verify each dump by loading it into a scratch schema (section 8). |
| `RestoreDefiners` | `strip`, `keep` | `strip` | Section 9. |
| `RestoredEvents` | `disabled`, `keep` | `disabled` | Section 9. |

The connection test reports the product (MySQL, MariaDB or Percona Server),
the version, and in the environment details whether the server is a replica,
`read_only`, the GTID mode, whether binary logging is on, the binary log
format, the TLS version and, if one is detected, the managed service.

### 2.1 The backup account

The provisioner creates this account from a one-time administrative login that
is used for the call only and never stored. The equivalent SQL, with
`<schema>` repeated for every selected schema and `_`, `%` and `\` in schema
names escaped with `\`:

MySQL (8.0.20 and later; leave out `SHOW_ROUTINE` before 8.0.20):

```sql
CREATE USER 'laganor_backup'@'%' IDENTIFIED BY '<password>';
GRANT SELECT, SHOW VIEW, TRIGGER, EVENT, LOCK TABLES ON `<schema>`.* TO 'laganor_backup'@'%';
GRANT RELOAD, REPLICATION CLIENT ON *.* TO 'laganor_backup'@'%';
GRANT SHOW_ROUTINE ON *.* TO 'laganor_backup'@'%';
-- only with BackupGlobals:
GRANT SELECT ON `mysql`.* TO 'laganor_backup'@'%';
-- only with TrialLoad:
GRANT ALL PRIVILEGES ON `laganor\_verify\_%`.* TO 'laganor_backup'@'%';
```

MariaDB (10.6 and later; on 11.3 and later use `SHOW CREATE ROUTINE ON *.*`
instead of `SELECT ON mysql.proc`):

```sql
CREATE USER 'laganor_backup'@'%' IDENTIFIED BY '<password>';
GRANT SELECT, SHOW VIEW, TRIGGER, EVENT, LOCK TABLES ON `<schema>`.* TO 'laganor_backup'@'%';
GRANT BINLOG MONITOR ON *.* TO 'laganor_backup'@'%';
GRANT SELECT ON `mysql`.`proc` TO 'laganor_backup'@'%';
-- only with BackupGlobals:
GRANT SELECT ON `mysql`.* TO 'laganor_backup'@'%';
-- only with TrialLoad:
GRANT ALL PRIVILEGES ON `laganor\_verify\_%`.* TO 'laganor_backup'@'%';
```

Why each privilege is there:

| Privilege | Needed for |
|---|---|
| `SELECT` | Reading tables and views. |
| `SHOW VIEW` | `SHOW CREATE VIEW`. |
| `TRIGGER` | Seeing triggers; a dump silently leaves out triggers it cannot see. |
| `EVENT` | `SHOW EVENTS`; the dump fails without it. |
| `LOCK TABLES` | Only with `Consistency=lock-tables`. |
| `SHOW_ROUTINE`, `SHOW CREATE ROUTINE`, `SELECT ON mysql.proc` | Reading routines the account did not create; a dump silently leaves out routines it cannot read. |
| `RELOAD` (MySQL) | The short global lock that `--source-data` takes for an exact binary log position. |
| `REPLICATION CLIENT` (MySQL), `BINLOG MONITOR` (MariaDB) | Reading the binary log position. |
| `PROCESS` | Not granted. Without it Laganor passes `--no-tablespaces`, which a schema dump does not need. |

Without `RELOAD` or `REPLICATION CLIENT`/`BINLOG MONITOR` backups still work;
the binary log position is then approximate or missing (section 6.2).

### 2.2 Managed services

Amazon RDS and Aurora, Azure Database and Google Cloud SQL do not grant
`SUPER` and refuse `FLUSH TABLES WITH READ LOCK`, and some do not grant
`RELOAD`. Laganor detects these services from their system variables
(`aurora_*`, `rds_*`, a `/rdsdbbin` base directory, `azure_*`, `cloudsql_*`;
reported as `managed-service-detected`) and from the account's grants, and
adapts instead of failing:

- it never asks the tool for the global lock (`--source-data`) on a managed
  service, and records the binary log position read just before the dump
  instead (`before-snapshot`);
- it passes `--no-tablespaces` when `PROCESS` is missing;
- it reads privileges from `SHOW GRANTS` and never needs `SUPER`.

## 3. What is captured and what is not

Captured, per schema, by `mysqldump` (MySQL) or `mariadb-dump` (MariaDB) with
`--single-transaction` (or `--lock-tables`), `--routines --triggers --events
--hex-blob --quick --default-character-set=utf8mb4`:

- tables with their data, indexes, foreign keys, generated columns and
  character sets; binary data is written in hexadecimal;
- views, stored procedures and functions, triggers and events, with their
  definers (section 9);
- column histograms where the server has them (`--column-statistics` is turned
  off on MySQL servers without `COLUMN_STATISTICS`), and MySQL 26 masking
  policies when the account may read them.

The schema's default character set and collation, the server and tool
versions, the consistency mode, the tables without transactions and the binary
log position go into the manifest's `engineMetadata` (section 10). The dump is
written without `CREATE DATABASE` and `USE`, so it can be loaded into any
schema name.

Not captured by a schema dump:

- accounts, roles and grants (use `BackupGlobals`, section 7);
- other schemas referenced by views, routines or triggers;
- server configuration, plugins, user-defined functions in shared libraries,
  time zone tables, `mysql.*` system tables;
- tablespace definitions (`CREATE TABLESPACE`); tables in general tablespaces
  are restored into the default tablespace;
- the binary log itself; log backups copy it separately (section 9.1).

Warnings that the tool prints while it still succeeds (for example a masking
policy it may not read) are kept in `<engine>.toolWarnings`.

## 4. How the password reaches the tools

The tools never see the password on the command line or in their environment.
For every run Laganor writes an option file with `[client]` (user, password,
host, port or socket, TLS options) into `<data directory>/private/tmp`, created
owner-only through `IDataDirectoryHardening.CreatePrivateFile` (`Laganor.Platform`:
mode 0600 on Unix, the private directory's protected ACL on Windows), passes it
with `--defaults-file` as the first argument, and deletes it when the tool exits.
`--defaults-file` also keeps the tool from reading other option files. Values are
written in double quotes with the escapes the clients understand (`\\`, `\"`,
`\n`, `\r`, `\t`, `\b`). Files older than a day that a crashed process left
behind are deleted on the next run. Variables such as `MYSQL_PWD`, `MYSQL_HOST`
and `MYSQL_HOME` are removed from the tool's environment. Neither the password
nor the option file's content is ever logged.

## 5. Client tools

### 5.1 Licence

`mysqldump`, `mysql`, `mariadb-dump` and `mariadb` are GPL-licensed programs of
Oracle and the MariaDB Foundation. Laganor (AGPL-3.0) does not bundle them,
does not link to their libraries, and does not redistribute them in any of its
packages. It only runs them as separate programs that the administrator
installed. Laganor talks to the server itself through MySqlConnector (MIT);
Oracle's `MySql.Data` (GPL) is not used.

### 5.2 Which tool is used

| Engine | Dump tool | Load tool |
|---|---|---|
| `mysql` | `mysqldump` | `mysql` |
| `mariadb` | `mariadb-dump`, or `mysqldump` when it identifies itself as MariaDB's | `mariadb`, or `mysql` when it identifies itself as MariaDB's |

Discovery looks in this order and collects every candidate:

1. `ClientToolsDirectory`, including its subfolders down to three levels, so
   one folder can hold several versions (`tools/mysql/8.0.46/bin`,
   `tools/mysql/26.10.0/bin`);
2. well-known install locations: `%ProgramFiles%\MySQL\MySQL Server *\bin`,
   `%ProgramFiles%\MariaDB *\bin`, `/usr/bin`, `/usr/local/bin`,
   `/usr/local/mysql/bin`, `/usr/local/mariadb/bin`, `/opt/mysql/*/bin`,
   `/opt/mariadb/*/bin` and the Homebrew locations;
3. the folders on `PATH`.

Every candidate is identified by running it with `--version` (the result is
cached per file and modification time). Its product (MySQL, Percona Server,
MariaDB) and version come from that output.

### 5.3 Compatibility rule

A tool is used only when

1. it belongs to the server's product (MySQL or Percona tools for `mysql`,
   MariaDB tools for `mariadb`), and
2. its release series (major.minor) is the server's or newer, and for MySQL it
   is 8.0 or newer.

Among the usable tools Laganor prefers the configured folder, then the
well-known locations, then `PATH`; within one source it prefers the server's
own series, then the closest newer series, then the highest patch release.

Why this rule:

- The products are not interchangeable. MariaDB's documentation states that
  the sandbox command at the top of a current `mariadb-dump` output "cannot be
  interpreted by earlier versions of the `mariadb` command-line client" and
  that "an error is thrown if used against client versions that do not support
  it"; MySQL's `mysql` does not understand it at all. MySQL's `mysqldump`, in
  turn, sends statements and options MariaDB does not have (for example
  `--set-gtid-purged`, `--column-statistics`, `SHOW BINARY LOG STATUS`).
- A tool older than the server does not know the server's newer objects and
  syntax. MySQL documents that `--source-data` "sends a `SHOW BINARY LOG
  STATUS` statement to the server" and an `--output-as-version` option exists
  only because newer tools use newer terminology; MySQL 26 tools dump masking
  policies that older tools do not know.
- A newer tool can still talk to an older server of its product, but not in
  every respect: the integration tests show that `mysqldump` 26.10 against a
  MySQL 8.0 server fails with `--source-data`, because 8.0 has no `SHOW BINARY
  LOG STATUS`. Laganor therefore records the approximate position in that
  combination (section 6.2) and prefers a tool of the server's own series when
  several are installed.

When nothing usable is found, the backup fails with `<engine>.tool-not-found`,
`<engine>.tool-wrong-product` or `<engine>.tool-incompatible`, and the message
lists every candidate and why it was rejected. Preflight reports the same.

On Windows, MySQL's `mysqldump` receives its arguments in the system code page,
so a schema name with characters outside that code page cannot be passed to it
(`mysql.tool-arguments-not-unicode`; preflight probes this with a schema-only
dump). MariaDB's Windows tools use UTF-8 and are not affected. Run the agent on
Linux or in a container, or turn on Windows' "Use Unicode UTF-8 for worldwide
language support". Restores are not affected: the target schema is passed in
the option file.

### 5.4 Installing the tools

Install the tools of the product and series of your servers. Only the client
programs are needed, never a server.

**Windows.** MySQL: download the "Windows (x86, 64-bit), ZIP Archive" of the
server's series from dev.mysql.com, extract it and either keep it under
`C:\Program Files\MySQL\MySQL Server <series>` or set `ClientToolsDirectory`
to the folder. MariaDB: install the MSI from mariadb.org with only the client
components, or extract the ZIP package and set `ClientToolsDirectory`.

**Debian and Ubuntu.** MariaDB: `apt-get install mariadb-client`, or MariaDB's
own repository for a newer series. MySQL: Debian's `default-mysql-client` is
MariaDB's client and is refused for MySQL servers; on Ubuntu `apt-get install
mysql-client` installs MySQL's client of the release's series. For other series
use the MySQL APT repository (`apt-get install mysql-community-client`) or
extract the "Linux - Generic" minimal tarball from dev.mysql.com and point
`ClientToolsDirectory` at it.

**RHEL and compatible.** MySQL: `dnf install mysql` (AppStream) or the MySQL
Yum repository (`dnf install mysql-community-client`). MariaDB: `dnf install
mariadb` (AppStream) or MariaDB's repository (`dnf install MariaDB-client`).

**Container image.** Add the tools in a derived image, for example

```dockerfile
FROM <your laganor image>
RUN apt-get update \
 && apt-get install -y --no-install-recommends mariadb-client \
 && rm -rf /var/lib/apt/lists/*
```

for MariaDB, or copy `bin/mysqldump` and `bin/mysql` from MySQL's minimal
tarball into `/opt/mysql/<version>/bin` for MySQL. Alternatively mount a volume
with the tools and set `ClientToolsDirectory`. Several versions may sit side by
side; Laganor picks per server.

## 6. Consistency

### 6.1 Snapshot and tables without transactions

With `Consistency=single-transaction` (the default) the dump runs in one
`REPEATABLE READ` transaction started with a consistent snapshot. Tables of
InnoDB (and MyRocks, TokuDB) are consistent with each other at that moment and
nothing is locked; concurrent writes continue.

Tables of engines without transactions (MyISAM, Aria, MEMORY, CSV, ARCHIVE,
MERGE, FEDERATED and others) are not part of that snapshot: they are read
whenever the dump reaches them and may be inconsistent with each other and
with the InnoDB tables. Laganor lists them in preflight
(`non-transactional-tables`, warning) and in every backup
(`<engine>.nonTransactionalTables`, `<engine>.snapshotConsistent=false`).

`Consistency=lock-tables` dumps with `--lock-tables` instead: all tables of the
schema are read-locked for the whole dump of that schema, which makes them
consistent with each other. The consequence: every write to that schema waits
until its dump has finished, and consistency holds per schema, not across
schemas. Use it only when the tables without transactions matter and the
write pause is acceptable.

### 6.2 Binary log position

When binary logging is on and `RecordBinaryLogPosition` is true, the position
of the dump is recorded in the engine metadata:

| Source (`<engine>.binlogPositionSource`) | When | Meaning |
|---|---|---|
| `snapshot` | MySQL: single-transaction, `RELOAD` and `REPLICATION CLIENT`, not a managed service, and a tool of the same binary-log syntax as the server (both before or both from 8.2). MariaDB: single-transaction and `BINLOG MONITOR`. | Exact: MySQL's `--source-data=2` takes a global read lock for an instant to read the position; MariaDB's `--master-data=2 --gtid` takes it from the consistent snapshot. MySQL with GTIDs also records the executed GTID set (`--set-gtid-purged=COMMENTED`), MariaDB the `gtid_slave_pos`. |
| `before-snapshot` | Otherwise, when the position can be read. | Read immediately before the dump starts. The snapshot is at or after it, so replaying the binary log from there may repeat a few transactions that are already in the dump. |
| absent | No privilege to read the position, binary logging off, or recording turned off. | MariaDB still records `gtid_binlog_pos`. |

### 6.3 Replicas

Backing up a replica works and keeps load off the primary. The data is as
current as the replica; the recorded binary log position is the replica's own.
Preflight warns when the server is a replica so that replication lag is
checked before relying on the backups.

## 7. Accounts, roles and grants

Accounts are not part of a schema. They use Laganor's general model for
server-wide objects, the same one the PostgreSQL engine uses for roles and
tablespaces: with `BackupGlobals=true` the catalog lists one more unit per
source, named `@globals`, with the unit kind `globals` (manifest
`unitKind: "globals"`). It is backed up before the schemas of the same run,
stored under `<prefix>/@globals/<artifact id>/`, encrypted, and kept by its own
retention group. `@globals` in `Databases.Exclude` skips it, and a run limited
to named schemas includes it only when `@globals` is named. A schema literally
named `@globals` is a different unit (units are identified by kind and name).
The setting is off by default because the backup account then needs `SELECT`
on the `mysql` schema, which includes the password hashes.

The artifact is a SQL text file written by Laganor itself (not by the dump
tool), from `SHOW CREATE USER` and `SHOW GRANTS` for every account except the
product's system accounts (`mysql.sys`, `mysql.session`, `mysql.infoschema`,
`mariadb.sys`) and anonymous accounts:

1. `CREATE USER IF NOT EXISTS` (roles first; MariaDB roles as
   `CREATE ROLE IF NOT EXISTS`), with MySQL password hashes printed in
   hexadecimal (`print_identified_with_as_hex`);
2. all `GRANT` and `REVOKE` statements;
3. default roles (`ALTER USER ... DEFAULT ROLE`, `SET DEFAULT ROLE`), last,
   because they need the role grants.

It starts with `-- Laganor accounts and grants` and ends with
`-- Laganor accounts dump completed`; a file without the end marker fails
verification. Password hashes are inside this encrypted artifact only and are
never logged. Reading other accounts needs `SELECT` on the `mysql` schema.

Restoring a schema never touches accounts; an accounts artifact given to the
schema restore is refused (`<engine>.globals-restore-is-separate`); the engine recognizes it by the unit kind the restore passes on, and by its header. Accounts
are restored only by the explicit `MySqlBackupService.RestoreAccountsAsync`
operation, after the artifact has been fetched and decrypted (for example with
the restore service's `OutputPath`). It creates accounts that do not exist,
then applies their grants and default roles, and reports created, skipped and
failed accounts. Existing accounts are skipped by default or reported as
`<engine>.account-exists` with `ExistingAccounts=Fail`; `OnlyAccounts`
restricts the operation to listed `user@host` names. It never changes an
existing account's password or grants.

## 8. Verification

After every backup (when `Backup.VerifyAfterBackup` is on) and before every
restore:

- the file must start with the product's dump header
  (`<engine>.dump-not-recognized`) and end with the tool's completion marker
  `-- Dump completed`. A dump without the marker fails
  (`<engine>.dump-incomplete`), also when the tool's exit code was 0;
- the backup itself fails when the tool reports objects it could not read
  (`-- insufficient privileges ...`), and when the dump is smaller than 1% of
  a schema of at least 256 MiB (`<engine>.dump-implausibly-small`);
- with `TrialLoad=true`, the dump is loaded into a scratch schema
  `laganor_verify_<random>` exactly as a restore would, and the scratch schema
  is dropped afterwards, also when loading fails
  (`<engine>.trial-load-failed`).

## 9. Restore

A schema artifact is restored into a new schema on a server of the same
engine:

1. The target schema must not exist (`core.target-database-exists`).
2. It is created with the character set and collation recorded at backup.
3. The dump is streamed into the product's client (`mysql` or `mariadb`,
   chosen by the rule in section 5.3 against the target server) with
   `--binary-mode`, the target schema given in the option file. On the way:
   - `SET @@SESSION.SQL_LOG_BIN`, `SET @MYSQLDUMP_TEMP_LOG_BIN` and
     `SET @@GLOBAL.GTID_PURGED` statements are removed (replaced by empty
     lines, so error line numbers still match the file). The restore is
     therefore written to the target's binary log and replicated like any
     other change, and it never tries to change the target's GTID state;
   - with `RestoreDefiners=strip` (default) every `DEFINER=` clause is removed,
     so views, routines, triggers and events belong to the restoring account
     and the restore does not need `SET_USER_ID`/`SUPER` or the original
     users. `keep` keeps them; the original users must then exist;
   - with `RestoredEvents=disabled` (default) events are created disabled and
     any still enabled are disabled afterwards, so a copy does not start
     running scheduled jobs;
   - qualified references to the original schema (`` `shop`.customers`` or
     `shop.customers`) in definitions are rewritten to the restored schema, so
     the copy is self-contained. Data rows are never changed.
4. When the client fails, its error output is returned
   (`<engine>.restore-failed`, the first 20 error lines) and the new schema is
   dropped.

**From the console** (`MySqlEngineRestore`, see
[jobs-and-chains.md](jobs-and-chains.md#25-restoring-from-the-console)):

- **New schema**: as above.
- **Replace**: the dump is first loaded into a scratch schema
  `lgnr_<16 hex>` and that schema is dropped again; only when that load
  succeeded is the existing schema dropped and the dump loaded under its name.
  A failure of the first load leaves the existing schema unchanged
  (`existing-unchanged`); a failure of the second leaves it removed
  (`existing-removed`). There is no rename for schemas, so the load runs twice.
  Replacing needs the global `CREATE` privilege and `DROP` on the schema
  (`<engine>.restore-replace-permission-missing`); a new schema needs the
  global `CREATE` privilege (`<engine>.restore-create-permission-missing`).
  When the grants cannot be read the check assumes they are present.
- **Consistency check**: `CHECK TABLE` on every base table of the restored
  schema; a row of type `error`, or a `status` other than `OK`, is an error.
- **Point in time**: with log backups, see section 9.1.
- **Declared unsupported**: restoring
  state (`<engine>.no-restoring-state`), file placement
  (`<engine>.no-file-placement`), target disk space
  (`<engine>.disk-space-not-reported`).
- System schema names are refused (`<engine>.restore-name-reserved`).

### 9.1 Binary log backups and point-in-time restore

A log job copies the binary logs of the server since the previous link of the
schema's chain:

1. The chain check (`MySqlChain`) picks the link to continue from: the newest
   stored log backup, otherwise the newest stored full backup whose snapshot
   position is exact (`binlogPositionSource` `snapshot`). A full with only an
   approximate position cannot start a chain
   (`<engine>.binlog-position-not-exact`); a log backup that was not stored
   breaks it (`core.chain-base-failed`) unless a newer exact full exists. The
   check also needs binary logging on (`<engine>.binlog-off`), the ROW format
   (`<engine>.binlog-format-not-row`), and the file where the chain continues
   still on the server (`<engine>.binlog-purged`). A broken chain takes a full
   backup first when the job's rule allows it.
2. The backup runs `FLUSH BINARY LOGS`, lists the files with
   `SHOW BINARY LOGS` and copies every closed file from the start file on with
   `mysqlbinlog --read-from-remote-server --raw` (`mariadb-binlog` for
   MariaDB). Every copied file is read back event by event before it is
   packed into a tar file. The metadata records the start (the previous
   link's end), the end (the first event of the new current file), the files
   and the server's identity (`server_uuid`, MariaDB `server_id`); a changed
   identity breaks the chain (`<engine>.binlog-server-changed`).
3. The account needs `REPLICATION SLAVE` (copy), `REPLICATION CLIENT`
   (MariaDB: `BINLOG MONITOR`) to list the logs and `RELOAD` or
   `BINLOG_ADMIN` to flush them (`<engine>.binlog-privilege-missing`). The
   binary log tool is the product's own client tool, installed by the
   administrator like the dump tool; it is never bundled (section 5.1).

The binary logs hold the changes of every schema of the server, so each
schema's log backup carries the whole files of its range; a server with many
schemas and log jobs stores the binary logs once per schema.

**Restore.** The plan is one full backup and the log backups that continue
from it. After the full is loaded the binary logs are decoded from the full's
position with `--database` (MySQL filters on the target name after
`--rewrite-db`, MariaDB on the source name), `--rewrite-db` when the schema
gets another name and, on MySQL, `--skip-gtids`, and applied with the client
in binary mode. For a point in time Laganor reads the event headers itself
and stops before the first transaction (GTID event) that started after the
chosen second, so the stop does not depend on the time zone of the computer
that runs the tool; it stops at whole seconds of the server's event times.
Failures are `<engine>.binlog-apply-failed`.

**Preflight.** When the source has an enabled log job, the check
`<engine>.binary-log-backup` reports whether binary logging is on in ROW
format, the full backup's position is exact, the privileges are there and the
tool is installed (errors), and warns when the server removes binary logs
(`binlog_expire_logs_seconds`) sooner than twice the longest gap between log
backups over a week (`<engine>.log-backup-retention-short`).

## 10. Engine metadata

Keys are prefixed with the engine id (`mysql.` or `mariadb.`):

| Key | Content |
|---|---|
| `artifactKind` | `schema-dump` or `accounts` |
| `serverProduct`, `serverVersion` | Server at backup |
| `schema` | Original schema name |
| `toolProduct`, `toolVersion` | Dump tool used |
| `characterSet`, `collation` | Schema defaults, used on restore |
| `consistency` | `single-transaction` or `lock-tables` |
| `snapshotConsistent` | `false` when tables without transactions were dumped without locks |
| `nonTransactionalTables` | `table:engine` list |
| `binlogFile`, `binlogPosition`, `binlogPositionSource` | Section 6.2 |
| `gtidExecuted` (MySQL), `gtidBinlogPos` (MariaDB) | GTID state |
| `toolWarnings` | Warnings of a successful tool run |
| `accounts` | Number of accounts in an accounts artifact |

## 11. Diagnostic codes

Errors and findings use the engine id as namespace, for example
`mysql.tool-not-found` and `mariadb.tool-not-found`. English and Turkish
descriptions and fix texts are in `Resources/MySqlText(.tr).resx` and are read
with `MySqlText.Describe` and `MySqlText.Fix`.

Errors: `server-product-mismatch`, `server-version-unsupported`,
`tool-not-found`, `tool-wrong-product`, `tool-incompatible`,
`tool-arguments-not-unicode`, `tool-failed`, `tool-timeout`, `dump-incomplete`,
`dump-implausibly-small`, `dump-not-recognized`, `authentication-failed`,
`server-unreachable`, `tls-failed`, `privilege-missing`, `schema-not-found`,
`packet-too-large`, `connection-lost`, `lock-not-permitted`, `restore-failed`,
`trial-load-failed`, `globals-restore-is-separate`, `account-exists`,
`integrated-authentication-unsupported`, `invalid-name`, `binlog-off`,
`binlog-purged`, `binlog-format-not-row`, `binlog-position-not-exact`,
`binlog-privilege-missing`, `binlog-read-failed`, `binlog-apply-failed`,
`binlog-server-changed`. Errors of the tool
are classified from its error numbers and messages; unknown ones are
`tool-failed` with the tool's output.

Preflight checks (`<engine>.<check>` unless marked core): `core.connection`,
`tls`, `product`, `server-version`, `managed-service`, `core.scope`,
`dump-tool`, `restore-tool`, `core.backup-permission`, `routines`,
`consistency`, `max-allowed-packet`, `replication`, `binary-log`,
`binary-log-backup` (only with an enabled log job), `accounts`,
`core.staging`, `core.disk-space`. The disk space check compares the staging
free space with the largest selected schemas (data and indexes) that are dumped
at the same time: one, or as many as the most parallel enabled job backs up
together. Each dump is deleted from the staging folder once it is uploaded, so
nothing else accumulates there. The packet check compares
twice the largest average row (hexadecimal binary data) with the server's
`max_allowed_packet`.

## 12. Differences between the products that matter here

| Topic | MySQL | MariaDB |
|---|---|---|
| Tools | `mysqldump`, `mysql` | `mariadb-dump`, `mariadb` (also installed as `mysqldump`/`mysql`) |
| Dump header | `-- MySQL dump` | sandbox command, then `-- MariaDB dump` |
| Exact position | `--source-data=2`, needs `RELOAD` (global read lock for an instant) | `--master-data=2 --gtid` with `--single-transaction` uses the snapshot's position, no `RELOAD` |
| Position privilege | `REPLICATION CLIENT` | `BINLOG MONITOR` |
| Position statement | `SHOW BINARY LOG STATUS` from 8.2, `SHOW MASTER STATUS` before | `SHOW BINLOG STATUS` / `SHOW MASTER STATUS` |
| GTIDs | `gtid_executed` (UUID sets); dumps get `--set-gtid-purged=OFF` or `COMMENTED` | `gtid_binlog_pos` (domain-server-sequence) |
| Routine privilege | `SHOW_ROUTINE` (8.0.20+) | `SHOW CREATE ROUTINE` (11.3+) or `SELECT` on `mysql.proc` |
| Roles | accounts with a host, `mysql.role_edges` | no host, `is_role` |
| Password hashes | binary for `caching_sha2_password`, printed in hex | text |
| Trigger definitions | normalized, unqualified | keep the original text, including schema qualifiers |
| Windows arguments | system code page | UTF-8 |
| TLS on the client | `ssl-mode` | `ssl`, `ssl-ca`, `ssl-verify-server-cert` (verified by default from 11.4) |
| Default server TLS | on (auto-generated certificate) | off before 11.4, on from 11.4 |
