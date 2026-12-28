# Data directory layout and permissions

Laganor keeps everything it writes on the local machine under one **data
directory root**:

| Platform | Default root |
|---|---|
| Windows | `%ProgramData%\Laganor` |
| Linux | `/var/lib/laganor` |
| macOS (development) | `~/Library/Application Support/Laganor` |
| any | the value of `LAGANOR_HOME`, if set |

`AppPaths` resolves the root and every path below it; nothing else in Laganor
builds these paths itself.

## Layout

```
<root>/                      traversable, not owner-only
  laganor.json               optional bootstrap configuration (written by an administrator, never by Laganor)
  private/                   hardened: only Laganor's own accounts
    secrets.vault            secret vault (docs/secret-vault.md)
    secrets.vault.*          vault safety copy, lock, wrapped key (dpapi)
    vault.key                vault key file (keyfile protector, default location)
    laganor.db               SQLite database (docs/configuration.md)
    laganor.db-wal, -shm     SQLite write-ahead log and shared memory
    laganor.db.pre-migration-<UTC timestamp>
                             safety copy taken before a schema migration
    setup-token              one-time setup token, only while no administrator exists
    network.json             network settings saved from the web console (docs/network-and-tls.md)
    logs/                    rolling log files laganord-<date>.log
    locks/                   per-server run locks
    tmp/                     short-lived owner-only files: the option file that hands a database password to a client tool, a backup decrypted for a download (download-*) or for a copy to another target (copy-*); deleted after use, and leftovers of the last two are removed at start-up
  staging/                   default staging root, permissions managed separately
    <server id>/             per-server staging directory
      <database>_<time>Z.<ext>          the engine's plaintext backup, deleted once every target has it or gave up
      restore/                          restored plaintext backups; <file>.laganor-partial while downloading
```

## Why three permission zones

The root used to be hardened as a whole. That broke two real deployments:

1. A database engine whose server writes the backup file itself (SQL Server
   `BACKUP TO DISK` on the same machine) writes into the staging directory as
   *its own* service account. An owner-only root keeps it out.
2. An administrator who runs the command-line tool creates the vault as their
   own account; a Windows service running under another account then cannot
   read it.

The layout separates the concerns: secrets and state live in `private/`, which
is hardened; backup artifacts in transit live in `staging/`, whose access is
granted per deployment; the root only has to be traversable.

## Root

When the root does not exist, Laganor creates it itself (IDataDirectoryHardening.CreateRoot)
with explicit permissions instead of inheriting them:

| Platform | Created with |
|---|---|
| Windows | protected DACL: full control for SYSTEM, BUILTIN\Administrators, the creating account (unless it is an elevated administrator, which Administrators already covers) and the accounts in Secrets:PrivateDirectoryAccounts; read and execute, inherited, for BUILTIN\Users; nothing else |
| Unix | mode 0755 regardless of the umask |

The default %ProgramData% ACL lets every user create subfolders. Inheriting it
would let any local user create private/ or staging/ before Laganor does and
remain the owner of it, and an owner can always change a directory's
permissions back. With the explicit ACL ordinary users can still read and
traverse the root, which is what the database engine's account needs to reach
staging/, but they cannot create anything in it. A root that already exists is
never changed; Laganor never puts data directly into it.

## `private/`

Hardened by `IDataDirectoryHardening` (`Laganor.Platform`) when the vault or the
database is created; see [secret-vault.md](secret-vault.md), section 8, for the
exact rules. In short:

| Platform | Who has access |
|---|---|
| Windows | protected DACL: SYSTEM, BUILTIN\Administrators, the account that created it, and the accounts passed as `additionalPrincipals` (for example the service account). Files created inside inherit this ACL. |
| Unix | owner-only: directory 0700, files 0600, owned by the account Laganor runs as. Other accounts cannot be added; run Laganor commands as the service account. |

Checks (`IDataDirectoryHardening.Check`) treat SYSTEM, Administrators, the
current account, the accounts in the bootstrap setting
`Secrets:PrivateDirectoryAccounts` and the accounts passed to the call as
expected. On Unix the database file is created with mode 0600 before SQLite
opens it, so its `-wal` and `-shm` files get the same mode.

**Owner.** The check also verifies the owner of `private/`: on Windows it must
be SYSTEM, BUILTIN\Administrators, the current account or one of the expected
accounts above; on Unix it must be the effective user. Any other owner is
reported as `core.hardening-wrong-owner`, and Laganor refuses to use the
directory: `Apply` (and therefore creating the vault or the database in it)
throws `DataDirectoryException` with the code
`core.private-directory-foreign-owner` before changing anything, and the server
stops at the data directory stage with exit code 3. To recover, delete the
directory if it holds nothing of value, or give it to a trusted account, for
example `icacls <root>\private /setowner *S-1-5-32-544 /T` (Administrators) or
`chown -R laganor: /var/lib/laganor/private`. On Windows the owner of files
inside `private/` is not checked: a file written by an administrator's
command-line tool belongs to that administrator, and the directory ACL already
decides who can read it. On Unix the key file check keeps requiring the
effective user as owner ([secret-vault.md](secret-vault.md), section 4.2).

## `staging/`

Prepared by `IStagingDirectoryPermissions.Prepare`, which only creates the
directory if it is missing:

| Platform | Created with |
|---|---|
| Windows | protected DACL: SYSTEM, BUILTIN\Administrators and the current account, inherited by children |
| Unix | mode 0700, owned by the current account |

`Prepare` with additional accounts (an administrator preparing the layout for a
Windows service, `laganor local prepare-service --account`) also gives those
accounts full control: when it creates the directory, and by adding them to an
existing one; it never removes an entry. On Unix the accounts are ignored, as
the service account itself owns the directory there. Otherwise an existing
staging directory is never changed. Granting the database engine's
account (for example `NT SERVICE\MSSQLSERVER`, a domain account, or the
`mssql` user) is a separate, explicit step that belongs to the staging
preparation work and is not done here.

Staging holds unencrypted database backups between the engine writing them and
Laganor uploading them, so it must not be readable by everybody. That is why it
is not left to inherit the root's ACL on Windows.

A SQL Server source with a staging share ([staging-share.md](staging-share.md))
uses its per-server staging directory as a local spool: Laganor copies each
backup from the share into it and each restore file from it to the share, so
the database engine never needs access to this directory.

Log backups that wait for their upload stay in this directory. Next to them,
`<backup file>.pending.json` describes a log backup that is being taken or was
not finished, and `laganor-wal-*` folders hold the WAL that an interrupted
PostgreSQL log backup had already received. The next run of the job uses and
removes them ([storage.md](storage.md#23-log-backups-that-no-target-stored));
deleting them by hand breaks the backup chain and costs a full backup.

Encryption happens while uploading: the plaintext file is read, encrypted in
memory chunk by chunk and streamed to every storage target, so no encrypted
copy (`.enc`) and no other intermediate file is ever written to local disk,
neither in staging nor in the system's temporary directory. The plaintext file
is deleted as soon as every target has committed its copy or exhausted its
retries ([storage.md](storage.md)). A restore streams the other way and writes
only the decrypted plaintext into `restore/`.

`IStagingDirectoryPermissions.Check` reports the current state for preflight:

| Field | Meaning |
|---|---|
| `Exists` | the directory exists |
| `Writable` | the current account could create and delete a probe file in it |
| `InheritsPermissions` | Windows: the DACL is not protected (it inherits from the root) |
| `Access` | every access entry: Windows account and rights; Unix `owner:<uid>`, `group`, `other` with their `rwx` bits |
| `Findings` | `core.staging-path-missing`, `core.staging-not-writable`, `core.staging-inherits-permissions`, `core.staging-check-failed` |

A per-server `StagingDirectory` or a global `Backup.StagingDirectory` replaces
the default root; the same rules apply to it, but Laganor does not create or
check a configured path until the staging preparation step does.

## Preparing the layout

`DataDirectoryLayout` (`Laganor.Core.Platform`) ties the pieces together:

| Method | Effect |
|---|---|
| `EnsureRoot()` | creates the root with the permissions described above if it is missing |
| `Prepare(additionalPrincipals)` | creates the root if missing, hardens `private/` (granting the additional accounts on Windows), creates `staging/` if missing |
| `EnsurePrivateDirectory()` | creates and hardens `private/` if it does not exist; otherwise requires a trusted owner |
| `RequireTrustedOwner(additionalPrincipals)` | the hardening report of `private/`; throws `core.private-directory-foreign-owner` for a foreign owner and `core.data-directory-inaccessible` when the check cannot run |
| `Check(additionalPrincipals)` | the hardening report of `private/` and the staging report |

Setup code that runs as an administrator for a Windows service passes the
service account, for example:

```csharp
layout.Prepare(["NT SERVICE\\laganord"]);
vault.Initialize(additionalPrincipals: ["NT SERVICE\\laganord"]);
```

and the bootstrap configuration of both the service and the command-line tool
lists the same account in `Secrets:PrivateDirectoryAccounts`, so neither
reports it as unexpected.
