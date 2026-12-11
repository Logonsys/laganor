# Identity and access

Laganor has local user accounts, three fixed roles, cookie sessions for the
browser UI and API tokens for automation. Every authentication and
administration event is written to the audit log
([configuration.md](configuration.md#audit-log)).

## Roles and policies

| Role | May |
|---|---|
| `administrator` | everything, including users, tokens of others, settings, keys and secrets |
| `operator` | run backups and restores into new databases (replacing an existing database needs an administrator), acknowledge alarms, read everything except secrets and users |
| `viewer` | read only |

Endpoints do not check roles directly; they name an authorization policy:

| Policy | Satisfied by |
|---|---|
| `laganor.read` | any signed-in user or valid token (viewer and above) |
| `laganor.operate` | operator and administrator |
| `laganor.administer` | administrator |
| `laganor.session` | a browser session; API tokens are refused |

Every endpoint under `/api/v1` requires an authenticated caller unless it is
explicitly anonymous, so a new endpoint is protected even if its author forgets
to pick a policy. The role is read from the database on every request; a role
change, a disabled account or a deleted user takes effect immediately.

**The last enabled administrator can never be deleted, disabled or given
another role** (`identity.last-administrator`, HTTP 409). The check runs inside
the same database transaction as the change, so two administrators demoting
each other at the same time leave one administrator.

## Endpoints

All responses are JSON. Errors use `application/problem+json` with a stable,
machine-readable `code` and a `title` in the language of `Accept-Language`
(English or Turkish); validation errors list `errors[]` with `field`, `code` and
a localized `message`.

| Method and path | Policy | Notes |
|---|---|---|
| `GET /healthz` | anonymous | `{"status":"ok"}` only |
| `GET /api/v1/setup` | anonymous | setup state, see [First-run setup](#first-run-setup) |
| `POST /api/v1/setup` | anonymous, rate-limited | creates the first administrator with the setup token |
| `POST /api/v1/setup/token-check` | anonymous, rate-limited | checks the setup token without using it up |
| `POST /api/v1/setup/password-check` | anonymous with the setup token, rate-limited | evaluates a candidate password |
| `GET /api/v1/setup/progress` | administer | step states of the setup wizard |
| `PUT /api/v1/setup/escrow-skip`, `PUT /api/v1/setup/authenticator` | administer, session | wizard choices; `If-Match` |
| `POST /api/v1/setup/finish` | administer, session | stores the setup-finished marker; `If-Match` |
| `POST /api/v1/auth/sign-in` | anonymous, rate-limited | starts a session, returns the user and the CSRF token; 202 with a challenge when a second step is needed |
| `POST /api/v1/auth/sign-in/second-factor` | anonymous, rate-limited | completes a sign-in with a code or a recovery code |
| `PUT /api/v1/auth/me/language` | read | the signed-in user's console language (`en`, `tr` or `null`) |
| `GET /api/v1/auth/second-factor` | session | whether the authenticator app is on, recovery codes left |
| `POST /api/v1/auth/second-factor/enrolment`, `/enrolment/confirm`, `/disable` | session, rate-limited | see [Second sign-in step](#second-sign-in-step) |
| `POST /api/v1/users/{id}/second-factor/reset` | administer | removes another user's second step; `If-Match` |
| `POST /api/v1/auth/sign-out` | session | ends the current session; for a single sign-on user answers `providerSignOutUrl` when the provider offers sign-out |
| `GET /api/v1/auth/sign-in-options` | anonymous | `passwordSignIn` (`everyone`, `administrators`, `nobody`) and, when single sign-on is on, `sso.displayName` for the sign-in button |
| `GET /api/v1/auth/sso/start?returnTo=` | anonymous, rate-limited | browser redirect to the identity provider, see [Single sign-on](#single-sign-on) |
| `GET /api/v1/auth/sso/callback` | anonymous, rate-limited | browser redirect back from the identity provider; sets the session and returns to `returnTo`, or to `/sign-in?sso-error=<code>` |
| `GET`, `PUT /api/v1/settings/sso` | administer | the single sign-on settings; `PUT` with `If-Match`, the client secret as `secrets.client-secret` or `secretReferences.client-secret` |
| `POST /api/v1/settings/sso/test` | administer | reads the provider's discovery document and keys with the given (unsaved) settings |
| `GET /api/v1/auth/me` | read | current user, effective role, method, CSRF token for sessions |
| `POST /api/v1/auth/change-password` | session, rate-limited | needs the current password; signs out everywhere and issues a new session |
| `POST /api/v1/users/password-check` | administer, rate-limited | evaluates a candidate password for a new or reset account against the current rules |
| `POST /api/v1/users/{id}/reset-password` | administer | sets a new password and ends the user's sessions; `passwordChangeRequired` makes it a temporary password; 409 `identity.console-sign-in-disabled` for an account that cannot sign in to the console; `If-Match` |
| `DELETE /api/v1/users/{id}/sessions` | administer | ends every session of that user and says how many |
| `GET /api/v1/administration/roles` | administer | what each role can do, computed from the policies of the mapped endpoints |
| `GET /api/v1/administration/sessions`, `/administration/tokens` | administer | every active session and every API token, with owner, role, times, source address and a short browser description |
| `POST /api/v1/administration/sign-in-rules/impact` | administer | what a proposed set of sign-in rules would change, without saving it |
| `GET /api/v1/users` | administer | paged |
| `POST /api/v1/users` | administer | |
| `GET`, `PATCH`, `DELETE /api/v1/users/{id}` | administer | `PATCH` changes the display name |
| `POST /api/v1/users/{id}/enable`, `/disable` | administer | disabling ends the user's sessions |
| `PUT /api/v1/users/{id}/role` | administer | |
| `POST /api/v1/users/{id}/reset-password` | administer | ends the user's sessions and clears the lockout |
| `POST /api/v1/users/{id}/unlock` | administer | clears the lockout |
| `GET /api/v1/users/{id}/sessions`, `/tokens` | administer | |
| `GET /api/v1/sessions` | read | own sessions; `current` marks this one |
| `DELETE /api/v1/sessions/{id}` | read | own sessions; administrators any |
| `GET /api/v1/tokens` | read | own tokens |
| `POST /api/v1/tokens` | session, rate-limited | returns the token once |
| `DELETE /api/v1/tokens/{id}` | read | own tokens; administrators any |
| `GET /api/v1/system/info` | read | see [configuration.md](configuration.md#system-information) |
| `GET /api/v1/openapi.json` | administer | OpenAPI document |

The resource endpoints (sources, storage targets, settings, runs and
operations, catalog, restore, keys, audit, configuration, overview) and the
conventions they share are listed in [api.md](api.md).

Resources that do not exist, and sessions or tokens of other users for
non-administrators, answer 404.

### Conventions for further endpoints

[api.md](api.md) is the full description; in short:

- **Errors**: throw `ApiException(status, code, fieldErrors)`; persistence
  errors are mapped centrally (`persistence.not-found` 404,
  `persistence.concurrency-conflict` 412, `persistence.validation-failed` 400,
  `persistence.database-busy` 503). Every new code needs an entry in
  `src/Laganor.Server/Resources/ApiText.resx` and `ApiText.tr.resx`;
  `EveryApiCodeHasAnEnglishAndATurkishText` enforces it for the codes listed in
  `ApiCodes`.
- **Paging**: `?offset=&limit=` (default 0 and 50, at most 500), response
  `{ "items": [], "offset", "limit", "total" }`; out-of-range values give
  `api.paging-invalid`.
- **Optimistic concurrency**: single-resource responses carry
  `ETag: "<version>"`, the repository `Version`. Every change to an existing
  resource requires `If-Match` with that value: missing gives 428
  `api.precondition-required`, stale gives 412 `api.precondition-failed`.
- **Request bodies** are JSON (`application/json`, otherwise 415); unknown
  properties are rejected (`api.request-body-invalid`); enums are kebab-case
  strings.

## Passwords

Passwords are hashed with PBKDF2-HMAC-SHA512, 210,000 iterations, a 16-byte
random salt and a 32-byte output, in a self-describing format:

```
pbkdf2-sha512$1$<iterations>$<salt base64>$<hash base64>
```

The first field names the algorithm, the second the format version. A stored
hash with fewer iterations than the current setting still verifies, and is
replaced by a hash with the current cost on the next successful sign-in, so the
cost can be raised in a later release without forcing password changes.
Comparison is constant-time. When the user name is unknown or the account is
locked, Laganor still runs a full key derivation against a dummy hash, so the
response time does not reveal which user names exist.

Policy: 12 to 256 characters (Unicode code points after NFKC normalization),
not equal to the user name (case-insensitive), no control characters, and not
in the list of known leaked passwords (below). There are no composition rules
and no expiry. User names are 1 to 64 letters, digits or `. _ - @`, compared
case-insensitively after NFKC normalization.

### Leaked passwords

The policy refuses passwords that appear in a bundled list of commonly leaked
passwords with `identity.password-compromised` (field error on the password
field). It applies wherever a password is set: setup, creating a user, changing
your own password, an administrator's reset and `laganor local reset-password`. The
check is offline: nothing about a password leaves the process.

- **Data**: `src/Laganor.Core/Identity/leaked-passwords.bin`, embedded in
  `Laganor.Core`. It holds the first 4 bytes of SHA-256 of every entry, sorted,
  after the same NFKC normalization the policy uses and lower-casing:
  `"LGLP"`, format version 1 (one byte), the count (uint32, big-endian) and the
  prefixes (uint32, big-endian). A candidate is normalized, lower-cased and
  looked up with a binary search, so `PASSWORD1234` matches `password1234`.
- **False positives**: with about 142,000 distinct prefixes in a 32-bit space a
  strong, unrelated password is refused with a probability of about
  3.3 x 10^-5; the user then picks another one. There are no false negatives
  for listed entries.
- **Source**: the 100,000 most common entries of the xato.net 10 million
  password dump plus every entry of its top 1,000,000 that is at least 12
  characters long (the policy minimum), taken from SecLists
  (`Passwords/Common-Credentials/xato-net-10-million-passwords-100000.txt` and
  `...-1000000.txt`, MIT License, see `NOTICE`). Entries that are not printable
  ASCII are skipped so that lower-casing is the same in the generator and in
  .NET.
- **Regenerating**: download the two files to a directory outside the
  repository and run
  `node tools/leaked-passwords/generate.mjs <top-100000.txt> <top-1000000.txt> src/Laganor.Core/Identity/leaked-passwords.bin`.
  The raw lists are not committed; `.gitattributes` marks `*.bin` as binary.

The setup page shows whether a candidate is listed before the form is
submitted. It uses `POST /api/v1/setup/password-check`, which requires the
valid setup token in the same request (a wrong token answers 403 and is audited
like a wrong setup attempt), is rate-limited to 60 requests per minute per
address and returns the length, the minimum, the policy code and whether the
password is listed. The password is never logged or audited. There is no
anonymous password check without the setup token, so the endpoint cannot be
used as an oracle by anyone who cannot already create the administrator.

## First-run setup

While no enabled administrator exists, the server is in **setup state**: every
request except `GET /healthz`, `GET`/`POST /api/v1/setup` and the static files
of the web console (which shows a setup page, see [web-ui.md](web-ui.md))
answers 503 `server.setup-required`. At start-up Laganor creates a one-time setup token
(`lgs_` followed by 256 random bits), stores it in `private/setup-token` (inside
the hardened private directory, see [data-directory.md](data-directory.md)) and,
when it runs in a console or container, prints it to standard output. As a
Windows service or under systemd it is not printed; the log only names the file.
The token is never written to the log files.

`GET /api/v1/setup` answers `setupRequired`, `setupFinished`, the version and
host name, and `tokenCommand` (`laganor local setup-token`). While setup is required
it also names the token file: as an absolute path only to clients that connect
over a loopback address (`tokenFileAbsolute: true`), otherwise relative to the
data directory (`private/setup-token`), so the data directory is not disclosed
to anonymous remote clients.

`POST /api/v1/setup/token-check` with `token` answers 204 when the token is
right, without using it up, and 403 `setup.token-invalid` otherwise (audited as
`setup.rejected` with `via: token-check`). It shares the rate limit of the
other authentication endpoints.

`POST /api/v1/setup` with `token`, `userName`, `password`, an optional
`displayName` and an optional `authenticatorRequested` creates the first
administrator, deletes the token file and writes `setup.completed` to the audit
log. A wrong token answers 403 `setup.token-invalid` and is audited as
`setup.rejected`. The server reads the token file on every attempt, so a token
regenerated with the command-line tool replaces the old one immediately. The
web console then signs in with the same credentials it still holds in memory
(an ordinary `POST /api/v1/auth/sign-in`), so the administrator is not asked
twice and no new way to obtain a session exists.

Creating the administrator ends the setup state. The rest of the first-time
setup (language and time, encryption key, escrow copy, console address) uses
the ordinary API as that administrator. Its state is derived from the server
(`GET /api/v1/setup/progress`): whether the schedule settings were saved,
whether an active key exists and its escrow copy is confirmed or the escrow
step was skipped (`PUT /api/v1/setup/escrow-skip`), and whether the network
configuration was saved from the console. Each step is `done`, `open` (the
first step that is not done) or `not-started`. `POST /api/v1/setup/finish`
stores the marker *setup finished* with the actor and time in the table
`setup_state` and writes `setup.finished`; it answers 409 `setup.steps-open`
while a required step (1 to 6) is open, and 409 `setup.already-finished` the
second time. A skipped escrow copy counts as decided; the overview keeps its
`overview.escrow-unconfirmed` warning. Until the marker exists the console shows
the setup wizard to administrators and a short notice to other users;
`GET /api/v1/setup` reports it as `setupFinished`.

```sh
laganor local setup-token                # show (or create) the token
laganor local setup-token --regenerate   # replace it
```

The command reads the data directory directly and must run on the server as
the service account or an administrator (on Linux: `sudo -u laganor laganor
setup-token`). It fails with exit code 13 once an administrator exists.

## Second sign-in step

A user can add an authenticator app (TOTP, RFC 6238) as a second sign-in step.

- **Algorithm**: HMAC-SHA1, 30-second steps, 6 digits, computed with the .NET
  base class library only. A code is accepted for the current step and the
  previous and next one (clock drift of up to 30 seconds); a step that was
  already accepted is never accepted again (the last accepted step is stored
  on the user, `users.second_factor_last_step`).
- **Secret**: 160 random bits generated by the server. It lives only in the
  secret vault, as `totp-<user id>` (and `totp-pending-<user id>` between the
  start and the confirmation of an enrolment), never in the database. Buffers
  are zeroed after use. The secret is returned once, as Base32, by
  `POST /api/v1/auth/second-factor/enrolment` together with the issuer, account
  name, digits, period and algorithm, so the console can build the
  `otpauth` URI and its QR code itself; it is never returned or logged again.
- **Enrolment**: `POST .../enrolment/confirm` with a valid `code` activates the
  second step and returns ten recovery codes once (`xxxx-xxxx-xxxx-xxxx`, 80
  random bits each). They are stored as SHA-256 hashes in `recovery_codes`,
  like API tokens, and each works once. A wrong code answers 400
  `identity.second-factor-code-invalid`.
- **Turning it off**: `POST .../disable` needs the current password and a code
  or a recovery code. A wrong password counts as a failed sign-in, like in
  `change-password`. Administrators can remove another user's second step with
  `POST /api/v1/users/{id}/second-factor/reset`; on the server,
  `laganor local reset-second-factor --user <name>` does the same without the web
  interface (same access model as `reset-password`, audited as
  `local:<operating system user>`).
- **Sign-in**: when the user has an active second step, a correct password
  answers 202 with `challenge` and `expiresUtc` instead of a session. The
  challenge is a single-purpose random token held in memory only, bound to the
  user and the client address, valid for 5 minutes and for at most 5 wrong
  codes. `POST /api/v1/auth/sign-in/second-factor` with the `challenge` and
  either `code` or `recoveryCode` creates the session. Every wrong code counts
  as a failed sign-in for the account lockout and the address rate limit, and
  every failure answers the same 401 `auth.invalid-credentials` as a wrong
  password. A correct password alone resets nothing.
- **Unaffected**: API tokens; password changes and resets keep the second step
  (only an administrator's reset or the command-line tool removes it).

## Console language

Every user can store a console language (`en` or `tr`; `null` follows the
browser) with `PUT /api/v1/auth/me/language`. `GET /api/v1/auth/me` returns it
as `user.language`, and the console applies it at sign-in. Before sign-in the
console uses the choice stored in the browser.

## Sessions

Signing in creates a server-side session row and sets the cookie
`__Host-laganor-session` with `HttpOnly`, `Secure`, `SameSite=Strict`,
`Path=/` and no `Domain` or expiry. The cookie value is 256 random bits; the
database stores only its SHA-256 hash, so a database copy cannot be used to
impersonate a session. Each sign-in creates a new session and deletes the one
the browser presented, if any (rotation).

| Setting (`security` section in the database) | Default |
|---|---|
| `sessionIdleTimeoutMinutes` | 30 |
| `sessionAbsoluteTimeoutMinutes` | 720 (12 hours) |

A session ends after the idle timeout without requests, after the absolute
timeout regardless of activity, on sign-out, when revoked, when the user is
disabled or deleted, and for all of a user's sessions when the password is
changed or reset. Changing your own password issues a fresh session for the
current browser. Sessions are listed with address, user agent, creation and
last use, and can be revoked individually.

### CSRF protection

Unsafe requests (`POST`, `PUT`, `PATCH`, `DELETE`) authenticated with the
session cookie must carry the header `X-CSRF-Token`. Its value is
`base64url(HMAC-SHA256(key = session token, "Laganor CSRF v1"))`: it is bound
to the session, needs no storage, and is returned by sign-in and
`GET /api/v1/auth/me`. A missing or wrong value answers 403
`auth.csrf-token-invalid`.

Why a header token: a cross-site page can make the browser send the cookie, but
it cannot read the token and cannot add a custom header without a CORS
preflight, which Laganor never grants. `SameSite=Strict` already stops most
cross-site requests; the token also covers same-site attackers (other
applications on sibling subdomains) and browsers that do not enforce
SameSite. Requests with `Sec-Fetch-Site: cross-site` are refused outright
(`auth.cross-site-request`), and request bodies must be JSON, which an HTML
form cannot send; together these also stop login CSRF on the anonymous
sign-in and setup endpoints. Requests authenticated with a bearer token are not
subject to CSRF checks, because a browser never attaches that header on its
own.

## API tokens

`POST /api/v1/tokens` with a `name`, an optional `role` and an optional
`expiresUtc` creates a token for the signed-in user. Its value, `lgn_` followed
by 256 random bits, is returned once in `token`; the database stores only the
SHA-256 hash and the first 12 characters (`lgn_` plus 8) as a non-secret
display prefix. Tokens are sent as `Authorization: Bearer lgn_...`.

- The role can be the user's role or narrower; the effective role is always
  the narrower of the token's role and the user's current role, so demoting a
  user also limits their tokens.
- A token stops working when it expires, is revoked, or its user is disabled
  or deleted. Revoked tokens stay listed with `revokedUtc`.
- The time and source address of the last use are recorded (at most once a
  minute per token and address).
- Tokens can only be created from a browser session, not with another token,
  so a leaked token cannot mint long-lived successors. At most 100 active
  tokens per user.
- A password change does not revoke tokens; review them in the token list.

## Sign-in rules

The sign-in rules are the stored settings section `security`, changed with
`PUT /api/v1/settings/security` (administer, `If-Match`, audited with the
changed fields) and shown on the *Sign-in rules* tab of *Users and roles*.
Before saving, the console asks `POST /administration/sign-in-rules/impact`
and shows what the change does: how many sessions end, how many users have no
authenticator app yet, how many tokens stop working or get a shorter life.

| Rule | Setting | Enforced |
|---|---|---|
| Second step required | `requireSecondFactor` | a user without an authenticator app gets a restricted session (below) until one is enrolled |
| Lockout | `lockoutThreshold`, `lockoutBaseSeconds`, `lockoutMaxSeconds` | see [Brute-force protection](#brute-force-protection) |
| Idle sign-out | `sessionIdleTimeoutMinutes` | on every request of a session |
| Longest session | `sessionAbsoluteTimeoutMinutes` | on every request of a session |
| Shortest password | `minimumPasswordLength` | by `PasswordPolicy` for new, changed and reset passwords, in the API and in `laganor local reset-password`; never below the built-in minimum; existing passwords are not rejected |
| Longest token life | `apiTokenMaxLifetimeDays` (absent: no limit) | a new token needs an expiry within the limit (`identity.token-expiry-required`, `identity.token-lifetime-too-long`); an older token stops working once it is older than the limit |

### Restricted sessions

A session can carry one restriction, reported as `restriction` by
`GET /auth/me`: `password-change` after an administrator set a temporary
password, or `second-factor-enrolment` while the second step is required and
the user has none. A restricted session can read `/auth/me`, set its language,
change its password, enrol the authenticator app and sign out. Every other
endpoint answers 403 `auth.password-change-required` or
`auth.second-factor-enrolment-required`; the check is a middleware in front of
the endpoints, not a console convention. The console leads such a session to
the matching page and nowhere else. API tokens are never restricted this way.

### Accounts for scripts

A user created with `consoleSignIn: false` cannot sign in with a password and
has none to reset. An administrator creates tokens for it with `ownerId` in
`POST /api/v1/tokens`; the token's role cannot exceed the owner's
(`identity.token-owner-invalid` for an unknown or disabled owner). For
accounts that can sign in, tokens are still created only by their owner.

### The last administrator

The last enabled administrator cannot be disabled, demoted or deleted; the
server refuses it whatever the console shows.

### Browser descriptions

Sessions store a short description derived from the `User-Agent` header (for
example "Chrome on Windows") for the session list. It is display text only
and never takes part in a security decision.

## Single sign-on

Laganor can let people sign in with the organisation's identity provider
through OpenID Connect (Keycloak, Microsoft Entra ID, Okta, Google Workspace,
ADFS and others). There is one provider per installation.

### Settings

The settings are the stored section `sso` (`GET`/`PUT /api/v1/settings/sso`,
audited as `settings.updated`); the client secret lives only in the secret
vault as `sso-client-secret` and can come from an
[external secret source](external-secrets.md).

| Setting | Default | |
|---|---|---|
| `enabled` | `false` | |
| `displayName` | | the text of the sign-in button |
| `issuer` | | the provider's issuer address; https, or http only for an address on this machine |
| `clientId`, client secret | | the application registered at the provider; without a secret Laganor signs in as a public client |
| `scopes` | `openid profile email` | must include `openid` |
| `userNameClaim`, `displayNameClaim`, `groupsClaim` | `preferred_username`, `name`, `groups` | claims of the identity token |
| `roleMappings` | none | group value to role; the highest role of the person's groups counts |
| `roleSource` | `provider` | `provider`: the role is taken from the groups on every sign-in, a person without a mapped group is refused; `laganor`: the role is set at the first sign-in (from the groups, else `defaultRole`) and then managed in Laganor |
| `createUsers` | `true` | create a Laganor user at the first sign-in; off: only people already linked can sign in |
| `passwordSignIn` | `everyone` | while single sign-on is on: `everyone`, `administrators` (only administrators keep their password, as a fallback when the provider is down) or `nobody` |

Register at the provider the redirect address
`https://<laganor address>/api/v1/auth/sso/callback` and, for sign-out, the
address `https://<laganor address>/sign-in`; both are shown by
`GET /api/v1/settings/sso` (`redirectUri`, `signOutRedirectUri`). The identity
token must carry the groups claim if roles come from groups.

### Sign-in

1. `GET /api/v1/auth/sso/start` creates a pending sign-in (state, nonce and a
   PKCE S256 code verifier) that is held in the server's memory for at most
   10 minutes and used once, and binds it to the browser with the cookie
   `__Host-laganor-sso` (`HttpOnly`, `Secure`, `SameSite=Lax` so that it
   returns with the provider's redirect). It redirects to the provider's
   authorization endpoint (authorization code flow).
2. `GET /api/v1/auth/sso/callback` takes the pending sign-in by its state and
   only together with the binding cookie, exchanges the code at the token
   endpoint (client secret with HTTP Basic, and the code verifier) and
   validates the identity token: signature with the provider's published keys
   (RSA or ECDSA; `none` and symmetric algorithms are refused), issuer equal to
   the configured one, audience equal to the client ID, `azp` when present,
   expiry, not-before and issue time against the server clock with 2 minutes
   of tolerance, and the nonce of this sign-in. Keys are cached and read again
   once when a token is signed with an unknown key.
3. The person is found by issuer and subject only, never by user name, so a
   provider account can never take over an existing Laganor user. A new person
   becomes a user without a password (`signIn: sso`) if `createUsers` is on and
   a role applies; a user name that already belongs to a password user is
   refused (`sso.user-name-taken`). The display name follows the provider, and
   with `roleSource: provider` so does the role (`user.role-changed` with the
   actor `sso`); the last administrator is never demoted this way
   (`sso.role-change-refused`). A disabled Laganor user cannot sign in.
4. A session is created as for a password sign-in and the browser returns to
   `returnTo` (a path of the console; anything else becomes `/`). Every
   failure returns to `/sign-in?sso-error=<code>` and is audited without the
   person's name.

The discovery document must name the configured issuer and https endpoints
(http only for a provider on this machine). The second sign-in step of
Laganor and password rules do not apply to single sign-on users: the provider
decides how they authenticate (multi-factor included). Such users have no
password: changing, resetting or setting one, and the authenticator app, answer
409 `identity.user-signs-in-with-sso`. API tokens work for them as for
everyone.

### Sign-out and recovery

Signing out ends the Laganor session; when the provider publishes an
`end_session_endpoint`, the answer carries `providerSignOutUrl` (with
`client_id` and `post_logout_redirect_uri`) and the console continues there.
If the provider is unreachable and `passwordSignIn` is `administrators`,
administrators sign in with their password. With `nobody`, or to stop single
sign-on from the server itself, `laganor local sso disable` switches it off
(restart the service afterwards).

## Brute-force protection

**Per account**: failed sign-ins increment a counter. Every
`lockoutThreshold` failures (default 5) lock the account for
`lockoutBaseSeconds x 2^n` (default 60 s, doubling: 60 s, 2 min, 4 min, ...),
capped at `lockoutMaxSeconds` (default 15 minutes). While locked, sign-ins fail
with the same `auth.invalid-credentials` answer as a wrong password, so the lock
does not reveal that the account exists. A successful sign-in, a password reset
and an administrator's unlock clear the counter. Wrong current passwords in
`change-password` count as failures.

**Per address**: sign-in, the second sign-in step, setup, the setup token
check, change-password, token creation and the second-step enrolment share a
fixed-window rate limit of 10 requests per minute per client address (the
forwarded address behind a trusted proxy, see
[network-and-tls.md](network-and-tls.md)); excess requests answer 429
`api.rate-limited` with `Retry-After`.

**Trade-off for the last administrator.** An attacker who knows an
administrator's user name can keep that account locked by failing sign-ins
from many addresses. Laganor accepts this denial of service instead of exempting
administrators, because an exemption would let the same attacker guess
passwords without a limit. Lockouts are always temporary (15 minutes at most),
and an operator with access to the server can recover at any time without the
web interface:

```sh
laganor local reset-password --user admin
```

The command asks for the new password twice without echo (it is never accepted
on the command line), sets it, clears the lockout, signs the user out
everywhere and writes `user.password-reset` with the actor
`local:<operating system user>` to the audit log. Like `setup-token` it needs
access to the private directory.

## Audit records

| Action | When | Outcome |
|---|---|---|
| `setup.completed`, `setup.rejected`, `setup.token-regenerated` | setup | success / failure |
| `auth.sign-in` | every sign-in | success (`method`: `password` or `sso`); failure (`reason`: `unknown-user`, `wrong-password`, `wrong-current-password`, or an `sso.*` code with `method: sso`); denied (`locked-out`, `disabled`, `signs-in-with-sso`, `password-sign-in-disabled`) |
| `sso.tested` | the single sign-on test was run | success / failure with the code |
| `auth.lockout` | an account is locked | success, with failed attempts and end of lock |
| `auth.sign-out`, `auth.password-changed` | | success / failure |
| `user.created`, `user.updated`, `user.deleted`, `user.enabled`, `user.disabled`, `user.role-changed`, `user.password-reset`, `user.unlocked` | administration | success, or failure with the error code |
| `session.revoked` | | success |
| `token.created`, `token.revoked` | | success, with the display prefix |
| `server.network-exposed` | start-up with a non-loopback listen address | success |
| `server.network-changed` | the network configuration was saved from the console | success with the old and new listen addresses, TLS mode, certificate paths and trusted proxies; failure (`listen-failed`, reverted) |
| `server.network-reset` | `laganor local network reset` | success |
| `setup.escrow-skipped`, `setup.finished` | setup wizard | success; `setup.finished` failure with `setup.steps-open` |
| `auth.second-factor-enrolled` | enrolment confirmed or refused | success / failure |
| `auth.second-factor-disabled` | own second step turned off | success / failure |
| `auth.second-factor-reset` | an administrator or `laganor local reset-second-factor` removed it | success |
| `auth.second-factor-failed` | a wrong code or recovery code, an unknown challenge | failure / denied |
| `auth.recovery-code-used` | a recovery code completed a sign-in | success |
| `user.language-changed` | | success |
| `user.sessions-ended` | an administrator ended every session of a user | success, with the number ended |
| `key.created`, `key.rotated`, `key.imported`, `key.escrow-exported`, `key.escrow-confirmed`, `key.deleted` | key administration; a scheduled rotation is recorded with the actor `system` | success, or failure with the error code; denied, with the caller's role, when a signed-in user without the right tried it |

Every record has the actor (user id and name, `anonymous`, `system` or
`local:<user>`) and the client address. Records never contain passwords,
tokens, the setup token, authenticator secrets, codes or recovery codes, escrow
passphrases or attempted user names of unknown accounts.
