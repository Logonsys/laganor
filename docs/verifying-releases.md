# Verifying a Laganor release

Every release is built by the workflow `.github/workflows/release.yml` from a
`vX.Y.Z` tag of `github.com/logonsys/laganor`, without a person or a long-lived
key in between. Before installing a downloaded file or pulling the image, check
that it is exactly what that workflow built. A file that fails any of these
checks must not be installed; report it to `security@logonsys.com`.

## What a release contains

| File | Purpose |
|---|---|
| `laganor_<version>_amd64.deb`, `laganor_<version>_arm64.deb` | Debian and Ubuntu packages |
| `laganor-<version>-1.x86_64.rpm`, `laganor-<version>-1.aarch64.rpm` | RHEL, AlmaLinux, Rocky Linux and Fedora packages |
| `laganor-<version>-win-x64.msi` | Windows installer |
| `laganor-<version>-winget-manifests.tar.gz` | winget manifests of this version |
| `laganor-<version>.spdx.json` | software bill of materials (SPDX) of the files above |
| `SHA256SUMS` | SHA-256 of every file of the release |
| `SHA256SUMS.sigstore.json` | Sigstore signature bundle of `SHA256SUMS` |
| `ghcr.io/logonsys/laganor:<version>` | container image for `linux/amd64` and `linux/arm64`, signed, with SBOM and provenance attached |

The Windows installer is not Authenticode-signed yet; the signed checksum list
below is what vouches for it. The deb and rpm packages are additionally
GPG-signed once a package signing key is published at
`https://laganor.com/packages/laganor.asc`.

## 1. The checksum list was signed by the release workflow

Install [cosign](https://docs.sigstore.dev/cosign/system_config/installation/)
and run, in the folder with the downloads:

```sh
cosign verify-blob SHA256SUMS \
  --bundle SHA256SUMS.sigstore.json \
  --certificate-oidc-issuer https://token.actions.githubusercontent.com \
  --certificate-identity-regexp '^https://github\.com/logonsys/laganor/\.github/workflows/release\.yml@refs/tags/v'
```

`Verified OK` means the list was signed by the release workflow of the
`logonsys/laganor` repository running for a tag, and recorded in the public
Sigstore transparency log. Nothing else can produce that signature: there is no
private key to steal.

## 2. Your files match the list

```sh
sha256sum --check --ignore-missing SHA256SUMS
```

On Windows:

```powershell
$expected = (Select-String -Path SHA256SUMS -Pattern 'laganor-.*-win-x64\.msi').Line.Split(' ')[0]
(Get-FileHash -Algorithm SHA256 laganor-<version>-win-x64.msi).Hash -eq $expected.ToUpperInvariant()
```

Every downloaded file must be reported `OK` (or `True`).

## 3. The build provenance (optional, needs the GitHub CLI)

Each file and the image carry a GitHub build provenance attestation that names
the repository, the workflow, the commit and the runner:

```sh
gh attestation verify laganor-<version>-win-x64.msi --repo logonsys/laganor
gh attestation verify oci://ghcr.io/logonsys/laganor:<version> --repo logonsys/laganor
```

## 4. The container image

```sh
cosign verify ghcr.io/logonsys/laganor:<version> \
  --certificate-oidc-issuer https://token.actions.githubusercontent.com \
  --certificate-identity-regexp '^https://github\.com/logonsys/laganor/\.github/workflows/release\.yml@refs/tags/v'
```

Then run the image by the digest that command printed
(`ghcr.io/logonsys/laganor@sha256:...`), not by its tag, so that what runs is
what you verified. The SBOM and the provenance of the image can be read with
`docker buildx imagetools inspect ghcr.io/logonsys/laganor:<version> --format '{{ json .SBOM }}'`
and `'{{ json .Provenance }}'`.

## 5. Package signatures, once published

```sh
# rpm
sudo rpm --import https://laganor.com/packages/laganor.asc
rpm -K laganor-<version>-1.x86_64.rpm      # "digests signatures OK"
```

## How a release is made

1. `VersionPrefix` and `VersionSuffix` in `Directory.Build.props` hold the
   version, and `CHANGELOG.md` gets a section `## [<version>]`.
2. A maintainer pushes the tag `v<version>`. The workflow refuses a tag that
   does not match the version or has no changelog section.
3. The workflow builds and smoke-tests the image, then pushes it for both
   architectures with its SBOM and provenance, signs it and attests it; builds
   the deb and rpm packages for both architectures and the MSI, and installs
   each in clean Debian, Ubuntu, AlmaLinux, systemd and Windows Server
   environments; and only then writes the SBOM and `SHA256SUMS`, signs the list,
   attests every file and creates the GitHub release with the changelog
   section as its notes. A prerelease version (with a suffix) is marked as a
   prerelease and does not move the `latest` image tag.
4. A maintainer opens the pull request with the rendered winget manifests in
   `microsoft/winget-pkgs`.
