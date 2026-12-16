# Threat model

This document lists what Laganor protects, who could attack it, how each
attack is met, and what is left to the operator. It was written with the
security review of version 1.3.0, which read the whole code base.

## 1. What is worth protecting

| Asset | Where it lives | Why it matters |
|---|---|---|
| Backup content | Storage targets, staging folders | Full copies of production databases. |
| Master keys | Keyring in the vault, escrow files | Opening any backup needs one. Losing all of them loses every backup. |
| Vault | `private/secrets.vault` | Database, storage, mail, SSO and share passwords, TOTP seeds. |
| Database logins | Vault, SQL Server and other engines | Laganor's backup logins can read every selected database. |
| Console accounts and tokens | `laganor.db` (hashes only) | An administrator can change every setting. |
| Audit log | `laganor.db`, hash chain | Shows who did what. |

## 2. Trust boundaries

```
browser / CLI --HTTPS--> laganord --TDS, libpq, MySQL--> database servers
                          |
                          +--SMB 3.x, encrypted--> SQL Server staging share
                          +--HTTPS, SFTP--> storage targets
                          +--HTTPS--> SSO provider, KMS, secret stores, mail
```

Everything outside `laganord` and its data folder is untrusted input: requests,
answers from database servers, storage targets, identity providers and SMB
servers.

## 3. Attackers and how each one is met

### 3.1 Someone on the network without an account

- Every route needs a session or API token except sign-in, first-run setup,
  the SSO and storage authorization callbacks and `/healthz`; tests check the
  policy of every route for every role.
- Sessions are random 256-bit tokens kept only as hashes, in a
  `__Host-` cookie that is `HttpOnly`, `Secure` and `SameSite=Strict`. Unsafe
  methods also need a CSRF token derived from the session, and cross-site
  requests are refused.
- Sign-in is rate limited per address, accounts lock after failures, unknown
  users cost the same time as known ones. Passwords use PBKDF2-SHA512 with
  210 000 rounds. TOTP codes cannot be replayed.
- The setup token is a one-time random file readable only by the service
  account, compared in constant time and deleted after use.
- SSO checks the issuer, the signature (RSA or ECDSA only), audience, `azp`,
  nonce, expiry and PKCE; accounts are linked by issuer and subject, never by
  user name. Return addresses are local paths only.
- Responses carry a strict CSP, `frame-ancestors 'none'`, `nosniff`,
  `no-referrer` and HSTS; forwarded headers are honoured only from configured
  proxies. Errors return a code, never exception text.

### 3.2 A signed-in user with a low role

- Viewer, Operator and Administrator are checked on the server for every
  route. API tokens can only narrow the role of their owner.
- Secrets are write-only through the API: responses say whether a secret is
  stored, never its value.
- Fixed in 1.3.0: an Operator could test an unsaved connection that named an
  existing source and a host of their own, and Laganor sent that source's
  stored password to that host. The stored password is now used only when the
  engine, host, port, user and engine settings equal the saved source.

### 3.3 A compromised or malicious database server

A database server controls names and messages that Laganor reads.

- Database names reach local files only through a sanitized file name, and
  reach T-SQL, SQL and tool arguments only quoted or after `--`.
- Connection data for PostgreSQL tools goes through private service and
  password files that refuse line breaks; tools run without a shell.
- Fixed in 1.3.0: binary log names from a MySQL or MariaDB server were passed
  to `mysqlbinlog` as arguments, so a server could name a log
  `--result-file=...` and make Laganor write files where it chose. Names must
  now be plain file names and options end with `--`.
- The server already holds its own data, so it learns nothing new from a
  backup. Backup logins created by Laganor get only backup rights in the
  selected databases (on SQL Server `db_backupoperator`, plus `CREATE ANY
  DATABASE` for restores to a new name).

### 3.4 A compromised storage target

- Backups are encrypted and authenticated before they leave the machine
  (AES-256-GCM per chunk, per-file keys, key commitment, truncation and
  reordering detection; see [encryption-format.md](encryption-format.md)).
  A storage provider sees sizes and times, not content, and cannot change a
  backup without the restore failing.
- Object lock (S3) and immutability policies (Azure) stop a stolen storage
  credential from deleting copies inside the retention period. Laganor shows
  the minimum access each target needs.
- File names read back from storage are reduced to plain names before they
  touch the local disk.

### 3.5 A malicious SMB server or someone on the path to it

- The staging share is used only with SMB 3.x encryption by default; a server
  that does not encrypt is refused. Responses must be signed once signed in,
  and the server must prove it knows the password before any file is read.
- Guest and anonymous sessions, NTLMv1 and DFS referrals are refused.
- Local files are written only to paths Laganor chose; names from the server
  are never used as local paths.
- The setup script is built only from checked values, single-quoted, and
  refuses drive roots and system folders as the shared folder.

### 3.6 Someone who copies the data folder

- The vault is encrypted with a key that lives outside the data folder when
  the host allows it: DPAPI on Windows, an encrypted systemd credential on
  Linux packages, a Docker secret or environment variable in a container, or a
  key management service.
- Where none of these exist the key is a file inside the data folder, and a
  copy of the folder opens every secret. The keys page now says so in red.
- ASP.NET data protection keys are kept in memory only; Laganor stores nothing
  that needs them.
- Master keys never leave the vault unencrypted; escrow files use
  PBKDF2-SHA256 with 600 000 rounds and a passphrase of at least 12 characters.

### 3.7 A compromised Laganor host

Nothing on the host itself stops an attacker who runs code as the service
account: they can read the vault, the keys and every login. What limits the
damage:

- Backup logins created by Laganor are not `sysadmin`; the sysadmin
  credential used to create them is used once and not stored.
- Storage credentials can be limited to the minimum access policy, and object
  lock keeps existing copies even if the attacker deletes through Laganor.
- Escrowed master keys let a clean installation open old backups after the
  host is rebuilt.
- The audit log is a hash chain; `GET /audit/verification` shows where it was
  changed.
- The Linux service runs as an unprivileged user under a strict systemd
  sandbox; the container runs as uid 10001 on a read-only file system; the
  Windows service runs as the virtual account `NT SERVICE\laganord`.

### 3.8 A tampered or fake release

- Container images, packages, the MSI, the SBOM and `SHA256SUMS` are signed
  with Sigstore and carry build provenance; [verifying-releases.md](verifying-releases.md)
  gives the commands.
- Release builds no longer restore anything from the shared Actions cache, so
  a poisoned cache cannot reach a signed artifact.
- Every action is pinned to a commit, workflows get read-only tokens unless a
  job needs more, and checkouts do not keep credentials.
- The MSI has no Authenticode signature yet; verify it with the Sigstore
  bundle.

### 3.9 A malicious contribution

- `master` is protected: merges need the ten CI checks and outside
  contributors' runs need approval or the `run-ci` label.
- CI on pull requests runs with read-only permissions and no secrets.
- Dependabot proposes updates; a maintainer reviews and merges them.

## 4. Rolling back after a bad release

Downgrading Laganor over a database written by a newer version is refused
with a clear message, and a copy of the database is taken before every
migration. A test now requires a migration for every change to a JSON document
stored in the database, so an older version never meets a field it does not
know and stops instead of starting with half-read settings.

## 5. Accepted risks

| Risk | Why it is accepted |
|---|---|
| NTLM against the staging share | SMB servers in workgroups accept nothing else; the share account has rights only on the staging folder. |
| `verifyTls: false`, `TrustServerCertificate`, share encryption off | Only an administrator can set them, and each is shown as a warning. |
| Administrators can import a configuration naming any vault secret | Administrators can already read every setting and run any restore. |
| No Authenticode signature on the MSI | Waiting for SignPath Foundation; the Sigstore bundle covers the gap. |
| Key file in the data folder on hosts without a key service | Shown on the keys page with the alternatives. |
