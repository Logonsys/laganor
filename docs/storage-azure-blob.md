# Azure Blob Storage provider

Kind `azure-blob` (`Laganor.Storage.AzureBlob`) stores backups as block blobs
in one container of an Azure Storage account. It works with the public Azure
cloud, the sovereign clouds (Azure China, Azure Government), custom domains and
the Azurite emulator. The general storage contract, the upload pipeline, the
catalog and retention are described in [storage.md](storage.md).

## 1. Settings

Settings are non-secret and stored with the target. Unknown settings are
refused (`azure-blob.unknown-setting`); every diagnostic names its field as
`settings.<name>`.

| Setting | Meaning |
|---|---|
| `accountName` | Storage account name (3 to 24 lower-case letters and digits). Required unless `serviceUrl` is set; always required for `shared-key`. The service URL is then `https://<accountName>.blob.<endpointSuffix>/`. |
| `endpointSuffix` | `core.windows.net` by default. `core.chinacloudapi.cn` for Azure China, `core.usgovcloudapi.net` for Azure Government. Not allowed together with `serviceUrl`. |
| `serviceUrl` | Full blob service URL instead of `accountName` + `endpointSuffix`, for a custom domain, a private endpoint name or Azurite (`http://127.0.0.1:10000/devstoreaccount1`). It must not carry a query string or user information (`azure-blob.service-url-has-credentials`): a SAS token goes into the secret vault, never into a URL setting. |
| `allowInsecureHttp` | `true` to allow an `http` service URL. Meant for Azurite only; without it an `http` URL is refused (`azure-blob.insecure-endpoint`). Over plain HTTP a SAS token travels in clear text. |
| `container` | Container name (3 to 63 characters: lower-case letters, digits, single inner hyphens, or `$root`). Required. Laganor never creates the container; a missing one is `azure-blob.container-not-found`. |
| `prefix` | Optional key prefix inside the container, for example `site-a/laganor`. A trailing `/` is ignored. Every blob of the target lives below it, and listings never leave it. |
| `authentication` | `shared-key`, `sas`, `managed-identity`, `workload-identity` or `client-secret` (see section 2). Required. |
| `tenantId` | Microsoft Entra tenant id (GUID) or tenant domain. Required for `workload-identity` and `client-secret`. |
| `clientId` | Application (client) id, a GUID. Required for `workload-identity` and `client-secret`; for `managed-identity` it selects a user-assigned identity (omit it for the system-assigned identity). |
| `authorityHost` | Optional Entra authority (`https` URL). By default it follows the cloud of the endpoint: Azure China and Azure Government use their own authority, everything else the public one. |
| `accessTier` | `hot`, `cool`, `cold` or `archive`. Omit it to use the account's default tier. See section 4 before choosing `archive`. |
| `blockSizeBytes` | Block size of uploads, 65536 (64 KiB) to 268435456 (256 MiB). Default 8388608 (8 MiB). |
| `uploadConcurrency` | Blocks uploaded at the same time per object, 1 to 32. Default 4. |
| `requestTimeoutSeconds` | Time limit of one network operation, 5 to 3600. Default 300. A timeout is a transient error. |
| `immutability` | `none` (default), `unlocked` or `locked`: a version-level immutability policy on every blob the target writes (section 5). |
| `immutabilityDays` | Retention of that policy in days, 1 to 146000. Required when `immutability` is not `none`, refused otherwise. |
| `encryptionScope` | Name of an encryption scope of the account (3 to 63 letters and digits) to encrypt the blobs with, for example one backed by a customer-managed key. |

A connection string is never accepted (`azure-blob.connection-string-not-allowed`,
and Core refuses it as `storage.secret-value-not-allowed`), because it contains
the account key.

Example:

```json
{
  "accountName": "contosobackups",
  "container": "laganor",
  "prefix": "erp-site",
  "authentication": "managed-identity",
  "accessTier": "cool",
  "immutability": "unlocked",
  "immutabilityDays": 35
}
```

## 2. Authentication

Secrets live in the secret vault under `storage-<target id>-<secret name>`
(`IStorageTargetRepository.SetSecretAsync`). Only the secret of the chosen
method is read.

| Method | Secret | Notes |
|---|---|---|
| `shared-key` | `account-key` | One of the two account access keys (base64). Gives full control of the account; prefer an Entra method. Refused when the account disallows shared key access (`KeyBasedAuthenticationNotPermitted`, reported as `storage.access-denied`). |
| `sas` | `sas-token` | A SAS token, with or without the leading `?`. A container SAS (service SAS) or a user delegation SAS scoped to the container is enough. Rotate it before it expires; an expired token is an authentication error. |
| `managed-identity` | none | The system-assigned identity of the VM, App Service or container host, or a user-assigned identity selected with `clientId`. |
| `workload-identity` | none | Kubernetes workload identity (AKS) or any federated token file: set `tenantId` and `clientId`; the token file is read from `AZURE_FEDERATED_TOKEN_FILE`, which the workload identity webhook sets. |
| `client-secret` | `client-secret` | An app registration with a client secret; set `tenantId` and `clientId`. |

Keys, SAS tokens, client secrets, signatures and signed URLs never appear in
errors or logs: Laganor builds its own messages from the HTTP status, the
service error code and the request id, never from SDK exception text (which
can contain the request URL with its SAS query string), does not attach SDK
exceptions as inner exceptions, and switches the SDK's own logging off.

### 2.1 Minimum permissions

Laganor needs, on the container: create and write blobs (staged blocks and the
block list), read blobs and their properties, list blobs, and delete blobs. It
reads the container properties for the probe.

| Access | Without immutability | With immutability (section 5) |
|---|---|---|
| Azure RBAC role, assigned at the container scope | `Storage Blob Data Contributor` | `Storage Blob Data Owner`, or a custom role that adds `Microsoft.Storage/storageAccounts/blobServices/containers/blobs/immutableStorage/runAsSuperUser/action` to `Storage Blob Data Contributor` |
| SAS permissions | `r`, `a`, `c`, `w`, `d`, `l` (read, add, create, write, delete, list); add `x` (delete version) when versioning is on, so the probe can remove its own test version | the same plus `i` (set immutability policy) |

The probe also tries to read the account's blob service properties to report
blob soft delete. That needs account-level access (the account key, an account
SAS with `srt=s`, or a role such as `Storage Account Contributor`); without it
the probe says "unknown" and still succeeds.

Example container SAS with the Azure CLI (one year):

```sh
az storage container generate-sas --account-name contosobackups --name laganor \
  --permissions racwdl --expiry 2027-12-01T00:00Z --https-only --auth-mode key -o tsv
```

## 3. Uploads, integrity and the memory bound

A put is a block blob upload in two phases:

1. The stream (not seekable, length unknown) is cut into blocks. Up to
   `uploadConcurrency` blocks are staged at the same time (Put Block), each with
   its own block id (a random per-upload prefix plus the block number, so
   concurrent uploads to the same name never mix blocks).
2. When the stream ends, the block list is committed (Put Block List). Only
   then does the blob exist or change; readers see the old blob, or nothing,
   until that moment. An empty object is a commit of an empty block list.

If the source fails, the put is cancelled or a block fails for good, the block
list is never committed. The staged blocks are simply abandoned: they are not
visible, not listed, and the service discards uncommitted blocks after 7 days
(or when another commit to the same name happens). An existing blob of that
name is untouched. When two uploads to the same name race, the first commit
wins and the other one fails with `azure-blob.block-list-conflict` (transient,
so Core retries it).

**Block size and the 50,000-block limit.** A block blob has at most 50,000
committed blocks. Core always announces the exact length of an object, so the
block size is `blockSizeBytes`, or `length / 40,000` rounded up to whole MiB
when that is larger: every object fits in 40,000 blocks with room to spare. If
a stream turns out longer than announced, the block size doubles every 2,000
blocks after block 40,000. Blocks are at most 1 GiB, so the largest object is
50,000 x 1 GiB (about 48.8 TiB), which the provider declares as
`MaxObjectSizeBytes`; Core refuses a larger upload before sending anything.

**Memory bound.** At most `uploadConcurrency` blocks are held in memory per
object being uploaded: a block buffer is taken only after a concurrency slot is
free, and given back when that block has been staged. The bound is therefore
`blockSizeBytes x uploadConcurrency` per copy in flight (32 MiB with the
defaults), on top of Core's own chunk buffers (see storage.md section 2.1). For
objects larger than `40,000 x blockSizeBytes` (about 312 GiB with the defaults)
the larger block size above replaces `blockSizeBytes` in that product. Buffers
come from the shared array pool and are reused between blocks. The bound is
asserted by the tests.

**Retries.** The Azure SDK's own retries are switched off so they do not
multiply with Core's retry policy. A block that fails with a transient error is
sent again at most twice (three attempts, waiting 1 s and 2 s) before the put
fails; the commit is not retried by the provider. After that, Core's retry
policy of the target repeats the whole put with a fresh encryption pass.

**Integrity.** Every block is sent with a transactional MD5 (`Content-MD5`),
which the service checks before it accepts the block; a mismatch is
`storage.integrity-mismatch` (transient). Reads are 4 MiB ranged requests with
a transactional MD5 per range, checked by the SDK, and pinned to the blob's
ETag (`If-Match`), so a blob replaced during a read fails the read instead of
mixing versions. MD5 is used instead of CRC64 because the SDK sends CRC64 in a
newer framing that not every endpoint (for example Azurite) understands.

The SHA-256 of the bytes that were sent is stored as blob metadata
`laganor_sha256` for later comparison. It is computed by Laganor, not by the
service, so the provider does not report it as a stored checksum
(`ReportsChecksum` is false); Core's end-to-end check is the ciphertext SHA-256
in the manifest, verified on every restore.

Capabilities: atomic publish, strongly consistent listing, ranged reads,
immutability when `immutability` is not `none`, no stored-object checksum.

## 4. Access tiers and archive

`accessTier` sets the tier of each blob when it is committed. Cool, cold and
archive have minimum storage periods (30, 90 and 180 days); deleting earlier
(for example by retention) is charged as if the blob had stayed that long, so
choose a tier that matches the target's retention.

**Archive needs rehydration before restore.** A blob in the archive tier cannot
be read. With `accessTier: archive`:

- Data objects are archived. Manifests (`manifest.json` and
  `manifest.json.enc`) are not: they stay in the account's default tier, so a
  catalog rebuild and the consistency sweep keep working.
- A restore that reaches an archived copy fails on that copy with
  `azure-blob.blob-archived` (permanent, with a message that says the blob must
  be rehydrated). Core records the attempt and tries the next copy of the
  artifact on another target.
- To restore from the archived copy itself, rehydrate the data blob first:
  change its tier to hot, cool or cold (`az storage blob set-tier --tier Cool
  --rehydrate-priority Standard ...`) or copy it to an online tier. Standard
  priority takes up to 15 hours, high priority usually less than one hour for
  blobs under 10 GiB. Then run the restore again.

Keep at least one copy of recent backups on a target that is not archived if
restores have to be fast.

## 5. Immutability

With `immutability: unlocked` or `locked`, every blob the target writes (data
objects and manifests) is committed with a version-level immutability policy
that expires `immutabilityDays` after the upload. When Core passes a
retain-until date with a put (`StoragePutOptions.RetainUntilUtc`), that date is
used, or the configured one if it is later. A retain-until date from Core is
honoured even when `immutability` is `none`; the policy is then unlocked. The
policy is part of the commit request, so there is no moment in which the blob
exists unprotected.

- **Unlocked**: the policy can be shortened or removed by someone with the
  required permission; good for testing.
- **Locked**: the policy can only be extended; nobody, including the account
  owner, can delete the blob before it expires. Use it for compliance and
  protection against ransomware, and test with `unlocked` first.

**Prerequisites**: version-level immutability support must be enabled on the
storage account or on the container, which requires blob versioning. It can be
enabled when the account or container is created, or migrated on an existing
container (`az storage container-rm migrate-vlw`). The probe reports
`version-level immutability support: on/off` and fails with
`azure-blob.immutability-not-enabled` when the target asks for immutability but
the container cannot provide it. A write refused for the same reason has the
same code. The identity needs the permissions in section 2.1.

**Deleting a protected blob** is refused by the service. The provider reports
`storage.object-immutable` (kind `ImmutableRefused`) with the blob's
retain-until date, read from its properties. Retention keeps the copy, records
the refusal and does not try again before that date (storage.md section 4).
A legal hold or a container-level time-based retention policy is reported the
same way.

## 6. Soft delete and versioning

`DeleteAsync` deletes the current blob (and its snapshots). What remains
depends on the account's data protection settings:

| Setting | What a delete leaves behind |
|---|---|
| Neither | Nothing; the data is gone. |
| Blob soft delete (N days) | The blob is soft-deleted and can be undeleted for N days, and is billed until then. Listings, the catalog and Laganor no longer see it. |
| Blob versioning | The current version becomes a previous version, which stays (and is billed) until it is deleted, typically by a lifecycle management rule such as "delete previous versions after N days". |
| Both | As versioning; deleting a previous version then soft-deletes it. |

Laganor counts a deleted blob as deleted in every case. If you rely on soft
delete or versioning for recovery, remember that the storage cost of deleted
backups continues for that period. The probe writes, reads and deletes a small
blob under `<prefix>/.laganor-probe/`; with versioning it also deletes the
version it created (this needs the delete-version permission), and with soft
delete that 4 KiB blob stays soft-deleted for the retention period.

## 7. Probe

`ProbeAsync` checks, in this order:

1. The container exists (`azure-blob.container-not-found` otherwise) and, where
   the credentials allow it, reports version-level immutability support, a
   container immutability policy and a legal hold.
2. The clock skew between this machine and the service, from the `Date` header
   of the response. Azure refuses requests whose time is more than 15 minutes
   off; such a skew fails the probe with `azure-blob.clock-skew`.
3. Blob soft delete of the account, when readable.
4. A write (with `If-None-Match: *`), read and delete round trip that leaves no
   visible blob behind, and whether versioning is on (the write returned a
   version id).

The findings are listed in the probe's detail text, for example
`container: exists; version-level immutability support: off; ...; clock skew: +0.4 s; blob soft delete: 7 days; versioning: off`.

## 8. Errors

| Condition | Kind | Code |
|---|---|---|
| Throttling (429, 503 `ServerBusy`) | Transient | `azure-blob.throttled` |
| Server errors (500, 502, 504), timeouts (408, `OperationTimedOut`, request timeout), network failures | Transient | `storage.unavailable` |
| Blob changed during a read (412) | Transient | `storage.unavailable` |
| Block list conflict (`InvalidBlockList`) | Transient | `azure-blob.block-list-conflict` |
| Checksum mismatch (`Md5Mismatch`, `Crc64Mismatch`) | Transient | `storage.integrity-mismatch` |
| 401, `AuthenticationFailed`, `InvalidAuthenticationInfo`, Entra sign-in failure, missing secret | Authentication | `storage.authentication-failed`, `storage.secret-missing` |
| 403 authorization failures, shared key disabled | Authentication | `storage.access-denied` |
| Container missing | Permanent | `azure-blob.container-not-found` |
| Blob missing | NotFound | `storage.not-found` |
| Immutable blob (`BlobImmutableDueToPolicy`, legal hold) | ImmutableRefused | `storage.object-immutable` |
| Version-level immutability not enabled | Permanent | `azure-blob.immutability-not-enabled` |
| Archived blob | Permanent | `azure-blob.blob-archived` |
| Encryption scope missing or disabled | Permanent | `azure-blob.encryption-scope-unavailable` |
| Object too large | Permanent | `storage.object-too-large` |
| Key segment ending in `.`; blob name over 1024 characters | Permanent | `azure-blob.unsupported-key`, `azure-blob.name-too-long` |
| Any other refusal | Permanent | `azure-blob.request-refused` |

## 9. Testing with Azurite

The integration tests run the shared storage contract suite and Azure-specific
cases against Azurite (`mcr.microsoft.com/azure-storage/azurite:3.38.0`, started
with `--skipApiVersionCheck`) with shared key and SAS authentication. Use
`serviceUrl: http://127.0.0.1:10000/devstoreaccount1`, `allowInsecureHttp: true`,
`accountName: devstoreaccount1` and Azurite's well-known account key.

Azurite verifies block MD5s, supports all four access tiers and refuses to read
archived blobs, so those paths are tested against it. It accepts but does not
enforce immutability policies, and does not support versioning, soft delete
settings, encryption scopes or Entra sign-in. Those paths are covered by unit tests of the requests the
provider builds and of its error mapping, not by a real service.
