# Command-line tool

`laganor` is the command-line tool of Laganor. It does three kinds of work:

- **With a server**: every operation of the [REST API](api.md) is a command
  `laganor <group> <action>`. The tool is a client of the API like the web
  console; it holds no state of its own beyond the sign-in.
- **Without a server, on files**: `inspect` and `decrypt` read an encrypted
  backup with its key or escrow ([encryption-format.md](encryption-format.md)).
- **Without a server, on this machine**: `laganor local ...` works on the data
  directory or the operating system of the Laganor machine, for recovery and
  for steps that need more rights than the service has.

Every command takes `--lang en|tr` (or `LAGANOR_LANG`) and `--help`. Run
`laganor` for the groups, `laganor <group>` for its actions and
`laganor <group> <action> --help` for the arguments, options, body fields and
exit codes of one command.

## 1. Signing in

```sh
laganor login --server https://backup-01.corp.example:8443
laganor login --server https://backup-01.corp.example:8443 --user admin
```

The first form signs in with an [API token](identity-and-access.md): the
token is asked for without echo, or read from `--token-file`. The second signs
in with a password (and the authenticator code, or a recovery code with
`--recovery-code`) and keeps the session. A session is needed for the few
operations the server allows only to a person (creating API tokens, exporting
an escrow, the authenticator, changing your password, changing the network
settings, applying a staging fix from the server); everything else works with
a token, which is the right choice for scripts.

The sign-in is checked with the server (`GET /auth/me`) and stored as a
profile: `--profile <name>` (default `default`, or `LAGANOR_PROFILE`).
`laganor profiles` lists them, `laganor profiles use <name>` chooses the
default, `laganor status` shows the server, user and role, `laganor logout`
ends a session and removes the profile.

Where the sign-in is kept:

| | Settings (server, CA file, user, role) | Token or session |
|---|---|---|
| Windows | `%APPDATA%\laganor\profiles.json` | `%APPDATA%\laganor\profile-<name>.credential`, protected with DPAPI for the current user |
| Linux, macOS | `~/.config/laganor/profiles.json` | `~/.config/laganor/profile-<name>.credential`, mode 0600 in a folder created as 0700; a file others can read is refused |

`LAGANOR_CLI_HOME` moves both. Scripts that should store nothing set
`LAGANOR_SERVER` and `LAGANOR_TOKEN_FILE` (or `LAGANOR_TOKEN`); with
`LAGANOR_SERVER` alone, only the operations open without sign-in work (setup,
health). Tokens, passwords, passphrases and codes are never accepted as
command-line values: they are asked for, or read from a file.

### TLS

Addresses use https. Plain http is accepted only for an address on the same
machine. A server with an internal certificate authority or its own
self-signed certificate is trusted with `--ca-file <pem>` (or
`LAGANOR_CA_FILE`); the certificate must still name the host in the address.

## 2. Commands for the API

The positional arguments are the identifiers in the path
(`laganor jobs run <source> <job>`), query parameters are options
(`laganor catalog list --source-id erp --limit 20`).

**Bodies.** `--body <file>` or `--body -` (standard input) sends JSON;
`--set <field>=<value>` sets one field, nested fields with dots
(`--set connection.port=5432`). The value is taken as the type the API
describes for that field: text stays text, numbers and `true`/`false` become
JSON. Fields that hold a secret (`password`, `passphrase`, `token`, `code`,
`recoveryCode`, everything under `secrets`, and similar) are refused by
`--set`; `--secret <field>` asks for the value without echo and
`--secret <field>=<file>` reads it from a file.

**Versions.** Changes to versioned objects need `If-Match`
([api.md](api.md#optimistic-concurrency)). `--if-match <etag>` sends a version
the caller read before and fails with exit code 25 if the object changed.
Without it, the tool reads the current version and uses it: the change then
applies to whatever the object is at that moment.

**Output.** Lists print as a table of their plain fields, everything else as
indented JSON; `--json` prints the JSON as the server sent it. A file the
server sends is written with `--output-file <file>` (`--force` replaces an
existing file); text such as `laganor system metrics` goes to standard output.

**Long operations.** Commands that start an operation (backups, restores,
restore drills (`laganor sources drill <source>`), checks, copies, downloads,
retention) print it and return. With `--wait` the
tool follows it, writes progress to standard error and ends with an exit code
that tells the real result: 0 succeeded, 19 completed with errors, 20 failed,
21 cancelled. Ctrl+C stops waiting, not the operation
(`laganor operations cancel <id>` cancels it).

**Errors.** The server's problem details are shown in the chosen language with
their `code`. The exit code follows the HTTP status: 22 not signed in, 23 not
allowed (including an operation that needs a password session), 24 not found,
25 conflict or version, 26 server unreachable, 27 invalid request, 28 server
error, 29 too many requests.

The command catalog (`CliOperations`) is checked by tests against the API
description that is embedded in the tool: every API operation is a command,
or is covered by `login`, `logout` or `local staging apply`, or is one of the
two browser redirects of single sign-on, and every command, group and option
has English and Turkish text. People who sign in with single sign-on use an
API token with the tool.

## 3. Local commands

| Command | Does |
|---|---|
| `laganor local setup-token [--regenerate]` | shows or replaces the setup token of a server that is not set up |
| `laganor local reset-password --user <name>` | sets a new password with the server stopped |
| `laganor local reset-second-factor --user <name>` | removes the authenticator of a user with the server stopped |
| `laganor local network (show \| reset)` | shows or removes `private/network.json` |
| `laganor local catalog rebuild --target <id>` | rebuilds the catalog of a storage target from its manifests without the server |
| `laganor local staging apply --draft <id> [--yes]` | applies the staging folder fix of a source draft on this machine |
| `laganor local sso disable` | switches single sign-on off without the server, so that passwords work again |

The data directory commands open `LAGANOR_HOME` (or the default) directly and
must run as the service account or an administrator; they refuse to run while
they cannot open the vault and the database.

### Applying a staging fix

When SQL Server writes its backups into a folder that Laganor reads, that
folder has to be shared and permitted (the staging step of the console,
[web-ui.md](web-ui.md)). The server can apply the fix itself only
when its account may share folders, which a low-privilege service account
should not. `laganor local staging apply` lets an administrator apply it with
their own rights instead:

1. It must run on the machine of the Laganor server; the host name the server
   reports must be this machine's.
2. It reads the plan of the draft from `GET /source-drafts/{id}/staging-fix`
   as structured steps (kind, path, account, share name), never as command
   lines, validates every step with the same rules the server uses, and builds
   the commands on this machine.
3. It prints the commands and how to undo them and runs them only after the
   administrator types *yes* (or with `--yes`).
4. It reports what was done to `POST /source-drafts/{id}/staging-fix/report`;
   the server checks that every reported command belongs to its current plan,
   writes the audit record `source.staging-fix-applied` with
   `appliedBy: cli`, and on success uses the suggested paths for the draft.

A compromised server can therefore only ask for steps of the known kinds on
names and paths that pass validation, and the administrator sees each command
before it runs.
