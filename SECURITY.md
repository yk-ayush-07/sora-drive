# Security Policy

## Supported Versions

| Version | Supported |
| :--- | :--- |
| `2.1.x` | Yes |
| `2.0.x` | Security fixes only |
| `< 2.0.0` | No |

## Reporting a Vulnerability

Please **do not** open a public GitHub issue for security vulnerabilities, exposed credentials, or exploit details.

Report security issues privately via GitHub Security Advisories (`Security` -> `Report a vulnerability` on the repository) or contact the repository maintainer directly. Include:

- Affected component (`.NET` assembly, `rust/sora-engine` module, or installer).
- Reproduction steps or proof of concept.
- Potential impact and any suggested remediation.

## Security Architecture Highlights

- **Encryption at Rest & In Transit**:
  - `SORAENC1` seekable chunked AES-256-GCM (`4 MiB` chunks) with Argon2id key derivation and 24-word BIP39 recovery phrases.
  - Local cache blocks (`SoraDrive.Cache` and `rust/sora-engine`) support authenticated encryption at rest (`SENC`) with tamper detection and automatic corrupt-block purging.
  - All cloud provider transports and update checks enforce HTTPS/TLS.
- **Local Credential Protection**:
  - OAuth tokens, refresh tokens, and client secrets are encrypted at rest via Windows **DPAPI** (`CurrentUser` scope).
  - External Google Cloud service-account JSON paths are referenced at runtime and never embedded in binaries or configuration templates.
  - Log output passes through `LogRedaction` to strip bearer tokens, secrets, and query credentials before writing to size-rotated `app.log`.
- **IPC & Update Hardening**:
  - Named-pipe IPC (`SingleInstancePipe` and `sora-engine` pipe) is restricted to the current Windows user SID.
  - `UpdateChecker` rejects non-HTTPS manifest/installer URLs and requires a valid SHA-256 checksum before launching any downloaded installer.
