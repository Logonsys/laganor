# Contributing to Laganor

## Before you start

- Report security issues privately as described in [SECURITY.md](SECURITY.md), never in an issue.
- For a bug, open an issue with the bug report form.
- For a new feature or a larger change, open an issue first and wait for agreement before you write code.
- For questions about using Laganor, see the [documentation](https://laganor.com/docs/). Commercial support is available from Logonsys: info@logonsys.com.

## Contributor License Agreement

Laganor is available under the AGPL and under a commercial licence. For that, every contributor signs the [Contributor License Agreement](CLA.md) once. You keep the copyright in your work. Your first pull request asks you to sign; it cannot be merged until you do.

## Setup

- The .NET SDK pinned in `global.json`
- Node.js from `src/Laganor.Web/.nvmrc`
- Docker, for the integration and end-to-end tests
- PostgreSQL 19 client tools on `PATH`, for the end-to-end test

`dotnet build` also builds the web console.

## Rules

- Everything in the repository is in English: code, messages, documentation and commit messages.
- Files are ASCII only. Turkish text goes only in `*.tr.resx` and `src/Laganor.Web/src/i18n/tr.json`.
- Every text a user sees has an English and a Turkish version.
- C# and web console sources contain no `//`, `/*` or `<!--`, so no comments.
- Code under `src` reads the time from `TimeProvider`, never from `DateTime.Now`, `DateTime.UtcNow` or their `DateTimeOffset` forms.
- New dependencies have a permissive licence such as MIT, Apache-2.0 or BSD. No GPL, LGPL or AGPL, so that the commercial licence stays possible.
- Every change in behaviour comes with tests. Integration and end-to-end tests come first; unit tests only for logic that makes decisions.

## Checks

Run these from the repository root before you open a pull request:

```sh
dotnet build Laganor.slnx -c Release
dotnet test --solution Laganor.slnx -c Release --no-build
dotnet format whitespace Laganor.slnx --verify-no-changes
git add -A
bash .github/scripts/check-repository-rules.sh
```

The rules script sees only files that git knows about, so stage new files first.

For changes to the web console, also run these in `src/Laganor.Web`:

```sh
npm ci
npm run check
npm test
npm run test:e2e
```

## Pull requests

- One topic per pull request, based on `master`.
- Commit messages are one short sentence in the imperative, such as "Fix the retention count for log backups".
- Update the specifications in `docs/` when you change what they describe. The user documentation at laganor.com is kept separately; describe the needed change in the pull request.
- CI runs on a pull request after a maintainer adds the `run-ci` label.

## Code of conduct

Everyone who takes part follows the [code of conduct](CODE_OF_CONDUCT.md).
