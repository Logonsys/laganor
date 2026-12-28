# Web console

`laganord` serves a browser console at `/`. It is a single-page application in
`src/Laganor.Web`, built with Svelte 5 (runes), TypeScript in strict mode and
Vite, and embedded into the server assembly. It has no server-side logic of its
own: everything it shows comes from the REST API ([api.md](api.md)) with the
same rules as any other client.

It signs in and out (with the second sign-in step when a user has the
authenticator app), runs the first-time setup wizard, lets every user set up or
turn off the authenticator app, and shows the inventory tree, a summary page for
the server, each source, storage target and encryption key, the system
information, recent tasks, overview warnings and audit events, adds sources
and storage targets, starts and cancels backups and shows what they wrote
(see below).

## Layout of `src/Laganor.Web`

| Path | Content |
|---|---|
| `index.html` | the only HTML page; loads `public/theme-init.js`, the bundle and the stylesheet |
| `public/` | files copied as they are: `theme-init.js` (applies the stored theme and language before the first paint), `favicon.svg` |
| `api/openapi.json` | committed copy of the server's OpenAPI document |
| `generated/` | TypeScript types generated from `api/openapi.json` (not committed) |
| `src/main.ts`, `src/App.svelte` | start-up: setup check, session check, choice of page |
| `src/lib/api/` | typed API client and the type aliases of the generated schema |
| `src/lib/` | router, session, internationalization, theme, polling, inventory tree, tone rules, formatting |
| `src/components/` | shell parts: top bar, tree, pane header, boxes, dock, status bar, user menu, segmented radio group, QR code, recovery sheet, text with mono values; `setup/` holds the seven boxes of the setup wizard, `source/` the five boxes and the fix panel of *Add a source*, `sourcepage/` the tabs, the run view, the restores list and the target editor of the source page (`sourcepage/jobs/` the six boxes of the Jobs tab), `restore/` the five boxes, the key import and the status bar of the restore pane |
| `src/pages/` | sign-in (with the second step), setup wizard, setup-pending notice, start-up, server, source, add a source, storage target, encryption key, system, security, authenticator enrolment, not found |
| `src/styles/` | `app.css` (tokens and every shared component style), `fonts.css` |
| `src/i18n/` | `en.json`, `tr.json` |
| `e2e/` | Playwright smoke test |
| `scripts/` | `build.mjs` (used by the .NET build), `e2e.mjs` (starts a real `laganord` for the smoke test) |

There is no UI component library and no CSS framework. Runtime dependencies are
Svelte and the IBM Plex fonts (from `@fontsource`); everything else is a
development dependency. All dependency licences are MIT, Apache-2.0, BSD, ISC
or OFL; some build tools pull in MPL-2.0, BlueOak and Python-2.0 licensed
packages transitively, none of which end up in the bundle.

## Architecture

- **Routing.** A small router in `src/lib/router.svelte.ts` uses the history
  API. Routes: `/`, `/sources/{id}` with the tabs `/databases`, `/jobs`, `/backups`,
  `/checks`, the run view `/sources/{id}/backups/runs/{runId}` and the restore
  pane `/sources/{id}/restore` (optional `database` and `backup` query
  parameters preselect a database or a backup), `/add-source`, `/storage-targets/{id}`, `/keys/{id}`,
  `/administration/system`, `/administration/notifications`, `/account/security`,
  `/account/security/authenticator`, `/sign-in?returnTo=...`, `/setup`;
  anything else is
  a not-found page inside the shell. Clicks on same-origin links are handled
  without a page load, except links to `/api` and `/healthz`, links with a
  modifier key, a target or `download`. `returnTo` only accepts local paths.
- **API client.** `src/lib/api/client.ts` wraps `fetch` for `/api/v1`: JSON in
  and out, `credentials: same-origin`, `Accept-Language` set to the UI
  language (so problem titles and overview messages arrive localized), and
  `X-CSRF-Token` on `POST`, `PUT`, `PATCH` and `DELETE`. Problem details become
  an `ApiError` with `status`, `code`, `title`, field errors, `Retry-After` and
  the trace id. Helpers format `If-Match` from a version or ETag, read the
  version from an ETag, and build paged queries (`offset`, `limit` up to 500).
  A 401 answer sends the user to the sign-in page with `returnTo` set to the
  current page (unless the caller handles it, as the sign-in form does); a 503
  `server.setup-required` answer shows the setup page. A request that fails
  without an answer, or a 5xx answer without problem details, marks the
  connection as lost in the status bar until the next answer arrives.
- **Session.** `GET /api/v1/auth/me` decides whether a session exists. The CSRF
  token from sign-in and `auth/me` is kept in memory only, never in storage.
  The effective role decides what is requested and shown: encryption keys for
  administrators, audit events for operators and administrators, everything
  else for every role.
- **Data.** The shell loads the system information, engines, sources, storage
  targets, keys and the overview every 30 seconds, and the operations every
  10 seconds. Polling pauses while the browser tab is hidden and resumes when
  it becomes visible. The audit log is polled only while the Events tab is
  open. For running backups and restores in the Recent tasks list the console
  subscribes to `GET /api/v1/operations/{id}/events` (Server-Sent Events) to
  show progress, at most five streams at a time; the `progress` snapshot of
  the operation fills the row before the first event arrives. When a stream
  completes, the operations and the overview are loaded again. Changing the
  language reloads the operations so their reasons arrive in the new
  language.
- **Tone.** Colour marks exceptions only and always comes with text: running
  (accent blue), warning (amber), failed (red). Sources take their tone from
  the overview (`running`, `overview.last-run-failed`,
  `overview.source-never-succeeded`), storage targets from
  `overview.copies-failed` and `overview.copies-missing`, keys from
  `overview.escrow-unconfirmed`. Failed outranks running, running outranks a
  warning. Healthy objects use neutral text.

## First-time setup

`/setup` is the setup wizard of the approved design, a guided flow that shows
one step at a time. The top bar shows the version, *First-time setup* and the
host name; the status bar says that only this page is served.

- **Steps list.** The seven steps in a column on the left, under the heading
  *Set up Laganor* and its one-line description: number, label and state
  (`done`, `open` or `not started`). The shown step carries
  `aria-current="step"`. Done steps and the first open step are links; steps
  after the first open step are plain text with `aria-disabled="true"` and say
  *not started*. Below 900 px the list collapses to one line,
  *Step 2 of 7 &middot; First administrator*, above the step.
- **The shown step.** A column centred in the main area, at most 720 px wide:
  *Step N of 7* in mono, the step's name as the page heading (`h1`), one or two
  sentences on what the step is for and what to do now, then the step's box.
  Below the box, once the step is done, a `role="status"` line says what was
  done with the real values (administrator, time zone, key id, escrow state,
  console address), and a row with *Back* (not on step 1) and
  *Continue: next step*, enabled only when the shown step is done. Step 7 has
  no *Continue*; its own *Finish setup* is the primary action.
- **No automatic advancing.** When a step becomes done the page stays on it,
  the outcome line appears and focus moves to *Continue*. Moving to another
  step moves focus to its heading.
- **URL.** The shown step is in the query string (`/setup?step=3`), so the
  browser's Back and Forward move between steps. Opening or reloading the page
  always shows the first open step; a step number that is not reachable falls
  back to the first open step. The rules (`isReachable`, `resolveStep`,
  `continueTarget`, `backTarget`, `parseStepParameter`) are pure functions in
  `src/lib/setup.ts` with unit tests.
- **State.** All seven step components stay mounted; the hidden ones sit in a
  wrapper with the `hidden` attribute, so they are out of the tab order and the
  accessibility tree, and typed values (for example the escrow passphrase)
  survive moving between steps.

| Step | What it does |
|---|---|
| 1. Setup token | shows the token file (absolute path only on this machine, otherwise relative to the data directory with `laganor local setup-token`) and checks the token with `POST /setup/token-check` when it is complete or on Enter, without using it up |
| 2. First administrator | user name, name, password twice with the live policy text (length counted in the browser; the leaked-password check through `POST /setup/password-check`, which needs the accepted token), and the switch for the authenticator app. *Create administrator* calls `POST /setup` and then signs in with the same values, which are cleared right after |
| 3. Language and time | the language applies at once and is stored for the user; the time zone for schedules lists the IANA zones with their offsets, preselects the zone of this machine and marks it; the clock line shows the server time and the clock state; the time server and the switch for the check are edited in place |
| 4. Encryption key | creates the first key or imports an escrow file with its passphrase; shows the key id and where it is kept, derived from the vault key protector |
| 5. Escrow copy | passphrase twice, *Export escrow file* (download), *Print recovery sheet*, then *Choose the exported file* and its passphrase to confirm; the switch *Skip for now* |
| 6. Console address | reach, address and port with the resulting URL, trusted proxies behind a reverse proxy, the certificate choice (paths to own certificate files), and the SHA-256 fingerprint of the certificate that will be served, previewed as you type. Fields set by the service's environment or `laganor.json` are shown disabled with that reason. When the address changes the box says where the console now answers |
| 7. Finish | the summary (administrator, key, escrow state, console, data folder with free space and who can read `private`, nothing sent to Logonsys), *Finish setup* (disabled while a required step is open, with the list of open steps), *Download this configuration* |

The wizard keeps no state of its own beyond the typed values: after the
administrator exists every step is computed from the server
(`GET /setup/progress`, `GET /keys`, `GET /system/info`), so a reload or a new
browser resumes at the first open step. While setup is unfinished the console sends administrators to `/setup`
from every page and shows other users a short notice with *Sign out*. After
*Finish setup* the console opens the authenticator enrolment page when the
switch in step 2 was on, otherwise the server page.

Passwords, passphrases, the setup token, the authenticator secret and the
escrow document live only in component state, never in `localStorage`,
`sessionStorage`, URLs or logs, and are cleared when their step is done or the
page is left.

## Sign-in and other standalone pages

The sign-in page (both steps), the setup-pending notice and the start-up state
use `PublicFrame`: no top bar and no tree, the product mark with *Laganor* and,
when known, the host name in mono above one card. The card is 400 px wide (the
full width with 16 px padding on small screens), centred horizontally, with
its top at about one third of the viewport height. The status bar with the
clock and the preferences stays at the bottom.

## Layout rules for console pages and forms

- **Width.** Inside the console shell the `.content` area is at most 1480 px
  wide and stays left-aligned next to the tree. The authenticator enrolment and
  the security page use `.content.measure`, one column of at most 720 px.
- **Box grid.** *Add a source* and *Add a storage target* use `.content.boxes`:
  two equal columns (one column when the pane is narrower than 1100 px, by a
  container query on `.pane`); boxes in a row have equal height, and a box
  alone in its row (*Engine and name*, *Kind and name*, *Staging folder*,
  *Checks*) spans both columns.
- **Fields.** `.f` is a label column and a field column that share a baseline,
  with an 8 px vertical rhythm. A remark about a field (*cannot be changed
  later*, *Kept in the vault*, the resulting URL, *available after export*) is
  a `.hint` on its own line under the field, never beside it. Only short units
  that belong to the value (*MB/s*, *to* between two times) sit beside a narrow
  input, as `.unit`, and never wrap. Ports, numbers and times are 88 px wide,
  identifiers and names at most 420 px, hosts, paths and URLs use the full
  width.
- **Segmented choices** never wrap. A choice that is the only control in its
  row (`fill`) spans the field with equal-width segments. When the segments do
  not fit their labels, `Segmented` measures it and switches the row to a
  stacked layout (label above, the control full width below) instead of
  breaking it over two lines.
- **Check tables** (`CheckTable`) have fixed proportions: *Check* 22 %,
  *Result* 96 px, *Detail* and *How to fix* share the rest, and an optional
  action column of fixed width on the right holds *Acknowledge*. Long paths
  wrap inside their cell.
- **Numbers and units** are joined by one non-breaking space (`1.5 KiB`,
  `11 ms`), written as `\u00a0` in the catalogs.

## Authenticator app

`/account/security` (also in the user menu as *Security*) shows whether the
authenticator app is on and how many recovery codes are left, and turns it off
with the current password and a code or a recovery code.
`/account/security/authenticator` enrols: one box with the three steps as a
list, the QR code of the `otpauth` URI and the secret in groups of four, the
code input, then the ten recovery codes with *Download* and *Print*. The sign-in
page asks for the second step after the password: a code, or a recovery code
chosen with a segmented radio group.

**QR codes** are drawn by `src/lib/qr.ts`, a small encoder without
dependencies (byte mode, error correction levels L to H, versions 1 to 40, the
eight masks with the standard penalty rules), rendered as one SVG path with a
quiet zone. Dark modules are always black on white so that phone cameras read
them in both themes. `qr.test.ts` checks it against the capacities, the
Reed-Solomon example, the format and version information words and the
alignment positions of the standard, and reads the placed codewords back
through each mask.

**Printing** uses a print style sheet, not a new window: the recovery sheet
and the recovery codes are rendered into a `.print-sheet` element that is
hidden on screen; `@media print` hides the console and shows only that
element, then `window.print()` opens the browser dialog. The recovery sheet
holds the product and host name, the key id, the key's creation time, the
escrow document as text in rows of twelve groups of four characters with a
CRC-16/CCITT check per row, a QR code of the document when it fits a
version-25 symbol, restore instructions and blank lines for where the file and
the passphrase are kept. It never contains the passphrase.

## Overview

`/` is the Overview page of the server; its tabs *Protection*, *Runs*,
*Storage*, *Restore readiness*, *Security* and *System* are
`/overview/{tab}` and show one box of the summary in full. The figures come
from `GET /overview` and `GET /overview/statistics`.

- *First steps* comes first while something is missing: add a storage
  target, add a source, add a backup job to a source, each with *Done* or a
  link to the page that does it (the job link opens the jobs of the first
  source without a job). It disappears once all three are done. The rule is a
  pure function in `src/lib/overview.ts`.
- *At a glance* has six figures: sources within target (enabled sources
  without a late or failed backup), run success, protected data with its
  estimated growth, stored size with the share of encrypted backups, restore
  drills and the longest measured restore. A figure without history says
  "None yet" and one that has not loaded says "Not known"; neither shows a
  zero or a healthy-sounding state. An estimate says what it is based on.
- *Runs per day* is a table drawn as bars (failed runs in red) with the
  average duration per backup kind, the measured throughput and the failures
  by step.
- *Storage targets* adds, on its tab, what was stored and removed in the last
  days and the locked copies. It says that the day a target fills up is not
  shown, because Laganor does not know the capacity of a target.
- *Restore readiness* lists per source the last restore run from the console,
  its result and duration, and the longest successful one.
- *Security* and *System* summarise what the Encryption keys, Users and
  roles, Audit log and System pages show in full, and link to them. The audit
  chain is never called intact here: it is verified only on request.

When the daily [check for new versions](configuration.md#new-versions) finds a
newer release, the top bar shows *1.4.0 is out* in amber (*Security update
1.4.0* in red when it fixes security problems), linking to the System page,
and the warnings list it. The *System* box lists every
notification channel with the state of its last message (`delivered`,
`failed`, `no message yet`, `switched off`). A failing external heartbeat
appears among the warnings. The report export is absent until that package
exists.

## Adding a source

`/add-source` is the *Add a source* screen of the approved design, reached from
*Add source* in the toolbar of the server page and from *Add the first source*
when no source exists yet (the promise of the last setup step). It is for
administrators; other roles see a short notice. The five boxes work on a source
draft on the server ([api.md](api.md#source-drafts)); the console creates the
draft at the first action and sends the whole form before every action, so the
server always checks what is on the screen.

| Box | What it does |
|---|---|
| 1. Engine and name | the registered engines in their display order with the names from `GET /engines` (the console has no engine list of its own); name; identifier derived from the name with the server's rules and checked against the existing sources, editable, *cannot be changed later* |
| 2. Connection | host and port (the engine's default port), the sign-in modes the engine offers (for SQL Server the Windows account of the service with *Runs as* from `GET /system/machine`, or the SQL login; other engines user name and password), the encryption switches and, where the engine verifies certificates with a file, the certificate authority file. The password is sent once and kept in the vault for the draft; the field then says so. Under the sign-in choice the engine's `permissionsHint` names the permissions the account needs (for SQL Server: `BACKUP DATABASE` and `BACKUP LOG` through `db_backupoperator`, `CREATE ANY DATABASE` to verify backups, optionally `VIEW SERVER STATE`). *Test connection* shows the elapsed time, product, version and the signed-in identity, or the failure |
| 3. Databases | after a successful test: state, size and the engine's detail column (recovery model for SQL Server; other engines have none), the scope *All user databases, including new ones* (switches exclude) or *Only the ones I pick* (switches include), a switch in the *Back up* heading that turns every user database on or off (off under *All user databases* switches to *Only the ones I pick* with none), the switch for the system databases with their names, and *N found, M selected*. Values typed before the engines are loaded are kept |
| 4. Staging folder | for engines that need a shared folder the two paths, both filled in after the connection test from the recommended layout until one is edited (on the same machine the server path follows the folder), with a hint under the server path and a warning when it is empty but the database server is another machine; the SMB requirement (TCP port 445) when both are Windows machines; a warning when this machine cannot find the account the database server writes as and what was detected: where the database server runs, which account it writes as and how that account appears here, and what kind of machine this is; for streaming engines an explanation that no shared folder is needed and the local folder |
| 5. Checks | runs the checks against the unsaved definition: check, result, detail and how to fix, the time of the run and the failed and warning counts. Warnings and checks that did not run have *Acknowledge*. When the database server cannot write to the staging folder the fix panel says exactly what will change and offers *Apply for me*, *Download script for an administrator* (two scripts when two machines are involved) and *Show the commands*, all from the same server-side plan. Between two Windows machines a segmented choice *On this machine* / *On server* switches between the layouts that work, the recommended one marked; a plan that only an administrator elsewhere can carry out has *Use these paths*, which puts its paths into the staging folder box. *Run checks again*, *Save as disabled*, *Save and enable* (only when the server allows it) |

*Cancel* asks before discarding typed data and deletes the draft. Leaving the
page also deletes it. After saving, the inventory is reloaded and the new
source's page opens.

The staging folder step for SQL Server on another Windows machine offers **How
Laganor reaches it**: **Share on SERVER** (chosen when Laganor runs in a
container, on Linux, or without a network identity for SQL Server) or **Folder on
this machine**. With the share, the step asks for the folder on that machine, the
shared folder that holds it (`C:\LaganorStaging` unless changed; changing it moves
the folder along when it was inside) and the account (a new local user or an
existing account), and **Download script for
SERVER** saves the setup script, lists what it does and waits: the console tests
the share every five seconds and shows **Laganor reached the share** when it
works. When Laganor already has a share on that machine the step says so and
offers **Test the share**, and **Set the share up again with a script** brings
back the shared folder, the account choice and the download. **Use an existing
share** takes the machine, share, shared folder, user and password instead
([staging-share.md](staging-share.md)); switching between the two never carries
a typed password over.

For an engine that can create its backup login, the connection step offers
**Create the login for me**: a sysadmin user and password used once and never
stored, and the login to create. Laganor creates it with a random password,
grants the backup rights in the chosen databases and tests the connection with it.

## Source page

`/sources/{id}` is the source object of the approved design. The header has
the breadcrumb, the name, the state and a one-line description (engine, how
many databases have backups and their size). The state is *Backing up* with the
run's progress while a backup runs, otherwise *Disabled*, *Last backup failed*
(red), *Last backup partly stored* (amber), *Not backed up yet* (amber) or
*Protected* (neutral; healthy is never green). The toolbar has *Back up now*,
*Restore* and *Run checks* for operators and administrators, and for
administrators *Edit* (the add-source screen at `/sources/{id}/edit`, see
below) and *Actions*, a menu with *Switch on* or *Switch off* and *Delete
source* (a confirmation bar that says the stored password is removed and
history and backups stay). The tabs are Summary,
Databases, Jobs (with the number of jobs), Backups, Drills and Checks; tabs of later
packages (restore, permissions, alarms) are not shown until they exist.

**Back up now** reads `GET /sources/{id}/protection` first:

- if no target can be used, or encryption is on without an active key, a bar
  under the header says why the backup cannot start and links to *Add a
  storage target*; nothing is started;
- if the source is disabled, a backup of it is running, or its last checks
  found a failure, a confirmation bar names each reason; for a running backup
  the choice is *Cancel it and start again* or *Keep the running backup*;
- otherwise the backup starts at once (`POST /sources/{id}/runs`). A status
  bar says where the progress shows; when the run ends it states the result
  with its reason and links to the run.

**Summary** (two-column box grid):

| Box | Content |
|---|---|
| Latest backup (wide) | outcome and time of the newest run, per database the result and the targets it was written to, or the reason it was not; a link to the run. Before the first backup the box is *First backup*: the source has never been backed up, where *Back up now* will write (or that no target can be used, with *Add a storage target*), and the button |
| General | engine, host, sign-in, database selection, staging folders, the last check run (passed, failed, unacknowledged warnings, time) with a link to the Checks tab, state |
| Protection | latest and earliest restore point, restore points with their stored size, the storage targets (linked; unusable ones with the localized reason) and whether the source writes to all enabled targets or to picked ones, the encryption key (or that encryption is off or no key is active), the last result linked to its run. *Change* (administrators) opens the target editor below the rows: *All enabled targets* or *Only the ones I pick* (segmented, with the meaning on a hint line) and a switch per target; picking none or only disabled targets is refused. *Save* sends `PUT /sources/{id}` with `storageTargets` and `If-Match` |
| Direct write to storage (wide) | shown when the engine declares `supportsDirectWrite` (or direct writing is on). Off: one sentence on what Laganor does and, for administrators, *Set up direct writing* (disabled with the reason when the source has no enabled S3 target). Setup is guided one step at a time inside the box: *Step 1 of 3* lists every risk in red, each with its own switch *I accept this for my organisation*, and *Next* stays disabled with the count still to accept; *Step 2 of 3* picks the S3 target (only enabled S3 targets of the source) and the optional certificate name, each with its hint below; *Step 3 of 3* repeats target and encryption in red, asks for the source name typed exactly and offers the red *Turn on direct writing* with a status line saying why it is disabled. On: a red panel that names what is given up, the target, the encryption (red), who accepted it and when, and *Turn off direct writing*. While it is on, every tab of the source shows a red bar under the header, *Protection* shows the encryption key row in red, *First backup* says where the server writes without Laganor encryption, the overview lists `overview.source-direct-write`, and the preflight warning cannot be acknowledged (`acknowledgeable: false`) |
| Restore points (wide) | the full backups of the last 7 days as ticks on one lane with an 8-day axis (UTC); the lanes for differential and log backups come with their package |

**Databases** lists the databases from `GET /sources/{id}/units` (operators
and administrators) with state, size, the engine's detail column, whether the
backup includes them, the latest restore point and the number of restore
points; for viewers, or when the database server cannot be reached, it lists
the databases that have backups and says why.

**Jobs** (`/sources/{id}/jobs`) edits the backup jobs of the source
([jobs-and-chains.md](jobs-and-chains.md)) on one pane; everything edited is
kept on the screen until *Save changes*:

| Box | Content |
|---|---|
| Jobs (wide) | every job with type, the schedule as text in the UI language, the databases in scope, where it stores, the last run (time in the schedule zone, duration), the result (with the alert, a missed scheduled start with its time and reason until a backup succeeds again, and how many databases took a full backup instead with the chain reason), the next run and the enabled switch, which saves at once (`POST .../enable` or `/disable` with `If-Match`). Rows of a job whose last run did not succeed, that has an alert or that took a full instead are tinted; new and changed jobs say *not saved*. *Add job*, *Duplicate*, *Delete* (confirmed inline, names the job) and *Pause all until...* (date and time in the schedule zone, `POST /sources/{id}/pause`) with the paused state and *Resume now*. A source whose only job is the migrated full backup gets two sentences on what jobs are for, with the worst case today and what a log or differential job would change, both from `POST .../schedule-plan/evaluate` |
| A week of this schedule (wide) | a lane per job (bar length = average duration; dense starts merge), the backup window, the other sources on the same staging volume, a weekday axis, an accessible description per lane, and sentences built from the plan facts (typical end, margin before the window closes, shared staging, overlaps); unknown facts are said to be unknown |
| Selected job | name, type (unsupported kinds disabled with the engine's reason), *Covers* (*Each database* / *The whole server* as a segmented choice when the engine offers both for the type, plain text when it offers only the whole server, absent otherwise; with the whole server the scope and parallelism rows give way to *Every database of the server*), repeats, interval, days, start time (for *On days* one or more times separated by commas, for example `08:00, 12:00, 16:00`, at most 24), cron, *Next runs* from `POST /schedules/preview` for the schedule on the screen, the database scope with counts and a picker, parallelism; a differential job warns when every full job may take copy-only backups and offers to turn copy-only off |
| Rules | the five switches (the window switch names the window; the window itself is edited in place and saved with the source), retry, alert threshold, stop after |
| Storage and retention (wide) | per target: keep (the job's own rule spelled out, such as *newest backup of each of the last 7 days, first backup of each of the last 5 weeks*, with the target's own rule named under it, editable in place with the same fields, sentences and preview as the target's retention step, or the target's). For a full backup job the preview follows the job's schedule: it counts only the weekdays the job runs on, gives the number of backups a day rule keeps for the backups the job takes a day, and, when the job takes several backups a day, shows in each row which of them stays (the newest N of each day, as the box beside *Daily* asks, the first for each week, month and year) and warns while that box keeps fewer than the job takes a day how many of each day stay. Differential and log jobs show no preview, since their backups follow their full backup, lock period, stored now, projected size (marked as an estimate), how far back the rule reaches and the oldest point stored, *Write here* |
| What the jobs give you (wide) | objective (editable), worst-case loss groups, databases outside the objective with the reason, longest restore, runs and upload per week with the basis; recalculated through the evaluation endpoint 400 ms after the last edit, dimmed while recalculating. *Save changes* (window, objective, changed jobs, new jobs, in that order, each with `If-Match`; field errors land on the fields), *Discard* (confirmed), *Run this job now* (the same blockers and confirmations as *Back up now*, plus unsaved changes and a running run of this job) |

Leaving the tab with unsaved changes (a link, the browser's Back button or
closing the page) asks first. The pure rules (`src/lib/jobs.ts`) have unit tests.

**Restores** (on the Backups tab, above the runs): `GET /sources/{id}/restores`,
10 per page, restores from and into the source: start time, database (and the
source it came from when restored into this one), kind (*New database*,
*Replace*, *Drill*), the point restored to, the target database and server,
the outcome with its reason, the failed phase and step, the condition left
behind as a sentence and the check result, who started it and the duration. It
reloads when a restore operation changes state.

**Backups** lists `GET /sources/{id}/backups` 20 runs per page with *Previous*
and *Next*: a group row per run (link to the run, time, outcome, who started
it, failure reason) and a row per database with time, database, kind, result,
size before and after encryption, duration, the copies per target with their
state, lock date and reason, and the retention rules that keep each copy with
their end dates (or that it is the newest backup, or has expired).

**Run view** (`/sources/{id}/backups/runs/{runId}`): the run (result, reason
with *Technical detail* on demand, start, end, duration, who started it,
retention), the counts, the result per database (failed phase and reason only
when something failed) and the copies per storage target with state, stored
size, attempts, reason, lock date and retention. No restore actions yet.

**Checks** shows the last check run of the source with the shared check
table, *Run checks*, and *Acknowledge* for warnings and checks that did not
run (administrators).

**Recent tasks** show a running restore as `45%, restoring (3/15)`; a
finished restore links to the restores list of its source. They name the job of a backup next to the source and show a running backup as `62%, uploading Sales
(2/3)` with a progress bar; phases read *preparing*, *backing up*,
*verifying*, *checking the backup file*, *encrypting*, *uploading*, *applying
retention*. Running tasks have *Cancel* (operators), which asks *Cancel this
task?* inline before `POST /operations/{id}/cancel`. A finished backup says
*Completed*, *Partly stored: reason*, *Failed: reason* or *Cancelled* and
links to its run; the durations of running tasks count up every second.

The storage target page lists the backups the target holds (`GET
/catalog/artifacts?targetId=`, 20 per page) with source, database, kind, sizes,
the state of the copy on this target and its lock date, and shows the bytes
used on the target.

### Backups tab: the catalog

The Backups tab starts with the restores of the source and *Catalog*, the
list of single backups from `GET /catalog/artifacts` (the runs
they came from follow below it).

- The filter narrows by database, kind, time taken (the last 7 or 30 days, 12
  months, any time, or between two dates in UTC), the target a copy is stored
  in and the state of a copy. Nothing is requested until *Find*. The server
  applies the filter and pages the result, 25 backups a page.
- Every row shows the backup size, the stored size, the duration, the targets
  that hold a copy and one state for the backup, taken from the worst state of
  its copies. *Columns* chooses the shown columns; the choice is remembered in
  the browser. *Export as CSV* writes the filtered backups, at most 10,000.
- Choosing the time of a row opens *Selected backup*: its id, times, size,
  encryption and key, checksum, what the engine recorded, and one row per copy
  with its state, size and lock. *Restore from this backup* opens the restore
  pane with it preselected; *Verify now* reads every stored copy back and
  compares its checksum; *Delete* (administrators) is confirmed in place and
  is unavailable with the reason while a copy is locked. When other backups
  depend on it, the confirmation says how many of each kind cannot be restored
  without it; while that is not known it says so. The server still
  refuses to delete the newest backup of a database and says so.

*Legal hold* is a switch on the selected backup (administrators): while it is
on, retention and deletion skip the backup and the backups it depends on, and
*Delete* is unavailable with that reason. It is saved at once and audited.

*Taken by*, *Chain* and *Kept because* come from
`GET /catalog/artifacts/{id}/context`: the job and run that took the backup and
who started it, the backup it depends on and the stored backups that depend on
it, and per target the retention rules that keep it.

*Download decrypted* (administrators) starts an operation that fetches,
checks and decrypts the backup on the server, then the browser downloads the
prepared file once. The pane says before the click that the file is not
encrypted any more and that the download is written to the audit log.

*Copy to another target* (operators and administrators) offers every target
that is switched on and does not hold the backup yet. The backup is read from
a stored copy, checked against its checksums, and written to the chosen
target through the same path a backup run uses, so the new copy has its own
manifest, follows that target's retention rules and gets its lock. A damaged
stored copy is never passed on: another copy is read instead, and when none
is usable nothing is written.

## Restoring a database

`/sources/{id}/restore` is the restore pane of the approved design, opened from
*Restore* in the source toolbar, from *Restore* on a database row of the
Databases tab (that database preselected) and from *Restore* on a backup row of
the Backups tab (that backup preselected). It is for operators and
administrators; replacing a database is for administrators. The header says
that nothing changes on any server until *Start restore*; *Cancel* (after the
start *Close*) returns to the source. Every choice is sent to
`POST /sources/{id}/restore/evaluate` 400 ms after the last change; the boxes
that depend on it are dimmed while it runs. The rules are in
[jobs-and-chains.md](jobs-and-chains.md#25-restoring-from-the-console).

| Box | Content |
|---|---|
| 1. What to restore (wide) | the database with its size (and a hint when the size comes from the latest backup); *Restore to*: *Latest possible, <time>*, *A point in time* with a UTC input (`YYYY-MM-DD HH:MM:SS`; the hint names the earliest and latest restorable time, an error line says when the time is not valid, before the earliest or after the latest point; disabled with the engine's or the chain's reason when not possible) and *A specific backup* (fulls and differentials); lanes for the backup kinds the engine produces and *Selected* over the last 8 days in UTC (stored backups neutral, failed red, missing amber, connected logs as stretches, the chosen point in the accent colour), each lane with an accessible description |
| 2. Backups that will be used (wide) | step (logs grouped as *3 to 15*), type, taken (UTC), backup size, to download, stored in, key (short id, full id as title), integrity (*Restored in a drill* or *Restored* with the time, otherwise the checksum that is checked on download); the amber sentence when the natural chain cannot be used, with the extra backups and time; *Read from* when more than one storage target holds backups: automatic (naming the cheapest target), each complete target with its read cost, incomplete ones disabled, and the sentence why the cheapest one is cheaper |
| 3. Where | target server (this source or a saved source of the same engine), *A new database* with the name (prefilled `<database>_restore_<MMDD>`, error line under it) or *Replace the existing database <name>* with the warning on its hint line; *Files* (server default folders, original locations, chosen folders with data and log folder inputs) with the folders the server reports, or the engine's reason that there are no files to place |
| 4. Options | switches for the consistency check (named by the engine), leaving the database restoring and the drill (deleting the restored copy after the check); options the engine does not offer show the reason instead of a switch |
| 5. Before you start (wide) | the rows of the evaluation as sentences; failures in red block the start, warnings in amber each have the switch *I have read this*; a missing key offers *Import the key* (administrators: escrow file and passphrase, `POST /keys/import` without activating it) or says an administrator must import it; when replacing, the database name must be typed; *Start restore* (red when replacing) with a status line saying why it is disabled or that nothing has changed yet |
| (direct write) | when the target source writes directly to the storage target that holds the backups, the database server reads them itself: box 2 shows *none, read by the server* and *read by the database server; Laganor does not check the SHA-256*, the download and staging rows say nothing is needed (variant `server-reads`), and the result says nothing was downloaded |

After the start the boxes are locked and a status bar under the header shows
the progress (phase, step and percent, also in Recent tasks) with *Cancel
restore* (asks first), then the outcome, the condition left behind as a
sentence, the check result and whether the staging files were removed, with
*Show restores* and *Start another restore*.

*Notify when it finishes* in the Options box is on by default and names the
channels that carry restore results for the source; switched off, the restore
is started with `notify: false`. When no channel carries restore results the
switch is disabled and says so.

Not in this package: copying the restore as a CLI command. Scheduled drills
have their own tab (below).

### Drills tab

`/sources/{id}/drills` shows the restore drills of the source
([jobs-and-chains.md](jobs-and-chains.md#26-restore-drills)) in the box grid:

| Box | What it shows |
|---|---|
| Latest drill | *No drill has run yet.* with one sentence on what a drill does until the first drill; then the outcome (*Passed.*, *Partly passed.*, *Failed.*, *Cancelled.*, *Running.*) with how many databases were restored, checked and removed, per database the result, the age of the restored point, the duration and the check, and *Open the report* |
| Drill plan | *Scheduled drill* (switch; off, drills run only by hand), the schedule (*On days* with day buttons and the time, or *Cron*) in the schedule time zone, *Databases* (*One at a time, in turn* with the next database and when it was last proven, *All databases*, *Chosen databases* with a switch list showing when each was last proven), *Restore on* (this source or another of the same engine; the hint names the temporary `_laganor_drill` copy that is removed), *Consistency check* named by the engine (disabled with the engine's reason when it has none), *Time limit* in hours, *Notify* (*Only on failure*, *Every time*), *Next drill* (*none scheduled* while off). *Save* and *Discard changes* for administrators; *Run a drill now* for operators, which uses the saved plan |
| Drill history (wide) | started, started by (*the schedule* or the user), restored on, passed of total, result, longest restore and a link to the report |

The box title says *default, not saved* until the plan was saved, then
*Saved* or *Changed*. Leaving the tab with unsaved changes asks first. While a
drill runs the button reads *Drill running...* and a running result under the
buttons names the Tasks tab; when it ends a result block says *Drill passed.*,
*Drill partly passed.* or *Drill failed.* with the counts and takes focus, and
*Open the report* follows.

`/sources/{id}/drills/runs/{runId}` is the report: the outcome, the time span,
who started it, the target, the selection, the check, the time limit and the
longest restore, and per database the result, the restored point, its age, the
download, restore, check and total times, the check result and the cleanup,
with the error and its fix, the backups used and the warnings the drill
accepted in a row under it. *Print* uses the print sheet; *Download as CSV*
writes `laganor-drill-<source>-<run>.csv` in the browser with one line per
database.

## Encryption keys

`/keys` is the Encryption keys pane of the approved design, for administrators;
`/keys/{id}` opens it with that key selected. Everything comes from
`GET /keys/summary`.

- The header states the escrow condition of the active key and counts keys
  and backups. Its toolbar opens the panels of the boxes below.
- *Keys* lists every key with the period it was in use, its backups, the
  state of its escrow copy and until when it is needed. A retired key that no
  backup needs can be deleted after typing its id; otherwise the pane says
  which backups still need it.
- *If this machine is lost* states where the keys are, which copies exist
  elsewhere, what happens with and without a copy, and offers the format
  description and the reference script as downloads. *Last proof* names the
  last restore drill that opened a backup, or says that there is none yet.
- *Escrow copy* exports a passphrase-protected file, confirms a file given
  back with its passphrase and prints the recovery sheet. The passphrase and
  the file stay in component state and are dropped after use. Its two
  switches are stored at once.
- *Rotation* turns scheduled rotation on, shows the next rotation time and
  rotates now after a confirmation that states what happens to new backups,
  existing backups and the old key. `KeyRotationScheduler` performs a
  scheduled rotation and writes it to the audit log.
- *Selected key* and *Key events* show the facts and the audit records of
  the selected key.

## Users and roles

`/administration/users` is the Users and roles pane of the approved design,
for administrators, with the tabs *Users*, *API tokens*
(`/administration/users/tokens`), *Sessions* (`.../sessions`), *Sign-in
rules* (`.../rules`) and *Company directory* (`.../sso`). The rules behind it are in
[identity-and-access.md](identity-and-access.md#sign-in-rules).

- *Users* lists every account; a row is selected by its user name and the
  actions under the table (change role, reset password, unlock, end sessions,
  delete) act on the selection, each confirmed in place. Actions the server
  would refuse for the last enabled administrator are disabled with the
  reason. *Export as CSV* writes the list without any secret.
- *What each role can do* is rendered from `GET /administration/roles`; the
  console keeps no table of its own.
- *API tokens* creates a token and shows its value once; after the panel is
  closed or the page reloaded the value cannot be shown again.
- *Sessions* lists who is signed in and from where, marks the current
  session and ends others.
- *Sign-in rules* shows the effect of a change before it is saved. Its
  switches *Sign in with the company directory (OpenID Connect)* (off and
  dimmed until the directory is set up) and *Keep local administrators able to
  sign in when the directory is down* (on for the password modes *everyone* and
  *administrators*, off for *nobody*; its hint names the mode) are saved with
  the rules, and *Set up the company directory* opens the next tab.
- *Company directory* (`/administration/users/sso`) guides the setup of
  [single sign-on](identity-and-access.md#single-sign-on) one step at a time,
  in the numbered step list of the recovery box: done steps show one line of
  what is in place and *Change*, the open step shows its form, later steps say
  after which step they come.
  1. *Register Laganor with the directory*: the redirect and sign-out
     addresses with *Copy* and where to enter them in Keycloak and Entra ID.
  2. *Connection*: issuer, client ID, client secret (kept by Laganor or from a
     secret source) and scopes. *Save and continue* is enabled only after
     *Test the connection* read the directory with these values; the result
     line says **Read.** with the issuer and the number of signing keys, or
     **Not read:** with the reason and, on its own line, what to do.
  3. *People and roles*: where roles come from (segmented: *Directory groups*,
     *Managed in Laganor*), the group-to-role table (*Add mapping*,
     *Remove*), the default role when Laganor manages roles, the switch
     *Create a Laganor user at the first sign-in* and the claim settings behind
     *Show the claim settings*.
  4. *Switch on*: the button text, password sign-in (segmented: *Everyone*,
     *Administrators only*, *Nobody*, each explained under it, *Nobody* with the
     recovery command) and the switch for the company directory.
- The users list says *Company directory (name)* in *Signs in with* for people
  who sign in that way; *Reset password* is not offered for them.

The sign-in page asks `GET /auth/sign-in-options`. When single sign-on is on
it shows, below the password form and an *or* divider, the button *Sign in
with name*; with *Administrators only* a hint under the form says so, with
*Nobody* the password form is not shown and the button is the primary action.
A refused single sign-on returns to `/sign-in?sso-error=<code>`; the page
shows the reason and, in the same block, what to do (only for known codes).
Signing out of a single sign-on session continues to the provider's sign-out
page when the provider has one.

A session with a restriction (temporary password, required authenticator app)
sees only the page that lifts it.

## Notifications

`/administration/notifications` (tree: *Administration*, *Notifications*, with
the number of channels, or *Warning* when the last message of a channel that is
switched on failed) has two boxes. Every role sees the page; only
administrators see the actions.

- **Channels.** One row per channel: name, kind, what it sends (*Every
  result*, *Failures and errors* for the default set, the single result, or
  *n of 6 results*), its sources, language, the last message (*None yet*,
  *Delivered* with the time, or in red *Failed* with the time and the reason),
  the switch, and *Edit*, *Send a test*, *Delete*. *Send a test* reports in the
  box whether the message arrived and, if not, why. *Delete* asks first and
  says that the stored secrets go with the channel.
- **The form** (*Add a channel* in the toolbar, or *Edit*) opens inside the
  box. The kind is a segmented choice when adding and fixed when editing. The
  fields below it come from `GET /notification-options`, so a new channel kind
  needs only its texts. Secrets are password fields that are never filled
  from the server; when editing, a stored secret says *Stored in the secret
  vault. Leave empty to keep it.* The results a channel sends and, for *Chosen
  sources*, the sources are lists of switches. Missing values are named under
  their fields before anything is sent, server refusals appear under the same
  fields, and focus moves to the first of them.
- **Mail server.** The first box: the mail server every e-mail channel with
  *The mail server set up above* uses, *Set up* or *Not set up* in the heading. An
  administrator gets the server and port, connection security, user name,
  password (never filled from the server), sender, *Save*, *Discard changes*,
  *Remove the password* and a test recipient with *Send a test* (only for a
  saved server). Other roles see the server and the sender. The form rules are
  pure functions in `src/lib/mailServer.ts`. In the channel form, the e-mail
  kind starts with *Send through*: *Own settings* or *The mail server set up above*;
  the server fields appear only for *Own settings* (fields carry
  `visibleWhen`, the same rule as storage fields).
- **External heartbeat.** State (in amber when it is on without an address or
  held back, in red with the reason when the last request failed), the host
  name of the receiver and the last accepted request ("None yet" before the
  first). An administrator also gets the form: the switch, the address (a
  secret field that is never filled from the server and is emptied after
  saving), the interval, *Hold back on alarm* and *Unencrypted address*, with *Save*, *Discard changes*, *Send one now*
  (only when nothing is unsaved) and *Remove the address* (asks first and
  names the consequence). Switching it on without an address, or typing an
  unencrypted address without allowing it, is refused under the address field,
  which gets the focus. The rules are pure functions in `src/lib/heartbeat.ts`.
- **Recent messages.** The delivery log, newest first: time, channel, what the
  message was about, source, result and attempts.

The page header says how many channels there are, how many are switched off
and, in amber, how many have a failed last message. The rules that build the
request and the summaries are pure functions in `src/lib/notifications.ts`
with unit tests.

## System

`/administration/system` shows the state of the installation in boxes:
*General*, *New versions*, *Data directory*, *Database*, *Secret vault and
keyring*, *Network*, *Scheduler* and *Scheduled jobs* for every role.
*New versions* says whether this is the newest version, which version is out
and whether it fixes security problems, how this installation is updated (the
MSI on Windows, the deb or rpm package under systemd, a new image in a
container), with a link to the release notes, and when the check last ran.
Administrators also turn the daily check on or off, change the announcement
address and *Check now*. *General* also
names the licence (GNU AGPL 3.0) with a link to the source code
(`sourceUrl` of `GET /system/info`), the offer of the source that the AGPL
asks of every network service built on Laganor. Administrators
also see three boxes for the product's own recovery
([recovery.md](recovery.md)):

- *Recovery of this installation* (full width) lists the four steps (encryption
  key, configuration, secrets, catalog) with their state from
  `GET /system/recovery`. Done steps show one line of what is in place, the
  first open step is marked as the next step (`aria-current="step"`) and is the
  only one with controls, and later steps say which step they wait for. The
  configuration step takes the exported file and imports it; the secrets step
  lists every secret without a value with its owner (a link to the owner's
  page) and takes the value in place (a password field, or a text area for key
  text), kept in component state until it is saved and then forgotten; the
  catalog step rebuilds the catalog per storage target and reports the
  manifests read. On a complete installation the heading says *complete*.
- *Configuration* explains what the export contains and that it never holds a
  secret value, and downloads it (*Export configuration*).
- *Support bundle* explains what the bundle contains and what is left out, and
  downloads it (*Create and download*).

## Secret sources

`/administration/secret-sources` lists the [external secret
sources](external-secrets.md); everyone may read it, administrators change it.

- *Secret sources* shows each source with its kind, location, sign-in, the two
  times and how many secrets come from it, a switch to turn it off and *Edit* /
  *Delete*. *Add secret source* opens the form: the kind (segmented; fixed when
  editing), the name, the fields of the kind with a hint under each (fields
  of other sign-in methods are hidden, advanced fields follow the two times),
  and *Try reading a secret*: a path, an optional field and *Read now*, which
  reads the secret with the values typed so far. The result line says
  **Read.** with the length and version, or **Not read:** in red with the
  reason and, on its own line, what to do. Deleting a source that is still
  used is refused and says how many secrets use it.
- *Secrets read from these sources* lists every secret that points at a source
  with its owner (a link), the secret, the source, the path and field, the
  state (*Available, version n*; *Last value in use: reason* in amber;
  *Not available: reason* in red; *Not read yet*) and when it was last read.
  *Read all again now* reads every one of them at once.

Wherever a secret is entered (the password of a source, the secrets of a
storage target or a notification channel), a segmented choice under the label
offers *Kept by Laganor* or *From a secret source* once a source exists. The
second shows the source, the path, the field and *Read now* with the same
result line. Switching back to *Kept by Laganor* needs a new value; until one
is typed the field says that the value replaces the reference and saving is
refused.

## Checks

The checks box of a source or storage target (add and edit) starts with one
sentence that says where things stand: in red *Not ready: n problems must be
fixed ...* with their names, in amber *Ready once you acknowledge n warnings:*
with their names, or *Ready: every check passed* (or *... or was
acknowledged*). Results older than the definition say so and ask for a new
run. The table lists failed checks first, then those that wait for an
acknowledgement, then acknowledged ones; passed checks are folded behind
*Show n passed checks*. In the task list a finished check run reads *Problems
found: n failed*, *Passed, n to review* or *All checks passed* instead of the
bare state of the task.

## Audit log

`/administration/audit` shows the audit log to operators and administrators;
operators see their own records, as the API decides. It is listed in the tree
only for those roles.

- *Filter* narrows by time (UTC, a day or a moment; a day in *Until* includes
  that day), actor (administrators only), action area, outcome and target
  identifier. Nothing is requested until *Apply the filter*; a time that
  cannot be read is named and blocks it. *Export as CSV* writes the filtered
  records, newest first, at most 10,000, and says so when there are more.
  Cells that a spreadsheet would run as a formula are written as text.
- *Records* lists 50 per page with the detail of a record on demand. A user
  target is shown with the user name when the reader may list users.
- *Integrity* explains the hash chain and lets an administrator verify it;
  until then it says that the chain was not checked, never that it is intact.

### Editing a saved source or storage target

`/sources/{id}/edit` and `/storage-targets/{id}/edit` open the add screen on a
draft of the saved object ([source drafts](api.md#source-drafts),
[storage target drafts](api.md#storage-target-drafts)). The heading is
*Edit name*, the breadcrumb ends in the object and *Edit*, and the boxes show
the saved values. The engine or kind and the identifier are shown but fixed,
each with a hint saying so; a stored password or secret shows as *stored* in
its field and is replaced only when a new value is typed and the changes are
saved. For a storage target the add wizard is used with every step reachable
(see below); for a source the boxes. The checks have one *Save changes* button: while the object is
switched on it is enabled only after a passing, acknowledged check run (the
hint says why), otherwise it saves at once and the hint recommends running the
checks before switching on. For a target that holds backups the hint says how
many backups the checks look for. *Cancel* goes back to the object and asks
first when something was changed. The target page has the same *Edit* and
*Actions* (*Switch on* or *Switch off*, *Delete storage target*); deleting a
target that still holds copies asks a second time and then marks those copies
missing in the catalog, leaving the files on the storage.

## Adding a storage target

`/add-target` adds a storage target one step at a time, the same guided pattern
as the setup wizard, inside the console frame. The *Storage targets* node of
the inventory tree opens `/storage-targets`, the list of targets with *Add a
storage target* in its toolbar; the node stays selected while the wizard is
open. The server page has *Add storage target* in its toolbar and *Add the
first storage target.* when no target exists. Every step works on a storage
target draft ([api.md](api.md#storage-target-drafts)); nothing is saved before
the last step.

- **Steps rail.** On the left, the steps as numbered circles joined by a line:
  the shown step has an accent ring and a bold name, done steps keep a muted
  number, later steps are dim. Done steps and the first open step are links;
  later steps are plain text with `aria-disabled="true"`.
- **Step card.** One card, centred in the pane: *Step N of M* in small
  capitals, the step name (`h2`), one sentence on what the step is for, the
  step's fields without a frame of their own, and a footer with *Back* on the
  left and *Continue: next step* on the right. *Continue* is enabled only when
  the step is done; next to it a hint names what is missing (*First enter:
  Client secret.*, *Continue after a passing test.*).
- **No automatic advancing.** The step changes only with *Continue*, *Back* or
  the rail. The shown step is in the query string (`?step=3`); a step that is
  not reachable falls back to the first open one. Changing the connection after
  a passing test opens the test step again and blocks the later steps.

| Step | What it shows |
|---|---|
| Kind and name | the registered kinds as cards (display name and the one-line `summary` from `GET /storage-kinds`, in their display order; the console has no kind list of its own), name, identifier derived from the name, *cannot be changed later*; for a saved target the kind cards are disabled |
| Connection | exactly the fields the kind describes, in its order: text and path fields, choices (segmented up to three, a list above), secrets as password fields (a key as a text area with *Choose a file*, at most 64 KiB) with *Kept in the encrypted vault...*, switches, and fields that depend on a choice only when they apply. For Google Drive a note comes first with the preparation in Google Cloud as headings (four steps for *My Drive*, four for *Shared drive*), a link to console.cloud.google.com and *Step-by-step guide* to the documentation. For a kind that connects an account, the redirect address with *Copy* and where to register it comes next, with the note that it is built from the address of the console and, when the console was opened with an IP address or a local name, a warning with the SSH tunnel that opens it as `https://localhost` |
| Connect the account | only for a kind that connects an account: *Connect the ... account* (disabled with the missing fields named until they are filled, and while the provider's page opens), then *Connected: address* in bold and *Connect another account*; the kind's hint under it (for Google Drive: the 7-day limit of an app in Testing status) and the redirect address warning; after the provider's page the wizard returns to this step on failure (reason, code and fix) or to the test step on success |
| Test | *Test connection*: writes, reads back and deletes a 1 MiB test object and shows the size, the time and the free space where the storage reports it. For SFTP without a confirmed host key it first shows the presented key with *Trust this key*; a changed key is a failure with *Show the presented key* and *Replace the confirmed key* |
| Protection against deletion | for S3 and Azure the lock switch, the mode and the duration, the facts read from the real bucket or container and the effect on retention; other kinds say that they cannot lock and what to do instead |
| Transfer | the upload limit switch, the limit in MB/s, the days and the times in the schedule time zone; parallel uploads and storage classes where the kind has them; the retry policy |
| Retention | the question it answers (how long backups on this target are kept) and that no source is needed yet because the rule applies to every job writing there, then *Rule*: *A number of days* (default, 30 days: every backup of the last N days, 1 to 3650) or *Daily, weekly, monthly* (an example of what 7 / 5 / 12 means, then daily with a second box beside it for how many of the newest backups of each day stay, weekly, monthly and yearly, each with the sentence its number means; an error when nothing would be kept or the second box is outside 1 to 1440). Below, a preview of what stays today: for days, when a backup is deleted, the first day still kept and that every backup of that time stays (with one or four backups a day); for the calendar rows, assuming one backup a day, a table with *Last backup of each day* (*Last N backups of each day* when the second box asks for more), *First backup of each week*, *month* and *year*, the range of dates and the count of each, then the total per database (a backup matching several rows counts once) and the oldest date. Then that differential and log backups follow their full backup while the newest successful backup is never deleted. The rules are pure functions in `src/lib/retention.ts` and `src/lib/retentionPreview.ts`; the fields and the preview are `RetentionRule.svelte` and `RetentionPreview.svelte`, shared with the job's *Storage and retention* |
| Checks and save | a summary of what will be saved, each row with *Change* to its step; the checks run by themselves on arrival and show one verdict line, the failed and warning rows, *Show n passed checks*, *Check again* and the time of the run; the switch *I have read the warning and want to continue with this target* when warnings exist. The footer has *Save as disabled* and *Save and enable* (enabled only when every check passed or the warnings are acknowledged), with one sentence on what saving does |

*Cancel* asks before discarding typed data and deletes the draft (with its
secrets). After saving, the inventory is reloaded and the new target's page
opens; it shows the settings, the secrets the kind uses (by their field labels;
*Set* or *Not set*), *Least access* (*Show* reveals the narrowest grant with
*Copy* and *Download*), the copies, the tiers and the time window.

`/storage-targets/{id}/edit` opens the same wizard on a draft of the saved
target; every step is reachable at once, the test counts as done until the
connection changes, and the last step's footer has *Save changes*.

## Action results

Every action that changes something shows its result where it was started,
through one component (`ActionResult`): while a server operation runs, the
button is disabled with a running label (*Copying...*, *Verifying...*) and a
bordered line says what runs and that the Tasks tab follows it too; when it
ends, a bordered block with a bold title (*Copied.*, *Verified.*, *Not
copied.*), one sentence, the time and, on failure, the code and the fix. The
block is announced (status, or alert on failure) and takes focus. A successful
result is neutral; only a failure uses the error colour. In the backup detail
the copies table also marks a newly written copy with *new* and shows when each
copy was last verified (*not verified yet* until then).

## Serving

The build output (`dist/`) is embedded into `laganord` as resources named
`laganor-web/<path>`, so a single-file publish carries the console.
`WebConsoleMiddleware` serves them ahead of the setup gate:

- `/assets/*` (file names carry a content hash): `Cache-Control: public,
  max-age=31536000, immutable`;
- `index.html`, `theme-init.js`, `favicon.svg`: `Cache-Control: no-cache` with an
  `ETag`, answering `304` to a matching `If-None-Match`;
- text assets of 1024 bytes or more (scripts, style sheets, HTML, SVG, JSON) are
  compressed once, on first use, and served as Brotli or gzip after the request's
  `Accept-Encoding`, with `Vary: Accept-Encoding` and an `ETag` per encoding;
  fonts are already compressed and are sent as they are;
- any other `GET` or `HEAD` path without a file extension returns `index.html`
  (deep links); paths under `/api` and `/healthz` never do;
- the files need no authentication and are served in setup state, while every
  API path except `/api/v1/setup` stays gated with 503 exactly as before.

The security headers of [network-and-tls.md](network-and-tls.md) apply to every
response, including the strict Content-Security-Policy.

## Content-Security-Policy constraints

The policy allows scripts, styles, fonts and images only from the same origin
and no `unsafe-inline`, `unsafe-eval` or `data:`. For the console this means:

- no inline `<script>` or `<style>` and no `style="..."` attributes, neither in
  `index.html` nor rendered by components. Svelte compiles component styles to
  the external stylesheet (`css: 'external'`); this project keeps all styles in
  `src/styles/app.css` and uses classes;
- dynamic values go through `style:` directives or CSS custom properties, which
  Svelte sets through the CSSOM (allowed by the policy), for example the width
  of a progress bar;
- no Svelte transitions or animations that inject keyframes at runtime;
- Vite must not inline assets as `data:` URLs (`assetsInlineLimit: 0`);
- the theme is applied before the first paint by the external
  `public/theme-init.js`, not by an inline script;
- fonts are bundled (IBM Plex Sans 400/500/600, IBM Plex Mono 400/500, WOFF2,
  latin and latin-ext subsets, so Turkish renders); nothing is loaded from
  another origin and the console makes no external requests.

## Build

`dotnet build` of `Laganor.Server` (and therefore of `Laganor.slnx`) builds the
console first. The target `LaganorBuildWebConsole` in `Laganor.Server.csproj`:

1. checks that `node` is on the `PATH` and stops the build with a clear error
   otherwise;
2. runs `node scripts/build.mjs`, which takes a lock directory
   (`node_modules.lock`) so that parallel builds do not run npm at the same
   time, runs `npm ci` when `package-lock.json` is newer than the installed
   packages, and runs `npm run build` (type generation and `vite build`) when
   any input is newer than `dist/.laganor-build`;
3. is skipped by MSBuild when no input (`src`, `public`, `api`, `scripts`,
   `index.html`, `package.json`, `package-lock.json`, the Vite, Svelte and
   TypeScript configuration) changed since the last build.

`LaganorEmbedWebConsole` then adds `dist/**` as embedded resources. Design-time
builds in IDEs skip the web build. `-p:LaganorSkipWebBuild=true` builds a server
without running Node; it then embeds whatever is in `dist/` (nothing on a clean
clone), and `laganord` serves no console.

Requirements: Node.js 26 or later (`.nvmrc`, `engines` in `package.json`) with
npm. CI installs the Node version from `.nvmrc`.

## Development workflow

Start a local `laganord` (it listens on `https://localhost:8443` by default and
prints the setup token in a console):

```sh
dotnet run --project src/Laganor.Server -- --home ./.laganor-dev
```

Then start the Vite dev server, which proxies `/api` and `/healthz` to it:

```sh
cd src/Laganor.Web
npm ci
npm run dev
```

Open `http://localhost:5173`. `LAGANOR_DEV_API` points the proxy elsewhere (for
example `https://127.0.0.1:9443`); the proxy accepts the self-signed
certificate. Browsers treat `http://localhost` as a secure context, so the
`__Host-` session cookie works through the proxy. The dev server does not send
the server's security headers; run the built console from `laganord` to see the
Content-Security-Policy in effect.

| Script | Does |
|---|---|
| `npm run generate` | generates `generated/api.d.ts` from `api/openapi.json` |
| `npm run dev` | dev server with hot reload |
| `npm run build` | production build into `dist/` |
| `npm run check` | `svelte-check` (TypeScript and Svelte diagnostics, warnings fail) |
| `npm test` | Vitest unit and component tests |
| `npm run test:e2e` | builds `laganord`, starts it and runs the Playwright smoke test |

### API types

TypeScript types are generated with `openapi-typescript` from
`api/openapi.json` and are not hand-written or committed. The snapshot must
match what the server produces: `WebConsoleTests.TheOpenApiSnapshotOfTheWebConsoleMatchesTheServer`
in `tests/Laganor.Server.Tests` fails when it differs. After changing the API,
regenerate it and commit the file:

```sh
LAGANOR_UPDATE_OPENAPI_SNAPSHOT=1 dotnet test --project tests/Laganor.Server.Tests -c Release -- --filter-method "*TheOpenApiSnapshotOfTheWebConsoleMatchesTheServer"
```

## Languages

- Every UI string is in `src/i18n/en.json` and `src/i18n/tr.json`, flat keys,
  `{name}` placeholders, plural forms as `<key>.one` and `<key>.other`. Both
  files have the same keys and placeholders; `catalog.test.ts` enforces that,
  and also fails on keys the source asks for that do not exist and on keys no
  source refers to (dynamic keys are recognized by their literal prefix, for
  example `` t(`operation.kind.${kind}`) ``).
- `en.json` is ASCII (non-ASCII characters are written as `\u` escapes);
  `tr.json` is the one source file allowed to contain Turkish letters.
- Turkish is written naturally, not word for word, with one term per concept
  throughout: the Turkish values of `host.source`, `host.target`,
  `operation.kind.backup`, `operation.kind.restore`, `tree.encryptionKeys` and
  `key.escrow` in `tr.json` are the reference terms for source, storage target,
  backup, restore, encryption key and escrow copy.
- The language is chosen in the status bar (or in setup step 3) and stored in
  `localStorage` (`laganor.language`); without a stored choice, a browser
  language starting with `tr` selects Turkish, anything else English.
  `<html lang>` follows the choice. A signed-in user's choice is also stored on
  the server (`PUT /api/v1/auth/me/language`) and applied at every sign-in. Problem titles and overview messages come from the server in the
  language sent in `Accept-Language`.
- Timestamps are UTC in the form `2026-12-01 14:28:11Z` in IBM Plex Mono; byte
  sizes use binary units (`KiB`, `MiB`, ...) with the number format of the UI
  language.

## Themes

Dark is the default; light is selectable in the status bar and stored in
`localStorage` (`laganor.theme`). Tokens (`src/styles/app.css`):

| Token | Dark | Light | Use |
|---|---|---|---|
| `--bg` | `#1b1e23` | `#f4f5f7` | page background, inputs |
| `--p1` | `#22262c` | `#ffffff` | tree, boxes, dock |
| `--p2` | `#2a2f36` | `#eceef1` | box headings, table headings, hover |
| `--hd` | `#14171b` | `#e3e6ea` | top bar, status bar, dock tabs |
| `--ln` | `#3a414b` | `#c5cad1` | borders |
| `--ln2` | `#30363f` | `#d9dde2` | row separators |
| `--fg` | `#e8ebef` | `#1b1e23` | text |
| `--f2` | `#b3bac4` | `#454c56` | secondary text |
| `--f3` | `#929ba7` | `#5f6772` | labels, meta text |
| `--acc` | `#6cb0ff` | `#0b5cad` | links, focus, running, switch on |
| `--warn` | `#f2c14e` | `#8a6100` | warnings |
| `--bad` | `#ff7d6e` | `#b3261e` | failures |
| `--sel` | `#2f4a68` | `#d3e4f7` | selected tree row, checked segment |
| `--on-acc` | `#0d1b2a` | `#ffffff` | text on primary buttons |
| `--acc-hover` | `#a9d2ff` | `#084785` | link hover |

There is no green "ok" colour. Base font IBM Plex Sans 13px, IBM Plex Mono for
identifiers, paths, numbers and times, corner radius 2px, no gradients, shadows
or decorative icons. Shared component styles for later forms are in the same
stylesheet: `.f` (label and field grid), `.swl` and `input.sw` (switch drawn on
a real `<input type="checkbox" role="switch">`), `.seg` (segmented radio
group), `.wide`, `td.n`.

## Accessibility

Landmarks: banner (top bar), navigation (inventory tree, breadcrumb, tabs),
main (pane), a region for the dock, contentinfo (status bar), and a skip link.
The tree is an ARIA tree with roving `tabindex`: arrow keys move, right and left
expand, collapse and move between parent and child, Home and End jump, Enter
opens. The dock tabs are ARIA tabs with arrow-key navigation. The user menu is
an ARIA menu that closes with Escape. Focus is always visible, the language and
theme selectors are radio groups, `prefers-reduced-motion` turns off
transitions, and the token colours meet WCAG AA contrast on their backgrounds.

## Tests

- `npm run check`: type check of all TypeScript and Svelte files.
- `npm test` (Vitest, jsdom): message catalogs, API client (CSRF only on unsafe
  methods, `Accept-Language`, problem parsing, 401 and setup handling, ETag and
  paging helpers), the QR encoder, the wizard's step states, validation, API
  error mapping and recovery-sheet rows, router, tree building and tone rules from sample payloads,
  theme and language persistence and the pre-paint script, role-based
  visibility, display rules, formatting and the tree's keyboard behaviour,
  the jobs pane (schedule text in both languages, cron simplification, dirty
  tracking and save order, lane geometry, week sentences, zone conversion)
  the restore pane (UTC input and range, the suggested name, grouping of log
  steps, lane geometry, why the start is blocked)
  and the backup views: blockers and confirmations of *Back up now*, progress
  from events and snapshots, outcome wording, retention text, the restore
  point strip, the database list and the choice of storage targets.
- `npm run test:e2e` (Playwright, Chromium only): `scripts/e2e.mjs` builds
  `laganord`, starts it on a free loopback port with a temporary data directory
  and the `env` vault key protector (a random key in `LAGANOR_VAULT_KEY`),
  waits for `/healthz`, reads the setup token from `private/setup-token` and
  runs `e2e/smoke.spec.ts`. The browser context trusts the self-signed
  certificate for that run only. The script also starts three local SNTP test
  servers (synchronised, 42 seconds off, silent). The test runs the whole
  setup wizard: a wrong and the right token, a leaked and a good password, the
  administrator, Turkish and back, the time zone, the four clock states against
  the local servers (the first automatic clock request is answered by the test
  so that nothing reaches `pool.ntp.org`), a new key, export of the escrow file,
  the recovery sheet in print media, a reload that resumes at the escrow step,
  confirmation with the exported file, the network step left on loopback (the
  listen address is locked by the command line), *Finish setup*, the
  authenticator enrolment with a TOTP code computed in the test, the security
  page, sign-out and sign-in with the second step, the theme and a deep link,
  then *Add a source*: cancel with confirmation, a failing connection, and, when
  Docker is available, a SQL Server container (with the staging folder mounted)
  and a PostgreSQL container started by `scripts/e2e.mjs`: test connection,
  databases, staging scenario, a failing staging check with its fix panel, the
  passing checks, acknowledgement and *Save and enable*; after the storage
  targets, the backup of the PostgreSQL source: the first-use state, choosing
  only the folder target (with the refusal of an empty choice), *Back up now*
  and its progress, the completed run on the Summary, Backups and run pages
  and on the target page, a failing run (the target folder replaced by a
  file) with its reason and technical detail, and a cancelled run, after which
  the staging folder holds no file; then the Jobs tab of the SQL Server source:
  first use, adding a differential and a log job, a refused time, the
  objective, saving, running full, differential and log from the pane, pause
  and resume, the leave confirmation, discarding and deleting a job; then restores: a point-in-time restore of the
  SQL Server `Billing` database into a new database (rows checked with
  `sqlcmd`), a refused time, a drill, the replace confirmation, a PostgreSQL
  restore into a new database (rows checked with `psql`), a restore cancelled
  while `pg_restore` runs (database removed, staging empty) and the restores
  list. The PostgreSQL container's `warehouse`
  database gets a table of 1.5 million rows so that a run lasts long enough to
  be cancelled. With
  `LAGANOR_E2E_SCREENSHOTS` set it also renders recorded fix plans of other
  scenarios for review. `LAGANOR_E2E_DATABASES=0` skips the containers;
  `LAGANOR_TEST_POSTGRESQL_TOOLS` puts the PostgreSQL client tools on the path of
  `laganord`.
  It fails on any console error or warning (except the logged 4xx answers the
  test provokes on purpose) and on any Content-Security-Policy violation.
  `LAGANOR_E2E_SCREENSHOTS=<dir>` saves screenshots of every step, dark/English
  and light/Turkish. The script stops the server and the SNTP servers and
  removes the data directory afterwards. `LAGANOR_E2E_SKIP_BUILD=1` skips the
  build.
- `.NET` (`tests/Laganor.Server.Tests/WebConsoleTests.cs`): embedding, caching
  headers, deep links, API and health paths never falling back to HTML, setup
  state, `304` revalidation, `GET`/`HEAD` only, the Content-Security-Policy and
  the OpenAPI snapshot.

## Repository rules for web code

No comments in TypeScript, Svelte, CSS, JavaScript or HTML files:
`.github/scripts/check-repository-rules.sh` refuses `//`, `/*` and `<!--` in
them. Strings that need `//` (URLs) are built from parts. All files are ASCII
except `src/i18n/tr.json`.
