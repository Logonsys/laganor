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
msiexec /i laganor-<version>-win-x64.msi /qn PORT=9443 /l*v laganor-install.log
```

or double-click the MSI, or, once it is published, `winget install Logonsys.Laganor`.

### The console's port

The console listens on port 8443 of `localhost` unless a new installation gets
another port. Before anything is installed, the MSI checks the port:

| Installation | 8443 (or the port in `PORT`) is free | it is taken |
|---|---|---|
| with the wizard (double-click) | no question | a page names the program holding it (for example `java.exe (process 4120)`, *Windows (HTTP.sys, used by IIS and other web services)* or *a reserved port range, often Hyper-V or Docker*) and offers the next free port, which you may change |
| silent, without `PORT` | the port is used | the next free port is taken; the log says *port 8443 is in use by ...; the console listens on port N instead* |
| silent, with `PORT=N` | port N is used | the installation stops before changing anything (exit code 1603); the log says *port N given with PORT is in use by ...* |

The port is written to the network settings (`private\network.json`) by
`laganor local prepare-service --port N`, and only when no address is set yet:
an upgrade, an existing `network.json`, `Server:Listen` in `laganor.json` or the
`LAGANOR_SERVER__LISTEN__0` environment variable keep their address, and `PORT`
changes nothing then. A data directory left by an earlier installation starts
from the port in its `console.url`: when that port is free, there is no question.
Change it later in the console's network settings or
with `laganor local network` ([network-and-tls.md](network-and-tls.md)).

### After the installation

The last page of the wizard says where the console is, as the started service
wrote it to `console.url`, and opens it when
*Open the Laganor console* stays ticked. The Start menu gets a *Laganor* folder
with:

- *Laganor console*, which opens `%ProgramData%\Laganor\console.url`. That
  Internet shortcut holds the address the service listens on: `prepare-service`
  creates it, lets `NT SERVICE\laganord` rewrite it, and the service rewrites it
  at every start and when the address changes in the console, so the shortcut
  follows a changed port or host name.
- *Laganor setup token*, which asks for administrator rights and shows the
  one-time token the console's first page asks for, with the console's address.

The installer:

| What | Where or how |
|---|---|
| the service `laganord` (self-contained, no .NET runtime needed) | `C:\Program Files\Laganor\server` |
| the command-line tool `laganor` | `C:\Program Files\Laganor\cli`, added to the system `PATH` |
| the Windows service | name `laganord`, display name *Laganor*, automatic (delayed) start, restarted after a failure (twice, after one minute), runs as the virtual account `NT SERVICE\laganord` |
| the data directory | `%ProgramData%\Laganor`, prepared by `laganor local prepare-service --account "NT SERVICE\laganord"` (with `--port N` for a port other than 8443) while installing |
| the Start menu | *Laganor*, *Laganor console* and *Laganor setup token* (`C:\Program Files\Laganor\cli\laganor-setup-token.cmd`) |
| the service account in the bootstrap configuration | `LAGANOR_SECRETS__PRIVATEDIRECTORYACCOUNTS__0`, as a machine environment variable (for the command-line tool) and in the service's own environment |

`prepare-service` refuses a `private\` folder owned by an account that is not
one of Laganor's (SYSTEM, the Administrators group, the service account), so that
nobody without administrator rights can create it beforehand and read the
secrets. A folder owned by a member of the local Administrators group, which
appears when `laganord` or `laganor` ran once without elevation, is given to the
Administrators group, with the files in it, and used. Any other owner stops the
installation: the installer shows the reason from `prepare-service`, and writes
its output to the installer log, instead of the bare error 1722. Remove the
folder, or give it to the Administrators group from an elevated prompt and
install again:

```powershell
icacls "C:\ProgramData\Laganor\private" /setowner *S-1-5-32-544 /t
```

The virtual account has no password and no rights beyond what Windows gives
every service; on the network it acts as the computer account (`DOMAIN\HOST$`),
which is what SQL Server sees with integrated sign-in. `private\` is locked to
SYSTEM, the Administrators group and `NT SERVICE\laganord`; `staging\` also
grants the service account full control. The vault key is protected with DPAPI
in machine scope ([secret-vault.md](secret-vault.md), section 4.1).

The service starts right after the installation. Laganor listens on
`localhost` at the port of the installation (8443 unless it was taken or `PORT`
named another) until you change the network settings. The one-time setup token
is shown by the Start menu's *Laganor setup token*, or in an elevated prompt by:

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
two versioned .NET runtime files without a language. `build-msi.ps1` also builds the
custom actions of `CustomActions/` (.NET Framework 4.7.2, which every supported
Windows has) that check the port. `install-test.ps1` first checks that a taken
`PORT` stops a silent installation, then installs the MSI silently while it holds
port 8443 itself and checks that the console took the next port, that
`console.url` points at it and the service account may rewrite it, the Start
menu shortcuts, the service account, the delayed start, the
recovery actions, that `/healthz` answers on the port taken, that `laganord` and `laganor` report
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
