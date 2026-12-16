# Google Drive storage

Kind `google-drive` (`Laganor.Storage.GoogleDrive`) writes backups to Google
Drive through the Drive v3 REST interface. It needs no Google client library:
tokens, uploads and listings are plain HTTPS requests to `oauth2.googleapis.com`
and `www.googleapis.com`, which Laganor only makes for a target the
administrator configured.

## Two ways to write

| `account` | Where | Credentials | Scope |
|---|---|---|---|
| `my-drive` (default) | The Drive of a Google account | An OAuth client (type Web application) of the administrator's own Google Cloud project; the account is connected once in the console | `drive.file`: Laganor sees only the files and folders it created itself |
| `shared-drive` | A shared drive in Google Workspace | A service account key; the service account is a member of the shared drive | `drive`, limited by the shared drive membership |

A service account has no storage of its own (`google-drive.service-account-no-quota`),
so it can only write to a shared drive. Laganor ships no OAuth client of its own:
every installation registers its own.

## Settings and secrets

| Setting | Meaning |
|---|---|
| `account` | `my-drive` or `shared-drive`. |
| `clientId` | OAuth client ID (`my-drive`). Required. |
| `authorizedAccount` | E-mail address of the connected account (`my-drive`), written by the connection, shown in the console. Not a secret. |
| `sharedDriveId` | ID of the shared drive (`shared-drive`). Required. |
| `folder` | Folder path below My Drive or the shared drive, default `Laganor`; created when missing. |
| `deleteMode` | `delete` (default) deletes backups permanently; `trash` moves them to the Drive trash, where they still count against the storage quota for 30 days. In a shared drive only a Manager may delete permanently. |

| Secret | Meaning |
|---|---|
| `client-secret` | OAuth client secret (`my-drive`). Required before the account can be connected. |
| `refresh-token` | Written only by the connection; never typed. |
| `service-account-key` | JSON key of the service account (`shared-drive`). |

## Connecting the account

The console asks the server to start a connection for the storage target draft
(`POST /storage-target-drafts/{id}/authorization`). The server refuses while
the client secret is missing, creates a pending connection (authorization code
with PKCE S256, a single-use state valid for 10 minutes and a binding cookie
`__Host-laganor-storage-auth`, SameSite=Lax) and returns Google's consent
address with `access_type=offline` and `prompt=consent`.

Google returns to `GET /api/v1/storage/google-drive/callback`, which must be
registered as an authorized redirect address of the OAuth client. Laganor builds
the full address from the address the console is open with, so the account is
connected from that same address. Google refuses a redirect address with an IP
address or a local name such as `.local`; the console says so and shows an SSH
tunnel (`ssh -L 8443:localhost:8443 <host>`) that opens it as
`https://localhost:8443`, an address Google accepts. The callback
accepts the answer only once and only from the browser that started it, redeems
the code, stores the refresh token as a draft secret and the account address as
`authorizedAccount`, writes the audit record `storage-target.authorized`
(success or failure with the reason code; never the token) and returns to the
wizard (`/add-target?draft=...` or `/storage-targets/{id}/edit?draft=...`).

An OAuth app in the Testing state lets only its listed test users sign in, and
Google ends refresh tokens of such apps after 7 days
(`google-drive.authorization-expired`); publish the app (In production) for a
lasting connection.

## Behaviour

- **Keys and folders**: a key `a/b/c` is the file `c` in the folder `a/b` below
  the configured folder. Drive allows several items with the same name in one
  folder: Laganor treats all same-named folders on a path as one folder, writes
  into the oldest, and reads the newest of same-named files; a put removes
  older files with the same name after its upload has finished. The configured
  folder is looked up only directly below My Drive or the shared drive.
- **Uploads** are resumable sessions of 8 MiB parts; a file appears only when
  its last part is accepted, so a failed or cancelled put leaves nothing
  visible. Laganor computes SHA-256 and MD5 while uploading and compares them
  with the checksums Drive reports; a mismatch deletes the upload and fails the
  put (`storage.integrity-mismatch`).
- **Reads** support ranges. Listings are treated as eventually consistent.
- **Free space** comes from `about.storageQuota` for My Drive; for a shared
  drive it is not known.
- **Limits**: 5 TB per file; Google limits uploads to 750 GB per account and
  day (`google-drive.daily-upload-limit`, retried later). Rate limits and
  server errors are retried with backoff.
- **No lock**: Drive cannot lock files; keep a second copy on a target that can.
- **Checks** add a permission check that warns when the backup folder is shared
  with anyone who has the link or with the whole organisation
  (`google-drive.folder-shared`).

## Error codes

| Code | Meaning |
|---|---|
| `google-drive.not-authorized` | The account is not connected. |
| `google-drive.authorization-expired` | Google no longer accepts the refresh token; connect again. |
| `google-drive.client-invalid` | Google does not accept the client ID or secret. |
| `google-drive.client-secret-required` | The connection cannot start without the client secret. |
| `google-drive.service-account-key-invalid`, `google-drive.service-account-refused` | The key is missing, malformed, deleted or disabled. |
| `google-drive.shared-drive-not-found` | The shared drive does not exist or the service account is not a member. |
| `google-drive.access-denied`, `google-drive.cannot-delete` | Missing rights; permanent deletion in a shared drive needs Manager. |
| `google-drive.quota-exceeded`, `google-drive.service-account-no-quota` | No storage left, or a service account writing outside a shared drive. |
| `google-drive.daily-upload-limit`, `google-drive.rate-limited`, `google-drive.unreachable` | Transient; retried. |

## Tests

`tests/Laganor.Storage.GoogleDrive.Tests` runs the storage contract against an
in-memory fake of the Drive REST interface, and the behaviour tests (folders,
duplicates, trash, checksums, error mapping, PKCE, the signed service account
assertion). The same contract runs against a real account when
`LAGANOR_TEST_GOOGLE_DRIVE_TOKEN_FILE` names a token file written by
`tools/google-drive-test-token/token.mjs`, and against a shared drive when
`LAGANOR_TEST_GOOGLE_SERVICE_ACCOUNT_FILE` and `LAGANOR_TEST_GOOGLE_SHARED_DRIVE_ID`
are set; otherwise those tests are skipped with the reason.
