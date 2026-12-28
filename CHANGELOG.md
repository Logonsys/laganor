# Changelog

All notable changes to Laganor are listed here. The format follows
[Keep a Changelog](https://keepachangelog.com/en/1.1.0/) and versions follow
[Semantic Versioning](https://semver.org/). Each release section is also the
text of its GitHub release.

## [Unreleased]

## [1.4.2]

### Fixed

- Retention could delete log and differential backups that their own rule still
  kept, because it looked only at the age of the full backup at the start of
  the chain. A weekly full kept for 3 days took its logs of the last days with
  it, although the console showed them as kept. A chain now stays as long as
  the rule of any of its backups keeps it, and the console and the deletion use
  the same computation. The last copy of a full backup also stays while logs on
  another target need it, and the storage estimate of a job counts the full
  backups that are kept for their logs.
- A log backup that no target accepted was deleted from the staging folder.
  The database server hands out each stretch of its log once, so the changes in
  it were missing from every later restore. The file now waits in the staging
  folder; the next run uploads it, checks it against its checksum first, and
  goes on with the same chain. A retry uploads the same file instead of taking
  another log backup, and stopping a run no longer throws away a log backup
  that was already taken.
- A log backup that the server had handed out was also lost when it could not
  be finished: when the staging share refused the file, when its verification
  failed, when SQL Server wrote it straight to S3 and the manifest failed, when
  its log sequence numbers could not be read, or when the connection broke or
  the service died just after SQL Server had finished it. Laganor now records
  every log backup before it asks for it, keeps what the server finished, and
  the next run completes it before the chain goes on.
- PostgreSQL 13 and 14: a WAL backup could miss the WAL since the previous
  backup and still be reported as successful, because `pg_receivewal` started
  at the server's current position instead of the slot's. WAL backups with
  missing segments are now refused, and those already stored are recognised:
  the restore page offers no moment behind such a gap, and the next log job
  takes a whole-server full backup and starts a new chain.
- A WAL backup that failed, timed out or was stopped halfway could lose the
  segments it had already received. They now stay in the staging folder and the
  next WAL backup continues with them.
- The console called a full backup expired although it was kept because logs on
  another target still needed it. It now names the chain and the date.
- Databases whose names differ only in letter case (`Orders` and `orders`) are
  two databases. One of them was silently left out of the backups, and the two
  shared their restore points and retention.
- A restore on SQL Server with the login that Laganor creates was reported as
  failed although the database was complete: that login may not run
  `DBCC CHECKDB` on the copy, and Laganor took the refused check for a broken
  restore and tried to remove the database. The restore page now says before
  the start that the check will not run, and the finished database stays.
- A restore drill with such a login left its copy on the server every time. It
  is now refused before it starts, with the permission it needs.
- Every restore over the staging share left an empty `run-<id>` folder on the
  SQL Server machine.
- The fix shown for a file missing on the staging share, and for a folder
  outside it, held an unfilled `{serverPath}` or `{shareRoot}`.
- Changing the language of the console left the note on the permissions a
  database account needs in the previous language for a while.
- Two jobs that started in the same second gave the backups of a database the
  same file name. The name now ends with eight digits of the backup's id
  (`Sales_20261201_013000Z-0a1b2c3d.bak`). Backups with the earlier names stay
  readable.

### Changed

- Deleting a backup by hand says before the confirmation how many other
  backups depend on it and cannot be restored without it.
- A run without an active encryption key fails before it takes the backup, not
  after it.

## [1.4.1]

### Fixed

- Adding a SQL Server source could lose the *Download script* button of the
  staging share for good. Testing an existing share with a typed password and
  then switching back to *Create the share with a script* made the console
  take that password for a share the script had made: it said that Laganor
  already had a share, hid the script and the account choice, and tested the
  share as `laganor-staging` with the typed password. The switch no longer
  carries the password over, and a share that Laganor already has now offers
  *Set the share up again with a script*, which brings back the folder, the
  account choice and the download.
- The account of a staging share can be written as `user@domain` as well as
  `DOMAIN\user`. The setup script refused the first form, and the console
  sent it with the domain of the account that was there before.

### Changed

- The e-mail channel form calls its shared choice *The mail server set up
  above* and no longer *Laganor's mail server*, which read as if Laganor
  ran a mail service of its own. The hint says so in words.

## [1.4.0]

### Added

- The *Daily* row of the calendar retention rule (*Daily, weekly, monthly*)
  has a second box: how many of the newest backups of each day stay. A job
  that runs four times a day with *Daily* 7 and 2 in that box keeps its last
  two backups of each of the last 7 days. The preview shows with the job's own
  times which backups of a day stay. Saved rules keep one a day as before
  (`keepPerDay` 1).
- Laganor looks for new versions. Once a day it downloads the signed release
  announcement `release.json`, checks its signature against a key built into
  Laganor, and compares the version with its own; the request carries nothing
  about the installation. A newer version appears in the top bar, among the
  warnings and in the new *New versions* box of the System page, which says
  whether it fixes security problems and how this installation is updated.
  Administrators can check at once, turn the check off or point it at a copy on
  their own server (settings section `updates`, `laganor settings updates`,
  `laganor system check-updates`). Every release publishes the announcement and
  its signature.

### Fixed

- The setup wizard did not preselect the time zone of a machine that names it
  with an old alias of the IANA database, such as `Turkey` on macOS or
  `US/Eastern`, because the list holds only current names. The machine's zone is
  now reported by its current name (`Europe/Istanbul`, `America/New_York`) when
  the rules are the same.
- On macOS, and on Linux where `statx` is refused, preparing a data directory
  owned by another account failed with a bare access error instead of saying
  that the directory belongs to another account.
- After a staging share script was downloaded, a new source for the same SQL
  Server machine said that Laganor already had a share there, although the
  script might never have run, and showed `C:\LaganorStaging` even when the
  script shared another folder. Only a share that a saved source uses is now
  taken as ready; otherwise the console offers the script again.
- Adding or editing a source or storage target answered *Source not found*
  when the draft had ended on the server (after two idle hours, or because
  Laganor restarted) and the form had not changed since. The console now opens
  a new draft and repeats the action, or asks for the password or secrets again
  when they ended with the old draft.
- The setup script of the staging share stopped at its firewall step when
  Laganor reached SQL Server over a link-local IPv6 address, which is common
  for `.local` names: SQL Server reports such an address with its zone
  (`fe80::...%9`) and Windows Firewall refuses it, so the share was created but
  never tested and the password stayed in the script. The script now gets the
  address without its zone, and an IPv4 client reported as `::ffff:a.b.c.d` as
  plain IPv4.
- The link to the source code on the System page and in `GET /system/info`
  (`sourceUrl`), which the AGPL source offer relies on, pointed at
  `github.com/laganor/laganor`, a repository that does not exist. It now points
  at `github.com/logonsys/laganor`, where the releases are built.
- The staging step showed the shared folder on the SQL Server machine only for
  an existing share, so a share created by the script was always on
  `C:\LaganorStaging` and a folder on another drive was refused as outside the
  share. The shared folder can now be changed before the script is downloaded,
  and the source's folder moves with it.
- The disk space check of SQL Server and PostgreSQL sources multiplied a run by
  `Retention.LocalDays` and warned that backups kept on this machine would not
  fit, although each backup is deleted from the staging folder once it is
  uploaded. The check now needs room for the largest backups staged at the same
  time (one, or as many as the most parallel job backs up together), plus the
  compressed copy while Laganor compresses one. MySQL and MariaDB count
  parallel jobs too. A stored warning from the old check says to run the checks
  again.
- The MSI failed with the bare error 1722 when `prepare-service` refused the
  data directory, for example one left behind by running `laganord` once
  without elevation, whose owner is that administrator. A data directory owned
  by a member of the local Administrators group is now given to the
  Administrators group and used; for any other owner the installer shows the
  reason and how to fix it, and logs the output of `prepare-service`.

### Changed

- The retention step of a storage target says what it asks and that no source
  is needed yet, names its rules *A number of days* and *Daily, weekly,
  monthly*, and shows which backups stay today: the first day a day rule still
  keeps, or a table of the days, Mondays, firsts of the month and New Year days
  the calendar rows keep, with the total and the oldest date. The job's
  *Storage and retention* edits a rule with the same fields and sentences,
  names the target's own rule under a rule the job sets for itself and spells
  out a calendar rule instead of *7 daily, 5 weekly*. Its preview follows the
  job's schedule: the weekdays it runs on, how many backups a day rule keeps,
  and how many of the several backups a job takes a day the calendar rule
  keeps. The calendar rule opens with an example of what 7 / 5 / 12 means. The
  storage target page spells out a calendar rule the same way.
- The MSI checks the console's port before it installs anything. When 8443 is
  taken, the wizard names the program holding it and offers the next free
  port; a silent installation takes the next free port and logs it, and one
  given `PORT=N` uses that port or stops when it is taken. The port is written
  to the network settings only on a new installation, with the new
  `laganor local prepare-service --port`; an upgrade or an address already set
  keeps its own.
- The MSI's last page says where the console is and opens it, and the Start
  menu gets *Laganor console* and *Laganor setup token*. They open
  `console.url`, which the service keeps at the address it listens on, so they
  follow a port or host name changed later in the console.

## [1.3.0]

### Added

- Laganor reaches the staging folder on the SQL Server machine by itself, with
  its own SMB client (SMB 2.0.2 to 3.1.1, signing, AES encryption). A container
  or Linux installation needs no mount and no change to `compose.yaml`.
- The staging step creates a setup script for the SQL Server machine: it
  creates a local user or uses an existing account, the folder, the share and
  a firewall rule for Laganor's address only, then tests the share. The console
  turns green when Laganor reaches it.
- A second source on the same machine reuses the share without another step.
- The connection step can create the backup login with a sysadmin sign-in that
  is used once and not stored.
- New check: Laganor reaches the staging share, with one short fix per failure.

### Changed

- Hints, fixes and warnings in the console are one short sentence each.
- In a container, a staging folder that cannot be written points to the share
  on the SQL Server machine.

### Security

- An Operator could test an unsaved connection that named an existing source
  and another host, and Laganor sent the source's stored password to that host.
  The stored password is now used only for the saved server.
- Binary log names from a MySQL or MariaDB server could be read by
  `mysqlbinlog` as options. Names must now be plain file names.
- ASP.NET data protection keys stay in memory and are never written to disk.
- The keys page warns when the vault key is a file in the data folder.
- Release builds no longer use the Actions cache.
- Every change to a JSON document stored in the database now needs a
  migration, so an older Laganor refuses the database instead of failing to
  read it.
- New document: [threat model](docs/threat-model.md).

## [1.2.0]

### Added

- Retention can keep every backup of the last N days; new targets keep 30
  days. Thinning out by calendar stays available, and jobs can set either rule.
- A job can start at several times of the chosen days, for example 08:00,
  12:00, 16:00 and 22:00, without a cron expression.
- The databases step has a switch that turns every user database on or off.
- The Google Drive connection step lists the preparation in Google Cloud.

### Changed

- In a container, a staging folder that cannot be written points to mounting
  the share in `compose.override.yaml`; the container guide has a verified SMB
  example.
- The Turkish texts call log backups "log" instead of the word that also means
  daily.
- The staging step says that a service account without a network identity
  writes only to folders on its own machine.

### Fixed

- Values typed into the add source form before the engines were loaded were
  lost.

## [1.1.0]

### Added

- A mail server set up once under Notifications; e-mail channels can send
  through it instead of their own settings.
- First steps on the server page: storage target, source and backup job, until
  all three exist.
- The staging folder can be on the SQL Server machine when both machines run
  Windows, with a script for that machine; the checks recommend the layout that
  works and offer the other one.
- The install scripts ask for another port when 8443 is in use and keep the
  chosen port in `.env`.

### Changed

- The staging folder step fills in both paths from what it detected, names the
  SMB requirement (TCP port 445) and warns when the Laganor machine cannot find
  the account SQL Server writes as.
- The SQL Server connection step names the permissions the account needs, and
  a permission that is missing names the role that grants it.
- The Google Drive connection explains where the redirect address comes from,
  warns before connecting when the console was opened with an IP address or a
  local name, and shows the 7-day limit of an app in Testing status up front.

### Fixed

- SQL Server logins created by provisioning could back up but not verify the
  backups; provisioning now grants `CREATE ANY DATABASE`, and the checks warn
  when a login lacks it.

## [1.0.0]

First release.

- Backups of PostgreSQL, SQL Server, MySQL and MariaDB through pluggable engines:
  full, differential and log backups where the engine has them, whole-server
  PostgreSQL backups with WAL, and point-in-time restores.
- Client-side encryption with escrowed keys, compression, and storage on file
  systems and shares, S3-compatible storage, Azure Blob, SFTP and Google Drive,
  with object lock where the storage offers it.
- Jobs with schedules, chains and retention, restore drills, notifications,
  monitoring, a web console in English and Turkish, a REST API and the `laganor`
  command-line tool.
- Container image, deb and rpm packages with a systemd unit, and an MSI for
  Windows.
