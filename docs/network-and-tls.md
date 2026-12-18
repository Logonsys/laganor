# Network and TLS

This document describes how `laganord` listens, how it protects the connection,
how it works behind a reverse proxy and which HTTP hardening it applies. All
settings named here are bootstrap settings (see
[configuration.md](configuration.md)): they come from `laganor.json` in the
data directory root, `LAGANOR_` environment variables, the command line or the
network file that the web console writes (`private/network.json`, see
[Changing the address from the console](#changing-the-address-from-the-console)),
and never from the database.

## Listen addresses

`Server:Listen` is a list of `host:port` entries:

| Host | Meaning |
|---|---|
| `localhost` | IPv4 and IPv6 loopback (an unavailable IPv6 stack is tolerated) |
| `127.0.0.1`, `[::1]` | one loopback address |
| `*`, `0.0.0.0`, `[::]` | every interface |
| an IP address, IPv6 in brackets | that interface |

Host names other than `localhost` are rejected (`server.listen-address-invalid`)
so that the bound interface never depends on name resolution. Port `0` binds a
free port, which is only useful for tests.

**The default is `localhost:8443`: Laganor is reachable from this machine
only.** Any other address must be listed explicitly. When at least one listen
address is not a loopback address, start-up logs a warning and appends an audit
record `server.network-exposed` with the exposed addresses, the TLS mode and the
number of trusted proxies, so that exposing the server is always visible after
the fact.

On Windows a new installation may get another port when 8443 is taken or
`PORT` names one; the MSI writes it to `private/network.json` with
`laganor local prepare-service --port N` ([install-windows.md](install-windows.md)).
At start-up and after every change of the address the service writes the
console's address to `console.url` in the data directory, an Internet shortcut
every local user may read, which the Windows Start menu and installer open. A
failure to write it is logged as a warning and changes nothing else.

## TLS modes

`Server:Tls:Mode` selects one of three modes.

### `self-signed` (default)

On first start Laganor creates an ECDSA P-256 certificate (`CN=Laganor`, valid
for 397 days, server authentication only). Its subject alternative names are
`localhost`, `127.0.0.1`, `::1`, every IP address in `Server:Listen` and either
the names in `Server:Tls:HostNames` or, if that list is empty, the machine
name. The certificate is regenerated at start-up when it is missing, expires
within 30 days, or when its names no longer match the configuration.

**Key storage.** The private key and the certificate are stored together as one
secret, `tls-self-signed`, in the secret vault
([secret-vault.md](secret-vault.md)). No key file is written to disk. This
follows the rule that every runtime secret lives in the vault: the key is
encrypted at rest under the vault key, it is covered by the same protector
(DPAPI, key file, environment or systemd credential) and the same permission
model as every other secret, it is included in vault key rotation, and a copied
data directory without the vault key does not reveal it. A PEM file protected
only by file permissions would have been simpler to replace by hand, but it
would be the one secret outside the vault.

When the certificate is loaded, Laganor logs its SHA-256 fingerprint
(`AB:CD:...`, 32 colon-separated bytes) and reports it in the system
information (`GET /api/v1/system/info`, `network.certificate.fingerprintSha256`).
Compare that fingerprint with the one your browser or `openssl` shows before
trusting the certificate:

```sh
openssl s_client -connect 127.0.0.1:8443 </dev/null 2>/dev/null \
  | openssl x509 -noout -fingerprint -sha256
```

### `provided`

Laganor serves a certificate that you manage:

| Key | Meaning |
|---|---|
| `Server:Tls:CertificatePath` | PEM certificate (optionally followed by intermediate certificates), or a PKCS#12 file with the extension `.pfx` or `.p12` |
| `Server:Tls:KeyPath` | PEM private key; optional when the certificate PEM contains the key; ignored for PKCS#12 |
| `Server:Tls:PasswordFile` | file whose content is the password of an encrypted PEM key or of the PKCS#12 file; one trailing line break is ignored |

Passwords are never accepted as configuration values. Make the key and the
password file readable only by the service account.

A missing or unreadable file stops start-up with exit code 8
(`server.tls-certificate-missing`); an invalid, key-less or expired certificate
with `server.tls-certificate-invalid`. Laganor checks the files every 30 seconds
and **reloads them without a restart** when their content changes. A reload
that fails (half-written file, wrong key, expired certificate) is logged as an
error and the previous certificate stays in use, so a broken renewal never
takes the server offline.

### `none`

Plain HTTP. **Permitted only when every listen address is a loopback address,
or when `Server:Proxy` lists at least one trusted proxy address or network.**
Otherwise start-up stops with exit code 2 (`server.tls-none-not-allowed`). Use
it only with a reverse proxy on the same machine or a trusted network segment
that terminates TLS.

### Protocol settings

TLS 1.2 and TLS 1.3 only; cipher suites are the operating system's defaults
(Schannel on Windows, OpenSSL on Linux). HTTP/1.1 and HTTP/2 are negotiated with
ALPN. Client certificates are not requested. The handshake must complete within
10 seconds.

## Replacing the self-signed certificate

1. Obtain a certificate for the host name clients use, for example from your
   internal CA or ACME.
2. Copy it to a directory readable only by the service account, for example
   `/etc/laganor/tls/` or `C:\ProgramData\LaganorTls\`.
3. Switch the mode in `laganor.json` and restart once:

   ```json
   {
     "Server": {
       "Listen": [ "0.0.0.0:8443" ],
       "Tls": {
         "Mode": "provided",
         "CertificatePath": "/etc/laganor/tls/fullchain.pem",
         "KeyPath": "/etc/laganor/tls/privkey.pem"
       }
     }
   }
   ```

4. Later renewals only replace the files; Laganor picks them up within 30
   seconds.

The `tls-self-signed` vault secret stays unused; it is regenerated if you ever
switch back.

## Reverse proxy

Behind a reverse proxy, Laganor must learn the real client address (for audit
records and rate limiting) and whether the client used HTTPS (for HSTS). It
reads `X-Forwarded-For` and `X-Forwarded-Proto` **only when the connection comes
from an address in `Server:Proxy:KnownProxies` or a network in
`Server:Proxy:KnownNetworks`**. The defaults of ASP.NET Core, which trust
loopback, are cleared: without configuration no forwarded header is honoured,
not even from `127.0.0.1`, so a local process cannot spoof its address. Chains
of proxies are unwound from the right as long as each hop is trusted.
`X-Forwarded-Host` is never used.

Example with nginx terminating TLS on the same machine:

```json
{
  "Server": {
    "Listen": [ "127.0.0.1:8080" ],
    "Tls": { "Mode": "none" },
    "Proxy": { "KnownProxies": [ "127.0.0.1" ] }
  }
}
```

```nginx
server {
    listen 443 ssl http2;
    server_name backup.example.com;
    ssl_certificate     /etc/ssl/backup.example.com/fullchain.pem;
    ssl_certificate_key /etc/ssl/backup.example.com/privkey.pem;
    add_header Strict-Transport-Security "max-age=31536000" always;
    client_max_body_size 1m;

    location / {
        proxy_pass http://127.0.0.1:8080;
        proxy_set_header Host $host;
        proxy_set_header X-Forwarded-For $remote_addr;
        proxy_set_header X-Forwarded-Proto $scheme;
    }
}
```

Set `X-Forwarded-For` to the client address (`$remote_addr`), not to
`$proxy_add_x_forwarded_for`, unless every proxy in front of nginx is listed as
trusted too. When the proxy runs on another host, list its address or network
and keep `Tls:Mode` at `self-signed` or `provided` if the network between the
two is not trusted.

## Changing the address from the console

The listen address, the certificate choice and the trusted proxies can be
changed from the web console (setup step 6, later from the system pages) or
with the API, without editing files:

| Method and path | Policy | Does |
|---|---|---|
| `GET /api/v1/system/network` | administer | the effective configuration: reach (`local`, `network`, `proxy`), address and port, certificate (`self-signed`, `provided`, `none`), certificate paths, trusted proxies, host names, the URL, the served certificate, the run mode, the file version as `ETag`, and per field its source |
| `POST /api/v1/system/network/preview` | administer, session | validates a proposal and returns the resulting URL, listen addresses and the SHA-256 fingerprint of the certificate that will be served |
| `PUT /api/v1/system/network` | administer, session, `If-Match` | validates, saves and applies the proposal; audited as `server.network-changed` with the old and new non-secret values |

**Where it is stored.** The console writes `private/network.json` (path built
by `AppPaths.NetworkConfigurationPath`, inside the hardened private
directory, written atomically with private permissions). It holds only the
keys `Server:Listen`, `Server:Tls:Mode`, `Server:Tls:HostNames`,
`Server:Tls:CertificatePath`, `Server:Tls:KeyPath`, `Server:Tls:PasswordFile`,
`Server:Proxy:KnownProxies` and `Server:Proxy:KnownNetworks`, plus a `Version`
number used for optimistic concurrency. It never holds a private key or a
password; with *My own certificate* the console takes paths to files on this
machine (the existing `provided` mode), and the self-signed certificate stays in
the vault secret `tls-self-signed`.

**Precedence, per field.** For each of the fields above the first source that
sets it wins: the command line of `laganord`, then `LAGANOR_` environment
variables, then `laganor.json`, then `private/network.json`, then the
default. List fields are taken as a whole from one source. A field set on the
command line, in the environment or in `laganor.json` is **locked**: the API
reports its source (`environment` or `bootstrap-file`), ignores proposals for
it and does not write it to the file; the console shows such controls
disabled with the reason. Empty environment values count as unset.

**Validation.** A proposal is refused with field errors when the address does
not parse (`server.listen-address-invalid`), does not belong to this machine
and is not a wildcard (`server.address-not-local`), the port is in use by
another program and not by Laganor (`server.port-in-use`), *only from this
machine* is combined with a non-loopback address or *from the network* with a
loopback address (`api.value-not-allowed`), the reverse-proxy choice has no
trusted proxy (`server.proxy-required`) or an invalid one
(`server.proxy-address-invalid`), plain HTTP is asked for (the console offers
only the two certificate choices; `server.tls-none-not-allowed` from the
existing rule), or the provided certificate files are missing, cannot be
loaded or do not match (`server.tls-certificate-missing`,
`server.tls-certificate-invalid`).

**Applying without a restart.** Kestrel's endpoints are defined through a
reloadable configuration (`NetworkRuntime`), and TLS is attached to every
endpoint by the same handshake callback as before. After a successful `PUT`
the new certificate is activated at once, and when the listen addresses or the
TLS mode changed, Kestrel rebinds after the response has been sent: the old
endpoints stop accepting connections and the new ones are bound. The forwarded
headers configuration follows the new trusted proxies immediately. If a new
address cannot be bound within 10 seconds, Laganor restores the previous file
and configuration, rebinds the old endpoints and writes a failed
`server.network-changed`. The response contains `url`, the address where the
console is reachable afterwards, and `rebinding`; the console tells the
administrator to open that address and sign in again there (the session cookie
belongs to the old origin). Setup continues where it stopped.

**Lock-out recovery.** If the console cannot be reached after a change, run on
the server (same access model as `laganor local setup-token`):

```sh
laganor local network show    # print the settings stored by the console
laganor local network reset   # delete private/network.json, then restart laganord
```

`reset` writes `server.network-reset` with the actor
`local:<operating system user>`. After a restart `laganor.json`, the
environment and the defaults (`localhost:8443`, self-signed) apply again; on
Windows that includes a port the installer had chosen, which `reset` deletes
with the rest of `network.json`.

## HTTP hardening

| Measure | Setting |
|---|---|
| Server header | removed |
| Security headers on every response | `Content-Security-Policy: default-src 'self'; script-src 'self'; style-src 'self'; img-src 'self'; font-src 'self'; connect-src 'self'; object-src 'none'; base-uri 'none'; form-action 'self'; frame-ancestors 'none'`, `X-Content-Type-Options: nosniff`, `X-Frame-Options: DENY`, `Referrer-Policy: no-referrer`, `Cross-Origin-Opener-Policy: same-origin`, `Cross-Origin-Resource-Policy: same-origin`, `Permissions-Policy` denying camera, microphone, geolocation, payment and USB, `Cache-Control: no-store` unless the response sets its own (the web console files, see below) |
| HSTS | `Strict-Transport-Security: max-age=31536000` when the request used HTTPS (directly or, from a trusted proxy, via `X-Forwarded-Proto`) and the connection's local address is not a loopback address |
| Request body | at most 1 MiB |
| Request headers | at most 32 KiB in total, 64 headers, request line 8 KiB, received within 30 seconds |
| Keep-alive | connections idle for 2 minutes are closed |
| HTTP/2 | at most 100 concurrent streams per connection |

The content security policy covers the embedded web console
([web-ui.md](web-ui.md)): it allows no `unsafe-inline` or `unsafe-eval` for
scripts or styles and no `data:` URLs; the console loads its scripts, styles,
fonts and icon from its own origin and talks only to the same-origin API.

The web console's files are served to anyone, also in setup state and without
authentication: hashed files under `/assets/` with
`Cache-Control: public, max-age=31536000, immutable`, `index.html` and the
other root files with `Cache-Control: no-cache` and an `ETag`, so a new
release is picked up on the next page load. Any other `GET` or `HEAD` path
without a file extension answers `index.html`, so deep links work; paths under
`/api` and `/healthz` never do and keep their problem details answers.

## Error codes

| Code | Exit code | Meaning |
|---|---|---|
| `server.listen-address-invalid` | 2 | a `Server:Listen` entry is not `host:port` as described above |
| `server.tls-mode-invalid` | 2 | `Server:Tls:Mode` is not `self-signed`, `provided` or `none` |
| `server.tls-none-not-allowed` | 2 | plain HTTP on a non-loopback address without a trusted proxy |
| `server.proxy-address-invalid` | 2 | a proxy entry is not an IP address or CIDR network |
| `server.tls-certificate-missing` | 2 or 8 | `provided` without `CertificatePath` (2), or the files cannot be read (8) |
| `server.tls-certificate-invalid` | 8 | the certificate or key cannot be loaded, has no private key or has expired |
| `server.listen-failed` | 10 | a listen address is in use or cannot be bound |
| `server.address-not-local`, `server.port-in-use`, `server.proxy-required`, `server.value-locked` | - | field errors of `POST /api/v1/system/network/preview` and `PUT /api/v1/system/network` |
