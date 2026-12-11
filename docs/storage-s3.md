# S3 and S3-compatible storage

Kind `s3` (`Laganor.Storage.S3`) stores backups in an Amazon S3 bucket or in a
service that speaks the S3 API: MinIO, Ceph RGW, Garage, Wasabi, Backblaze B2
(S3 API), Cloudflare R2 and others. It uses the official AWS SDK for .NET
(`AWSSDK.S3`, Apache-2.0). The general provider contract, the pipeline and the
catalog are described in [storage.md](storage.md).

## 1. Settings

Settings are the target's non-secret `settings` object. Unknown settings are
refused (`s3.unknown-setting`), values of the wrong type or out of range are
`s3.setting-invalid`; every diagnostic carries the field path, for example
`settings.partSizeMiB`.

| Setting | Default | Meaning |
|---|---|---|
| `endpoint` | none (AWS) | `https://host[:port]` or `http://host[:port]` of an S3-compatible service. No path, query or user info. Leave it out for AWS. |
| `region` | `us-east-1` with an endpoint | AWS region, for example `eu-central-1`. Required without `endpoint` (`s3.region-required`). With an endpoint it is the signing region; most compatible services accept `us-east-1`, R2 wants `auto`, Garage uses its configured region (`garage` by default). |
| `bucket` | | Bucket name, 3 to 63 characters (`s3.bucket-required`). Laganor never creates buckets. |
| `prefix` | none | Key prefix inside the bucket, for example `laganor/prod`. A trailing `/` is added; each segment follows the storage key rules. Every object Laganor writes, lists or deletes is below it. |
| `authentication` | `access-key` | `access-key`: an access key id and the secret `secret-access-key`. `ambient`: the AWS default credential chain (environment variables, shared profile, web identity token, ECS task role, EC2 instance role). Ambient credentials are only used when chosen here; a missing secret never falls back to them. |
| `accessKeyId` | | Required with `access-key` (`s3.access-key-id-required`), refused with `ambient` (`s3.access-key-id-not-allowed`). |
| `forcePathStyle` | `true` with an endpoint, `false` for AWS | Path-style addressing (`host/bucket/key`) instead of virtual-hosted style (`bucket.host/key`). Most self-hosted services need path style. |
| `verifyTls` | `true` | `false` accepts any server certificate. This is a warning-level diagnostic (`s3.tls-verification-disabled`) and is logged as a warning every time a storage is created. Prefer adding the service's CA to the machine's trust store. A plain `http` endpoint gives the warning `s3.endpoint-not-encrypted`. |
| `storageClass` | service default | For example `STANDARD_IA`, `GLACIER_IR`, `ONEZONE_IA`. Upper-case letters, digits and `_`. Classes that need a restore before reading (`GLACIER`, `DEEP_ARCHIVE`) break restore and the catalog rebuild; use a lifecycle rule for those instead. |
| `serverSideEncryption` | `none` | `none`, `sse-s3` (AES256) or `sse-kms`. Backups are already encrypted by Laganor on the client; this adds the service's own encryption at rest. |
| `kmsKeyId` | | KMS key id, ARN or alias. Required with `sse-kms` (`s3.kms-key-id-required`), refused otherwise (`s3.kms-key-id-not-allowed`). |
| `partSizeMiB` | `16` | Base part size of multipart uploads, 5 to 2000. See section 3. |
| `uploadConcurrency` | `4` | Parts uploaded in parallel per object, 1 to 16. |
| `requestTimeoutSeconds` | `600` | Timeout of one HTTP request (one part, one small object), 10 to 86400. |
| `objectLockMode` | `none` | `none`, `governance` or `compliance`. See section 5. |
| `objectLockDays` | | Retention in days, 1 to 36500. Required when `objectLockMode` is not `none` (`s3.object-lock-days-required`), refused otherwise (`s3.object-lock-days-not-allowed`). |
| `checksumMode` | `sha256` | `sha256`: S3 additional checksums. `md5`: `Content-MD5`, for services that do not support additional checksums. See section 4. |
| `versionedDelete` | `all-versions` | What delete means on a versioned bucket, see section 6. `all-versions` or `delete-marker`. |

`Validate` returns the errors followed by the warning-level diagnostics
(`s3.tls-verification-disabled`, `s3.endpoint-not-encrypted`) with severity
`Warning`; Core refuses a target only for errors. `S3StorageProvider.Warnings(target)`
still returns just the warnings.

### Secrets

| Secret | Meaning |
|---|---|
| `secret-access-key` | Secret access key for `accessKeyId`. Required with `access-key`; without it the copy fails with `storage.secret-missing` (authentication). |
| `session-token` | Optional session token for temporary credentials. |

They are stored in the vault as `storage-<target id>-secret-access-key` and
`storage-<target id>-session-token`. They never appear in settings, logs or
error messages: every message built from an SDK error is passed through a
redactor that removes the configured secret, session token and access key id,
`Authorization` and `x-amz-security-token` values, `Signature=` and
`Credential=` values, signed URLs and the signature parts of S3 error
documents, and SDK exceptions are never attached as inner exceptions.

## 2. Setup

### 2.1 AWS

1. Create a bucket in the region you want, with *Block all public access* on.
   For immutable backups, enable Object Lock when you create the bucket (it
   cannot be enabled on most existing buckets without support) and do not set a
   default retention unless you want it for everything in the bucket.
2. Add the lifecycle rule from section 7.
3. Create an IAM user (or role, for `ambient`) with the policy below, replacing
   `BUCKET` and `PREFIX`.
4. Create the target:

```json
{
  "id": "offsite",
  "name": "Offsite (S3 Frankfurt)",
  "kind": "s3",
  "settings": {
    "region": "eu-central-1",
    "bucket": "example-laganor-backups",
    "prefix": "laganor",
    "accessKeyId": "AKIA...",
    "storageClass": "STANDARD_IA",
    "objectLockMode": "governance",
    "objectLockDays": 30
  }
}
```

and store the secret access key as the target secret `secret-access-key`.

Minimum IAM policy without Object Lock:

```json
{
  "Version": "2012-10-17",
  "Statement": [
    {
      "Sid": "LaganorBucket",
      "Effect": "Allow",
      "Action": [
        "s3:ListBucket",
        "s3:ListBucketVersions",
        "s3:ListBucketMultipartUploads",
        "s3:GetBucketVersioning",
        "s3:GetBucketObjectLockConfiguration"
      ],
      "Resource": "arn:aws:s3:::BUCKET"
    },
    {
      "Sid": "LaganorObjects",
      "Effect": "Allow",
      "Action": [
        "s3:PutObject",
        "s3:GetObject",
        "s3:DeleteObject",
        "s3:DeleteObjectVersion",
        "s3:AbortMultipartUpload"
      ],
      "Resource": "arn:aws:s3:::BUCKET/PREFIX/*"
    }
  ]
}
```

With Object Lock, add the retention permissions to the object statement:

```json
{
  "Version": "2012-10-17",
  "Statement": [
    {
      "Sid": "LaganorBucket",
      "Effect": "Allow",
      "Action": [
        "s3:ListBucket",
        "s3:ListBucketVersions",
        "s3:ListBucketMultipartUploads",
        "s3:GetBucketVersioning",
        "s3:GetBucketObjectLockConfiguration"
      ],
      "Resource": "arn:aws:s3:::BUCKET"
    },
    {
      "Sid": "LaganorObjects",
      "Effect": "Allow",
      "Action": [
        "s3:PutObject",
        "s3:GetObject",
        "s3:DeleteObject",
        "s3:DeleteObjectVersion",
        "s3:AbortMultipartUpload",
        "s3:PutObjectRetention",
        "s3:GetObjectRetention",
        "s3:GetObjectLegalHold"
      ],
      "Resource": "arn:aws:s3:::BUCKET/PREFIX/*"
    }
  ]
}
```

Never grant `s3:BypassGovernanceRetention` to the Laganor identity: Laganor
never sends the bypass header, and an identity that cannot bypass is what makes
governance mode protect against a compromised Laganor host. With `sse-kms`, the
identity also needs `kms:GenerateDataKey` and `kms:Decrypt` on the key. The
`GetBucket*` permissions are only used by the probe; without them the probe
reports versioning and Object Lock as unknown, and a target with
`objectLockMode` then fails the probe because the lock cannot be confirmed.

### 2.2 MinIO

```sh
docker run -d --name minio -p 9000:9000 \
  -e MINIO_ROOT_USER=admin -e MINIO_ROOT_PASSWORD='a long random password' \
  -v /srv/minio:/data <minio image> server /data

mc alias set local http://localhost:9000 admin 'a long random password'
mc mb local/laganor-backups               # add --with-lock for Object Lock
mc admin user add local laganor 'another long random password'
mc admin policy create local laganor-backup policy.json   # the IAM policy above
mc admin policy attach local laganor-backup --user laganor
```

```json
{
  "id": "minio",
  "name": "MinIO in the server room",
  "kind": "s3",
  "settings": {
    "endpoint": "https://minio.example.internal:9000",
    "bucket": "laganor-backups",
    "prefix": "laganor",
    "accessKeyId": "laganor"
  }
}
```

`forcePathStyle` is on by default because an endpoint is set, and the region
defaults to `us-east-1`, which MinIO accepts unless it was configured with
another one. The upstream MinIO project no longer publishes container images on
Docker Hub; the integration tests use the community build
`pgsty/minio:RELEASE.2026-08-04T00-00-00Z`.

## 3. Uploads

The put stream has no length and cannot be rewound. The provider reads it into
part buffers:

- If the stream ends within the first part, the object is written with a single
  `PutObject`.
- Otherwise a multipart upload is started, every full buffer becomes a part,
  and up to `uploadConcurrency` parts are uploaded in parallel. The object
  becomes visible only when `CompleteMultipartUpload` succeeds, so readers never
  see a partial object, and an existing object under the key is replaced only
  then.
- On any failure (a part, the source stream, completion) and on cancellation,
  the remaining parts are cancelled and the upload is aborted with
  `AbortMultipartUpload`, so no object and no incomplete upload is left behind.
  If even the abort fails, the leftover clean-up or the lifecycle rule
  (section 7) removes it.

**Part size.** S3 allows at most 10,000 parts per object. When Core passes the
expected size (it always does for backups), the base part size is the larger of
`partSizeMiB` and the size divided by 9,000, rounded up to whole MiB, so a
backup of the announced size needs at most 9,000 parts of the base size; if the
stream turns out longer, parts 9,001 to 10,000 double in size every 250 parts.
Without a size hint, the part size starts at `partSizeMiB` and doubles every
1,000 parts. Parts never exceed 2000 MiB. The 10,000-part limit is therefore
never the reason a backup fails below the declared maximum.

**Maximum object size** (`MaxObjectSizeBytes`) is what the schedule without a
hint can store, capped at the S3 limit of 5 TiB: 5 TiB for `partSizeMiB` 16
and above, about 4.3 TiB for 5 MiB parts. Core refuses a larger backup before
it uploads anything (`storage.object-too-large`); a stream that grows beyond
10,000 parts is aborted with the same code.

**Memory bound.** Per object being uploaded, the provider holds at most
`part size x uploadConcurrency` bytes of part buffers, including the buffer
being filled: a buffer is taken only when one of the `uploadConcurrency` slots
is free and returned when its part has been sent. With the defaults that is
16 MiB x 4 = 64 MiB per copy. The part size is the base part size above, so a
1 TiB backup uses 117 MiB parts and holds up to 468 MiB per copy; lower
`uploadConcurrency` to trade throughput for memory. The bound is asserted by a
unit test. Core adds its own buffers on top (see section 2.1 of
[storage.md](storage.md)).

**Leftovers.** The first put of every storage instance (one per backup run)
lists the bucket's incomplete multipart uploads and aborts those under the
prefix that were started more than 24 hours ago. It needs
`s3:ListBucketMultipartUploads`; when that is denied it logs a warning and the
upload continues. A lifecycle rule (section 7) is the better guard because it
works even when no backup runs and covers uploads whose abort failed.

## 4. Integrity

With `checksumMode` `sha256` (the default):

- A single `PutObject` carries the SHA-256 of the whole object
  (`x-amz-checksum-sha256`); the service verifies it before it stores anything
  and keeps it as the object's full-object checksum.
- A multipart upload is started with checksum algorithm SHA-256; every part
  carries its own SHA-256, which the service verifies per part, and the part
  checksums are sent again on completion. S3 then stores a composite checksum
  (a checksum of the part checksums). S3 offers full-object checksums for
  multipart uploads only for CRC algorithms, not for SHA-256.

A put returns the SHA-256 in `StoredObject.Checksum` when the service reports a
full-object SHA-256 for the stored object, which is the case for single-part
objects; Core then compares it with what it sent. Because multipart objects
have no full-object SHA-256, the provider does **not** declare
`ReportsChecksum`. End-to-end integrity of every backup still comes from the
ciphertext SHA-256 in the manifest, which restore checks.

With `checksumMode` `md5`, every `PutObject` and every part carries
`Content-MD5` instead. Use it for services that reject or ignore the
additional checksum headers. The SDK's own automatic CRC checksums are turned
off (`WHEN_REQUIRED`) in both modes because several compatible services reject
the streaming trailer they need.

A checksum mismatch reported by the service (`BadDigest`,
`XAmzContentSHA256Mismatch`, ...) is a transient error and the upload is
retried.

## 5. Object Lock

When `objectLockMode` is `governance` or `compliance`, the storage declares
`ObjectLockPeriod = objectLockDays` in its capabilities. Core then computes one
retain-until date per copy (the copy's start time plus the period), passes it to
both puts of the copy (data object and manifest) in
`StoragePutOptions.RetainUntilUtc`, and records it as the catalog copy's
retain-until, so retention does not try to delete the copy before that date.
The provider sends `x-amz-object-lock-mode` and
`x-amz-object-lock-retain-until-date` (rounded up to the second) on
`PutObject` or `CreateMultipartUpload`; Object Lock headers on a put require an
integrity header, which both checksum modes provide.

`StoragePutOptions.RetainUntilUtc` is honoured on any target: it takes
precedence over the configured period, and without a configured mode it is
applied in governance mode. After every locked put the provider reads the
object's metadata; if the service stored the object without a retain-until
date (Object Lock not enabled on the bucket, a service that ignores the
headers, or no `s3:GetObjectRetention` permission), the put fails with
`s3.object-lock-not-enabled` instead of reporting a lock that does not exist.
The probe reports the same code when the bucket's Object Lock configuration is
disabled or cannot be read.

Deleting a locked object fails with `ImmutableRefused`
(`storage.object-immutable`) and the object's retain-until date, read with
`GetObjectRetention`; a legal hold gives the same refusal without a date.
Retention records the refusal and tries again after the date (see section 4 of
[storage.md](storage.md)).

A catalog rebuild reads manifests, not object retention, so rebuilt copies have
no retain-until date; the first refused deletion records it again.

## 6. Versioned buckets and delete

S3 delete without a version id never removes data from a versioned bucket: it
adds a delete marker and keeps the old version. Laganor therefore decides
explicitly:

- `versionedDelete: all-versions` (default): delete first finds out whether the
  object exists (`HeadObject`). On a versioned bucket (the object has a version
  id) it lists the versions of exactly that key and deletes each of them by
  version id, older versions first, then the current one, then delete markers.
  Nothing is left; retention frees the space. If a version is locked, delete
  stops with `ImmutableRefused`.
- `versionedDelete: delete-marker`: delete only adds a delete marker. The object
  disappears for Laganor (listings, stat, restore), but its versions stay in the
  bucket until a lifecycle rule removes noncurrent versions. Use this when the
  bucket's versioning and lifecycle rules are your second line of defence, and
  add a `NoncurrentVersionExpiration` rule, or the bucket keeps growing.

On an unversioned bucket both modes delete the object. Overwriting a key (for
example a retried manifest put) creates a new version on versioned buckets;
`all-versions` removes those too when the copy is deleted.

Object Lock buckets are always versioned. With `delete-marker`, a locked object
is "deleted" at once (the marker is allowed) while its data stays locked; with
`all-versions` the refusal is reported to retention.

## 7. Lifecycle rule

Add this rule to the bucket (AWS console, `aws s3api
put-bucket-lifecycle-configuration`, or `mc ilm import` on MinIO), with the
prefix of the target:

```json
{
  "Rules": [
    {
      "ID": "laganor-abort-incomplete-uploads",
      "Status": "Enabled",
      "Filter": { "Prefix": "laganor/" },
      "AbortIncompleteMultipartUpload": { "DaysAfterInitiation": 2 }
    }
  ]
}
```

With `versionedDelete: delete-marker`, also remove noncurrent versions and
leftover delete markers:

```json
{
  "Rules": [
    {
      "ID": "laganor-abort-incomplete-uploads",
      "Status": "Enabled",
      "Filter": { "Prefix": "laganor/" },
      "AbortIncompleteMultipartUpload": { "DaysAfterInitiation": 2 }
    },
    {
      "ID": "laganor-expire-deleted-versions",
      "Status": "Enabled",
      "Filter": { "Prefix": "laganor/" },
      "NoncurrentVersionExpiration": { "NoncurrentDays": 30 },
      "Expiration": { "ExpiredObjectDeleteMarker": true }
    }
  ]
}
```

Do not add `Expiration` rules for current versions: retention is Laganor's job,
and a lifecycle rule that deletes current backups makes the catalog report them
missing.

## 8. Probe

`ProbeAsync`:

1. Lists one object under the prefix: reachability, credentials and bucket
   existence. A missing bucket gives `s3.bucket-not-found` with
   `Reachable = true`.
2. Reads the bucket's versioning status and Object Lock configuration
   (including a default retention rule); permissions that are missing make them
   `unknown`, not a failure. A target with `objectLockMode` fails with
   `s3.object-lock-not-enabled` unless the bucket reports Object Lock enabled.
3. Writes a 4 KiB object under `<prefix>.laganor-probe/`, reads it back,
   compares it and deletes every version of it, so nothing is left behind. When
   the bucket has a default retention rule, the probe object is written with a
   two-second governance retention instead and deleted once that has passed.
4. Compares the `Date` header of the service's responses with the local clock.
   A difference of more than 15 minutes fails the probe with `s3.clock-skew`
   (retain-until dates are computed from the local clock).

`Detail` describes what was found, for example
`bucket exists; versioning Enabled; object lock enabled (default retention
GOVERNANCE 1 days); clock skew +00:00:00`.

## 9. Errors

| Service answer | Kind | Code |
|---|---|---|
| `SlowDown`, `Throttling`, HTTP 429 | Transient | `s3.throttled` |
| HTTP 5xx, `InternalError`, `ServiceUnavailable`, `RequestTimeout`, `RequestTimeTooSkewed`, timeouts, connection resets, DNS failures | Transient | `storage.unavailable` |
| `BadDigest`, `XAmzContentSHA256Mismatch`, `IncompleteBody` | Transient | `storage.integrity-mismatch` |
| `SignatureDoesNotMatch`, `InvalidAccessKeyId`, `ExpiredToken`, `InvalidToken` | Authentication | `storage.authentication-failed` |
| `AccessDenied`, other HTTP 403 | Authentication | `storage.access-denied` |
| no ambient credentials found | Authentication | `s3.credentials-unavailable` |
| `NoSuchBucket` | Permanent | `s3.bucket-not-found` |
| `NoSuchKey`, HTTP 404 | NotFound | `storage.not-found` |
| `ObjectLocked`, access denied because of a lock or retention | ImmutableRefused | `storage.object-immutable` |
| `EntityTooLarge`, more than 10,000 parts | Permanent | `storage.object-too-large` |
| `InvalidRequest`, `InvalidArgument`, `NotImplemented`, `InvalidStorageClass` | Permanent | `s3.invalid-request` |
| anything else | Permanent | `s3.request-failed` |

The SDK itself retries throttling and 5xx answers up to three times per request
before the error reaches Core, which then retries the whole put according to
the target's `retry` settings.

`StatAsync` on a missing bucket returns "not found" rather than an error,
because `HeadObject` answers 404 without a body in both cases; puts, reads,
lists and the probe report the missing bucket.

## 10. Differences between S3 implementations

Verified by the integration tests:

- **MinIO**: passes the contract suite with SHA-256 and MD5 checksums, on a
  versioned bucket and with a prefix. `ListMultipartUploads` with a prefix only
  returns uploads whose key equals the prefix, so Laganor lists all incomplete
  uploads of the bucket and filters by prefix itself. MinIO also removes
  incomplete uploads older than 24 hours on its own by default. Object Lock
  (governance and compliance) and default retention work as on AWS; when a
  delete of a locked version is refused, the provider reads the version's
  retention and reports `ImmutableRefused` with that date.

- **Garage** (`dxflrs/garage:v2.5.0`): passes the contract suite with SHA-256
  and MD5 checksums, path style, region `garage`. It reports a full-object
  SHA-256 for single-part objects like MinIO. Versioning is reported as off and
  the Object Lock configuration cannot be read (Garage implements neither), so
  a target with `objectLockMode` fails the probe and every put with
  `s3.object-lock-not-enabled`.

Known from the services' documentation, not covered by tests:

- **AWS S3**: listing is strongly consistent; Object Lock must be enabled on the
  bucket; virtual-hosted style is the default.
- **Cloudflare R2**: region `auto`; no S3 Object Lock API (use R2 bucket locks),
  no versioning, so leave `objectLockMode` at `none`.
- **Backblaze B2**: Object Lock must be enabled on the bucket when it is
  created; use the region from the endpoint (`us-west-004`, ...).
- **Wasabi**, **Ceph RGW** and older releases of other services may not support
  the additional checksum headers; if puts fail with `s3.invalid-request` or
  `storage.integrity-mismatch`, set `checksumMode` to `md5`.
- Services without strongly consistent listing would break the consistency
  sweep's assumptions; all services listed here document read-after-write
  consistency for listings.

## 11. Capabilities

| Capability | Value |
|---|---|
| `AtomicPublish` | yes (single put or completed multipart upload) |
| `SupportsImmutability` | yes |
| `MaxObjectSizeBytes` | see section 3 |
| `StronglyConsistentListing` | yes |
| `SupportsRangedReads` | yes (`Range: bytes=<offset>-`; an offset at or past the end yields an empty stream) |
| `ReportsChecksum` | no (single-part puts still return the service's full-object SHA-256) |
| `ObjectLockPeriod` | `objectLockDays` when `objectLockMode` is set |
