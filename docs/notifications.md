# Notifications

Laganor tells people and systems how a backup or a restore ended. A result is
turned into an **event**, every **channel** that carries the event gets one
message, and every message is recorded in the **delivery log**.

Notifications are sent only to the channels an administrator has set up.
Laganor adds no receiver of its own.

## Events

| Event | When | Severity |
|---|---|---|
| `backup.succeeded` | every backup of a run was taken and stored | information |
| `backup.completed-with-errors` | some backups of a run failed or were stored only on some targets, or every backup was stored but applying the retention rules failed | warning |
| `backup.failed` | nothing was stored, or the run stopped before a backup was taken (no connection, no usable storage target, unknown engine, nothing selected) | critical |
| `backup.missed` | a scheduled start of a job did not run: the scheduler saw it more than 5 minutes late and the job does not run missed starts, or the previous run of the job was still running ([jobs-and-chains.md](jobs-and-chains.md#5-alerts)) | warning |
| `backup.overdue` | a job has had no successful backup for longer than its `alertAfterMinutes`; sent once, and again only after a backup succeeded and the threshold passed anew | critical |
| `restore.succeeded` | a restore started from the console finished | information |
| `restore.completed-with-errors` | a restore finished but something after it did not (for example the staging files could not be removed) | warning |
| `restore.failed` | a restore failed, including each database of a restore drill that failed, timed out or was skipped | critical |
| `test` | *Send a test* was pressed for a channel | information |

A cancelled backup or restore sends nothing, and neither does a run that was
refused because the source was already being backed up. A restore started with
`notify: false` sends nothing either. A new channel is subscribed to the
failed, completed-with-errors, missed and overdue events; the succeeded events
are opt-in.

`BackupRunEvents.From` (Core) maps a run report to its event;
`NotificationEventKinds` holds the list.

## Channels

A channel has an id, a name, a kind, its settings, the list of events it
carries, an optional list of sources (absent: every source, including ones
added later), the language of its messages (`en` or `tr`) and a switch. A
channel that is switched off receives nothing but can still be tested.

Channels are rows of `notification_channels`. The row holds settings that are
not secret; addresses, tokens and passwords live only in the secret vault as
`notify-<channel id>-<field>` and are removed with the channel. The API never
returns them: a channel lists its secret fields with `set: true` or `false`.
A setting whose name is a secret field is refused with
`notify.secret-value-not-allowed`.

| Kind | Settings | Secrets | Notes |
|---|---|---|---|
| `email` | `server` (`own` or `system`; a channel without it uses `own`), `host`, `port` (default 587), `security` (`starttls`, `tls`, `none`), `user`, `from`, `to` (list); with `server: system` only `to` applies | `password` | with `server: system` the channel sends through the mail server set up on the Notifications page (below); sent with MailKit as a message with a plain-text and an HTML part, `Auto-Submitted: auto-generated` and `X-Laganor-Event`. The server certificate is validated. `starttls` fails when the server does not offer STARTTLS. `none` is refused together with a user name (`notify.insecure-address`), so a password never travels in clear text |
| `webhook` | `allowHttp` (default off) | `url` (required), `bearertoken`, `signingsecret` | `POST` of the JSON payload below; `http` addresses are refused unless `allowHttp` is on |
| `teams` | none | `url` (required) | an adaptive card posted to the address of a Teams workflow; `https` only |
| `slack` | none | `url` (required) | a message with blocks posted to an incoming webhook; `https` only |

### Mail server

The mail server on the Notifications page is set up once and used by every e-mail channel with
`server: system`. It is the settings section `mailServer` (`host`, `port`,
default 587, `security`, `user`, `from`; host and sender are set together, and
`none` is refused with a user name) and the vault secret `mail-server-password`.
`GET /notification-options` offers `system` as the default of `server` once the
mail server is set up, `own` before. A channel with `server: system` is refused
with `notify.mail-server-not-set` while it is not set up. `POST
/system/mail-server/test` sends one test message through it to the address in
the request; the delivery appears in the log under the channel `mail-server`.

Addresses are treated as secrets because webhook addresses of chat services
carry their own token. An address with user information (`user:password@`) or
a scheme other than `https` (or `http` where allowed) is refused. Redirects are
not followed, and a request times out after 30 seconds.

### Webhook payload

```json
{
  "version": 1,
  "event": "backup.completed-with-errors",
  "severity": "warning",
  "occurredUtc": "2026-12-04T02:15:30.000Z",
  "server": "backup-01",
  "language": "en",
  "subject": "Backup completed with errors: ERP production",
  "summary": "1 of 2 backups failed or were stored only in part.",
  "source": { "id": "erp", "name": "ERP production", "engine": "sqlserver" },
  "job": "Nightly full",
  "trigger": "scheduled",
  "startedUtc": "2026-12-04T02:03:30.000Z",
  "durationSeconds": 724,
  "sizeBytes": 5368709120,
  "units": [
    { "name": "Billing", "outcome": "succeeded", "backupKind": "full", "sizeBytes": 5368709120 },
    { "name": "Sales", "outcome": "failed", "backupKind": "full", "failureCode": "storage.access-denied" }
  ]
}
```

A unit's `outcome` is `succeeded`, `partial`, `failed` or `skipped` (not
backed up on this server, for example because an availability group prefers
another replica; `failureCode` then names the reason). Skipped units are not
counted as stored, and a backup whose units were all skipped is
`backup.succeeded` with a summary that says nothing was backed up here.

Values that do not apply are left out. A restore event carries `database`,
`restoredTo` (`database`, and `source` when it is another source),
`startedBy` and, when it failed, `failureCode`. `backup.missed` carries `job`,
`scheduledUtc` and the reason as `failureCode` (`job.start-too-late` or
`job.previous-run-running`); `backup.overdue` carries `job`,
`thresholdSeconds`, `failureCode` `job.no-recent-success` and `lastSuccessUtc`
when the job ever succeeded. `subject` and `summary` are in
the language of the channel; every other value is machine-readable and does
not depend on the language. New properties may be added within version 1.

Headers: `Content-Type: application/json`, `User-Agent: Laganor/<version>`,
`X-Laganor-Event` (the event), `X-Laganor-Timestamp` (Unix seconds) and, with a
bearer token, `Authorization: Bearer <token>`. With a signing secret the
request also carries

```
X-Laganor-Signature: sha256=<hex of HMAC-SHA256(secret, timestamp + "." + body)>
```

where `timestamp` is the value of `X-Laganor-Timestamp` and `body` the exact
bytes of the request body. A receiver compares the signature in constant time
and refuses a timestamp that is too old.

## Delivery

`NotificationDispatcher` sends each message in the background, so a slow
receiver never holds up a backup. A failure that may pass (no connection, a
timeout, an answer 408, 429 or 5xx, an SMTP 4xx answer) is tried again after
30 seconds and after 5 minutes; a failure that will not pass (a refused
sign-in, a refused recipient, a certificate that is not trusted, an answer 4xx)
is not. The waits use `TimeProvider`. When the server stops, a waiting retry is
dropped without a record.

Every message ends as one row of `notification_deliveries`: channel, event,
source, `delivered` or `failed`, the number of attempts and, for a failure, a
code and a short detail (`HTTP 500`, `SMTP 451`, `ConnectionRefused`). The
detail never contains an address, a token or a password. The newest 200 rows
per channel are kept.

| Code | Meaning |
|---|---|
| `notify.unreachable` | no connection to the receiver |
| `notify.timed-out` | no answer in time |
| `notify.tls-failed` | no secure connection (certificate, protocol, or STARTTLS not offered) |
| `notify.authentication-failed` | the receiver refused the sign-in (SMTP sign-in, HTTP 401 or 403) |
| `notify.rejected` | the receiver refused the message |
| `notify.recipient-rejected` | the mail server refused a recipient |
| `notify.secret-missing` | a required secret of the channel is not in the vault |
| `notify.unknown-kind` | the kind of the channel is not registered |
| `notify.failed` | anything else |

Validation codes: `notify.setting-required`, `notify.setting-invalid`,
`notify.insecure-address`, `notify.secret-value-not-allowed`,
`notify.event-unknown`, `notify.language-unknown`, `notify.source-unknown`.
Every code has English and Turkish text.

## Adding a channel kind

A kind is an `INotificationProvider` (`Laganor.Core.Notifications`): its kind
id, a `NotificationProviderDescription` with the fields the console shows
(text, number, secret, switch, choice, list), `Validate`, optionally
`ValidateSecret`, and `SendAsync`, which throws `NotificationException` with a
code and whether the failure may pass. Register it as an
`INotificationProvider` singleton; `INotificationProviderRegistry` validates
channels against it. The console builds the form from the description and
needs only the texts `notify.kind.<kind>`, `notify.field.<kind>.<field>` and
`notify.hint.<kind>.<field>`.

## External heartbeat

Notifications cannot report that Laganor itself, or the whole machine, is
down. For that case Laganor can request an address at a fixed interval (a
"dead man's switch"): a monitoring service that expects the requests raises
its own alarm when they stop.

- The heartbeat is **off by default** and sends nothing until an administrator
  switches it on and stores an address. Together with the notification
  channels it is outbound traffic the administrator configures; it is not a
  request Laganor starts on its own.
- The settings section `heartbeat` holds `enabled` (default `false`),
  `intervalMinutes` (1 to 1440, default 5), `allowHttp` (default `false`) and
  `withholdOnAlarm` (default `false`). The address is a secret, because it
  usually contains the token of the check: it lives only in the vault as
  `heartbeat-url`, is never returned by the API (only its host name is) and is
  never logged or written to the audit log.
- Each beat is one `GET` to the address with `User-Agent: Laganor/<version>`,
  no body, no redirects and a 30-second limit. Any 2xx answer counts as
  accepted. A failure is not retried before the next interval; its reason
  (the `notify.*` delivery codes) is shown in the console and raises the
  overview warning `overview.heartbeat-failed`.
- With `withholdOnAlarm`, no request is sent while at least one job is past
  its alert threshold (state `withheld`), so the outside monitor raises the
  alarm even when no notification channel exists or can be reached.
- States: `disabled`, `not-configured` (on, no address), `not-sent-yet`,
  `sent`, `failed`, `withheld`. The state is kept in memory and starts as
  `not-sent-yet` after a restart.
- A change of the settings or the address sends a beat at once.

## API

See [api.md](api.md#notifications). The console page is described in
[web-ui.md](web-ui.md#notifications).
