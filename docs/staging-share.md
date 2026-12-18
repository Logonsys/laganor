# Staging share

SQL Server writes each backup file itself, into a folder on its own machine.
When Laganor runs on another machine (in a container, on Linux, or on Windows
without a trust between the domains), Laganor reaches that folder as an SMB share
with its own built-in client. No mount, no `compose.override.yaml` and no extra
container capabilities are needed.

## How it works

- The source keeps three paths: the folder SQL Server writes to
  (`serverStagingDirectory`, for example `C:\LaganorStaging\erp`), the shared
  folder it lies in (`stagingShare.serverRoot`, `C:\LaganorStaging`) and a local
  spool folder in Laganor's data directory (`stagingDirectory`, the default).
- A backup: SQL Server writes the file to its folder, Laganor checks it with
  `RESTORE VERIFYONLY` when the job verifies, copies it into the spool over the
  share (resuming after a broken connection, at most five attempts), removes it
  from the share and then compresses, hashes, encrypts and uploads it as before.
- A restore: Laganor decodes each file into the spool, copies it to the share,
  lets SQL Server restore it and removes it from the share before the next one,
  so the share holds at most one file at a time.
- The local spool needs room for one backup; the share needs room for one backup.

## Client

`Laganor.Shares.Smb` is Laganor's own SMB 2 and 3 client (dialects 2.0.2 to
3.1.1). It signs in with NTLMv2 inside SPNEGO, signs every message when the
connection is not encrypted, and encrypts with AES-GCM or AES-CCM when the server
offers SMB 3 encryption. Laganor always asks for encryption; a source requires it
by default (`stagingShare.requireEncryption`) and the check warns when a server
cannot encrypt. A guest session is refused as a failed sign-in. DFS shares and
SQL Server failover cluster instances are not supported. Kerberos is not used.

## Credentials

The share password is kept only in the vault, as `staging-share-<host>-<share>-<hash>`; sources on the same machine and share use the same entry.
Sources on the same machine share it: a second source finds the share of the
first and needs no further step. The password never appears in logs, audit
records or API responses (`passwordStored` tells only whether it exists).

## The setup script

On the staging step the console offers **Download script for SERVER**. The
shared folder is `C:\LaganorStaging` unless it is changed on that step, for
example to `E:\LaganorStaging`; it cannot be a drive root or a system folder,
and the source's folder must lie inside it. The script is generated for that
machine from validated values (every value quoted
for PowerShell), saved with a UTF-8 byte order mark for Windows PowerShell 5.1,
and run once as an administrator. Each step prints one line before it acts:

1. Checks the machine name and that the SQL Server service runs there; stops on a
   domain controller in local user mode, on a share name that points elsewhere,
   and on a script whose password was already cleared.
2. Creates the local user `laganor-staging` (a random 32 character password that
   never expires and is a member of no group), or uses the existing account the
   console was given.
3. Creates the folder with a protected ACL: SYSTEM and Administrators (by SID)
   full control, the SQL Server service account and the Laganor account modify.
4. Shares it as `laganor-staging` with change access for the Laganor account,
   access-based enumeration, no offline caching and SMB encryption.
5. Allows TCP 445 inbound only from the address SQL Server sees Laganor connect
   from (`CONNECTIONPROPERTY('client_net_address')`), as the firewall rule
   `Laganor-Staging-SMB-In`.
6. Tests the share as the new account and, in local user mode, removes the
   password from the script file.

The script does not call Laganor. The console tests the share every five
seconds for 15 minutes after the download and turns green when Laganor reaches
it. The script is idempotent: running it again resets the password of the local
user and keeps the share. `-Undo` removes the share, the firewall rule and a user
the script created; the folder stays. `-Force` runs it on a machine with another
name.

## Existing share

**Use an existing share** takes the machine, the share name, the shared folder on
that machine, a user (`DOMAIN\user` or `user@domain`) and its password. Nothing is created on the
server; **Test the share** signs in, creates the source's folder, writes and
removes a test file and reports the free space.

## Checks and failures

The check **Laganor reaches the staging share** (`core.staging-share`) signs in,
creates the folder, writes and removes a test file, and reports the SMB dialect,
the free space and whether the connection is encrypted. The server write check
then finds SQL Server's probe file through the share. Failures carry the codes
`core.share-*` with one short fix each, for example `core.share-unreachable`
(TCP 445 does not answer), `core.share-sign-in-failed`,
`core.share-account-restricted` (a policy denies network sign-in to local
accounts; use a domain account), `core.share-not-found`,
`core.share-access-denied`, `core.share-not-encrypted` and
`core.share-folder-outside`. A run that cannot reach the share fails with the
same code.
