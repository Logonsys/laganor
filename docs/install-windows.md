# Installing Laganor on Windows

Laganor ships as an MSI for 64-bit Windows 10 1809 or later and Windows Server
2019 or later, built with the WiX Toolset 5 from `packaging/windows`. WiX 5 is
used deliberately: from version 6 on, using WiX in revenue-generating work
requires a paid maintenance fee, and Laganor's build depends on nothing that
must be paid for. The installer is not code-signed yet; verify the download
against the signed checksum list instead ([verifying-releases.md](verifying-releases.md)).

## Installing

```powershell
msiexec /i laganor-<version>-win-x64.msi /qn /l*v laganor-install.log
```

or double-click the MSI, or, once it is published, `winget install Logonsys.Laganor`.

The installer:

| What | Where or how |
|---|---|
| the service `laganord` (self-contained, no .NET runtime needed) | `C:\Program Files\Laganor\server` |
| the command-line tool `laganor` | `C:\Program Files\Laganor\cli`, added to the system `PATH` |
| the Windows service | name `laganord`, display name *Laganor*, automatic (delayed) start, restarted after a failure (twice, after one minute), runs as the virtual account `NT SERVICE\laganord` |
| the data directory | `%ProgramData%\Laganor`, prepared by `laganor local prepare-service --account "NT SERVICE\laganord"` while installing |
| the service account in the bootstrap configuration | `LAGANOR_SECRETS__PRIVATEDIRECTORYACCOUNTS__0`, as a machine environment variable (for the command-line tool) and in the service's own environment |

The virtual account has no password and no rights beyond what Windows gives
every service; on the network it acts as the computer account (`DOMAIN\HOST$`),
which is what SQL Server sees with integrated sign-in. `private\` is locked to
SYSTEM, the Administrators group and `NT SERVICE\laganord`; `staging\` also
grants the service account full control. The vault key is protected with DPAPI
in machine scope ([secret-vault.md](secret-vault.md), section 4.1).

The service starts right after the installation. Laganor listens on
`localhost:8443` until you change the network settings. The one-time setup token
is shown, in an elevated prompt, by:

```powershell
laganor local setup-token
```

## Upgrading and removing

A newer MSI replaces the older one (major upgrade) and restarts the service;
database migrations run at start-up after a safety copy. A downgrade is refused.
Removing Laganor (Apps and features, or `msiexec /x`) stops and deletes the
service and the programs and keeps `%ProgramData%\Laganor` with the database, the
vault and the logs.

## Building and testing

```powershell
./packaging/windows/build-msi.ps1 -Version 1.0.0
./packaging/windows/install-test.ps1 -Msi artifacts/packages/laganor-1.0.0-win-x64.msi
```

`build-msi.ps1` publishes both programs self-contained for `win-x64` and builds
the MSI with the Windows Installer validation (ICE) checks as errors, except
ICE60, which only concerns fonts and language-specific files and is raised by
two versioned .NET runtime files without a language. `install-test.ps1`
installs the MSI silently, checks the service account, the delayed start, the
recovery actions, that `/healthz` answers, that `laganord` and `laganor` report
the same version, that the setup token can be shown, the DPAPI-protected vault,
the permissions of `private\` and `staging\`, a restart, and that removal keeps
the data. CI runs both on a clean Windows Server 2025 runner; run the test only
on a disposable machine, because it installs and removes the service.

## winget

`packaging/windows/winget` holds the manifests of `Logonsys.Laganor`;
`render.ps1 -Version <v> -Msi <msi> -OutputDirectory <dir>` fills in the version,
the SHA-256 of the MSI and its product code. The release pipeline renders them
and `winget validate` checks them; submitting them to the `winget-pkgs`
repository is a pull request a maintainer opens for each release.
