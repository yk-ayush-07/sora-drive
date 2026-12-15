# Stage 1B — TEST 8: Security Audit

- **Date:** 2026-12-14
- **Scope:** dependency CVEs, release-artifact signing, version pinning, TLS/cert validation, transport schemes, secret hygiene, crypto/IPC/OAuth source review
- **Host:** Windows (win32), `dotnet` + `cargo` on PATH
- **Out of scope (per instruction):** `AppData\Local\Programs` inspection, binary rebuilds

## 1. Observed Evidence

### 1.1 NuGet vulnerability scan

Command: `dotnet list SoraDrive.sln package --vulnerable --include-transitive`

| Project | Result |
|---|---|
| SoraDrive.Crypto | no vulnerable packages |
| SoraDrive.SyncEngine | no vulnerable packages |
| SoraDrive.Service | no vulnerable packages |
| SoraDrive.UI | no vulnerable packages |
| SoraDrive.Crypto.Tests | no vulnerable packages |
| SoraDrive.SyncEngine.Tests | no vulnerable packages |
| SoraDrive.Cache.Tests | no vulnerable packages |
| SoraDrive.CloudProviders.Tests | no vulnerable packages |
| SoraDrive.Core.Tests | no vulnerable packages |
| SoraDrive.UI.Tests | no vulnerable packages |

Sources used: `https://api.nuget.org/v3/index.json`. **0 known-vulnerable direct or transitive packages.**

### 1.2 Authenticode signatures (`Get-AuthenticodeSignature`)

| Artifact | Status | Signer |
|---|---|---|
| `dist\SoraDriveSetup-1.0.0.exe` | `NotSigned` | — |
| `dist\SoraDrive-win-x64\SoraDrive.UI.exe` | `NotSigned` | — |
| `dist\SoraDrive-win-x64\sora-engine.exe` | `NotSigned` | — |
| `rust\target\release\sora-engine.exe` | `NotSigned` | — |

All four artifacts are present but **unsigned**. `signtool` is **NOT INSTALLED**, so only the PowerShell fallback check was possible.

### 1.3 Version pinning

Command scope: all `*.csproj`, `Directory.Build.props`, `Cargo.toml` (excluding `obj/`, `bin/`, `target/`).

| File:line | Match |
|---|---|
| `src/SoraDrive.SyncEngine/SoraDrive.SyncEngine.csproj:17` | `<PackageReference Include="Microsoft.Windows.CsWin32" Version="*" />` |

No `Cargo.toml` wildcard dependency ranges found. One floating NuGet version exists → non-reproducible restore and unbounded supply-chain drift.

### 1.4 Insecure TLS / certificate validation

Searched `src/` and `rust/` for `DangerousAcceptAnyServerCertificateValidator` and `danger_accept_invalid_certs`:

- **0 matches.** No certificate-validation bypasses present.

### 1.5 Plaintext `http://` URLs (non-localhost)

| Location | Assessment |
|---|---|
| `rust/sora-engine/src/cloud_storage/mod.rs:805` | Test-fixture mock server address (`http://{addr}`), test-only |
| `rust/sora-engine/src/cloud_storage/mod.rs:951` | Test mock `Location` header, test-only |
| `src/SoraDrive.CloudProviders/S3/S3CompatibleProvider.cs:21` | XML **namespace identifier** (not a transport URI) |
| `src/SoraDrive.Core/Services/UpdateChecker.cs:29` | Comment stating `http://` is rejected |
| `tests/.../HttpConnectionPoolTests.cs:64` | Test of unreachable addr `10.255.255.1` |
| `tests/.../S3AndOneDriveProviderTests.cs:28` | XML namespace fixture |
| `tests/.../SecurityRegressionTests.cs:100,143,154` | Negative tests asserting `http://` is refused |
| `tests/.../UpdateCheckerTests.cs:78` | Negative test for insecure download URL |

**No production plaintext-HTTP transport.** All hits are test fixtures, XML namespace identifiers, or rejection-path assertions.

### 1.6 `.gitignore` secret coverage

| Pattern | Present |
|---|---|
| `*service-account*.json` | YES |
| `credentials.json` | YES |
| `oauth-defaults.json` | YES |
| `secrets.json` | YES |
| `*.key` | YES |
| `*.pem` | YES |

`git ls-files` shows no tracked `service-account*`, `credentials.json`, `oauth-defaults.json`, or `secrets.json`.

### 1.7 Secret scanning

- **Prior observed git-history scan:** 7 commits scanned → 4 matches, all `client_secret` *parameter references* in `OAuthPkceLoopback.cs` (identifiers, not values).
- **Prior observed working tree:** 235 files scanned → **0 hardcoded API keys/tokens**.
- `gitleaks`: **NOT TESTED (not installed)**.

### 1.8 Tool availability

| Tool | Status |
|---|---|
| `cargo-audit` | NOT TESTED — not installed (Rust crate CVE surface unverified) |
| `gitleaks` | NOT TESTED — not installed |
| `signtool` | NOT TESTED — not installed (Authenticode checked via `Get-AuthenticodeSignature`) |

## 2. Source Review Findings

### 2.1 `rust/sora-engine/src/integrity/mod.rs` — SENC / DPAPI

- Layout `[SENC 4B][nonce 12B][tag 16B][ciphertext]`, AES-256-GCM, 32-byte key enforced (`senc_cipher` rejects any key length ≠ 32).
- Nonce is freshly random per `encrypt_senc` call (`rand::thread_rng().fill_bytes`); the deterministic-nonce variant is explicitly documented as test-vector-only.
- AAD = raw decoded content-hash bytes, so block swaps/truncation fail authentication.
- Decrypt validates length ≥ header, magic == `SENC`, then authenticates; every failure maps to `SoraError::Corruption` and the cache purges rather than using output. Fail-closed.
- DPAPI sealing is `CurrentUser` scope, matching the .NET `ProtectedData.Protect(..., CurrentUser)` calls, so sealed keys are interchangeable.
- **LOW:** `encrypt_senc_with_nonce` is `pub`; nonce reuse would be catastrophic if ever called in production. Consider `#[cfg(test)]`/feature-gating or `pub(crate)`.
- **LOW:** plaintext/key buffers are not explicitly zeroized (no `zeroize` on the GCM key path).

### 2.2 `rust/sora-engine/src/ipc/mod.rs` — named pipe

- DACL is SDDL `D:P(A;;GA;;;<current-user SID>)`, built from `OpenProcessToken`/`GetTokenInformation(TokenUser)`/`ConvertSidToStringSidW`. Protected (`P`) DACL grants GA to the current user SID only; no `Everyone`/`Authenticated Users` ACE.
- Pipe created via `CreateNamedPipeW` with the security attributes, byte mode, **1 instance** (sequential server).
- Inbound frame: 4-byte LE length read first, then `if len > MAX_FRAME_BYTES` rejected **before** allocation; `MAX_FRAME_BYTES = 64 KiB`. Client side mirrors the cap before send; response side has a 4 MiB sanity cap before `vec![0u8; len]`.
- **LOW (defense-in-depth):** access control relies solely on the pipe DACL; there is no per-connection `GetNamedPipeClientProcessId`/peer-SID or impersonation re-check. Adequate for same-user threat model, but peer identity is not re-verified after connect.

### 2.3 `src/SoraDrive.UI/SingleInstancePipe.cs` — command pipe

- `CreatePipeSecurity()` builds a `PipeSecurity` with `FullControl` **only** for `WindowsIdentity.GetCurrent().User`; the server uses `NamedPipeServerStreamAcl.Create(..., CreatePipeSecurity())` with 1 KiB buffers.
- Command allow-list: `ACTIVATE` plus path-carrying verbs (`pin`, `dehydrate`, `share`, `browser`, `dashboard`, `search`, …); unknown verbs rejected; path-carrying verbs require a non-empty path.
- Size cap `MaxCommandLength` (64 KiB) enforced cumulatively during read; oversized payloads are dropped (`return null`) rather than truncated and dispatched. Client refuses to send non-allow-listed commands.
- **LOW:** paths are passed through without canonicalization/root containment; low impact because only the same user SID can write to the pipe.

### 2.4 `src/SoraDrive.Core/Services/UpdateChecker.cs` — updates

- Manifest URL must be absolute **HTTPS**, else `null` (fail closed).
- Download URL must be absolute **HTTPS** and look like a direct `.exe`, else rejected.
- `expectedSha256` is **mandatory** — empty/whitespace throws `InvalidDataException` *before* any network read, so no unverified installer can be returned.
- Download streams through `IncrementalHash.CreateHash(SHA256)` and compares hex with the expected value (case-insensitive); mismatch throws and the file is not returned.
- **MEDIUM:** integrity anchors trust in the HTTPS manifest host *plus* a SHA-256 value from that same manifest. There is **no Authenticode signature verification** of the downloaded installer and no signature on the manifest, so a compromised manifest origin can supply both a malicious exe and its matching hash. Combined with the unsigned release artifacts (§1.2), there is no offline provenance check.

### 2.5 `src/SoraDrive.UI/LogRedaction.cs`

- `Redact` runs three ordered `GeneratedRegex` passes: `Bearer <tok>`, named secrets (`client_secret|access_token|refresh_token|…` with `:`/`=`), and generic `token|secret|password|authorization` assignments. Output is `…[REDACTED]`.
- `AppendRedactedLine` redacts **before** writing and rotates at 5 MiB to a single `.1` backup.
- **LOW:** patterns stop at whitespace (`\S+`), so multi-word/quoted secrets can leak a trailing fragment; `code=`/`client_id=` (OAuth authorization codes) are not covered. Log write failures are swallowed silently.

### 2.6 `src/SoraDrive.CloudProviders/GoogleDrive/GoogleOAuthPkceClient.cs`

- Auth/token endpoints are HTTPS constants (`accounts.google.com`, `oauth2.googleapis.com`).
- Default scopes: `https://www.googleapis.com/auth/drive openid email`, with `access_type=offline`, `prompt=consent`; PKCE flow delegated to `OAuthPkceLoopback.ExecuteInteractivePkceAsync` (not in the reviewed section).
- Token store (`FileTokenStore`): per-path `SemaphoreSlim`, JSON serialized, **DPAPI `CurrentUser` protected on Windows**, written atomically via `Guid`-suffixed `.tmp` then moved; load attempts `ProtectedData.Unprotect` and falls back to legacy **plaintext** JSON on `CryptographicException`.
- `client_secret` is an optional parameter threaded through, matching the prior history-scan matches (parameter names only, no values).
- **MEDIUM:** `auth/drive` is full-Drive read/write rather than least-privilege `drive.file`; over-broad consent for a sync client.
- **LOW/MEDIUM:** legacy plaintext token files remain readable and are silently accepted; no explicit `FileOptions`/ACL hardening on the temp token file (inherits directory ACL).

## 3. Prioritized Defects

| # | Severity | Defect |
|---|---|---|
| 1 | **HIGH** | All release artifacts unsigned (`Setup-1.0.0.exe`, `SoraDrive.UI.exe`, `sora-engine.exe`); no Authenticode provenance, no publisher identity, SmartScreen/AV friction. |
| 2 | **MEDIUM** | Update trust chain has no Authenticode/manifest signature check; SHA-256 is only as trustworthy as the HTTPS manifest origin. |
| 3 | **MEDIUM** | Floating dependency `Microsoft.Windows.CsWin32 Version="*"` → non-reproducible builds, uncontrolled upstream drift. |
| 4 | **MEDIUM** | Google OAuth requests full `auth/drive` scope instead of least-privilege `drive.file`. |
| 5 | **LOW** | `encrypt_senc_with_nonce` publicly callable; nonce reuse risk if misused. |
| 6 | **LOW** | IPC peer identity not re-verified after connect (DACL-only enforcement). |
| 7 | **LOW** | Log redaction misses multi-word secrets and OAuth `code=`/`client_id=`; silent write failures. |
| 8 | **LOW** | DPAPI keys/buffers not zeroized on drop; legacy plaintext token files accepted without warning. |
| 9 | **LOW** | UI command pipe paths not canonicalized/contained (same-user threat model limits impact). |

## 4. Verdicts

| Check | Verdict | Note |
|---|---|---|
| NuGet known-vulnerable packages (incl. transitive) | **PASS** | 10/10 projects clean |
| Rust crate CVEs (`cargo-audit`) | **NOT TESTED** | Tool not installed |
| Release artifact Authenticode signing | **FAIL** | 4/4 `NotSigned` |
| Version pinning (NuGet/Cargo wildcards) | **FAIL** | 1 floating `Version="*"` (`CsWin32`) |
| Cert-validation bypasses | **PASS** | 0 matches for both sinks |
| Production plaintext HTTP | **PASS** | All hits test fixtures / XML namespaces / rejection tests |
| `.gitignore` secret coverage | **PASS** | 6/6 patterns present, no secret files tracked |
| Hardcoded secrets (working tree) | **PASS** | 235 files, 0 keys/tokens (prior observed) |
| Secret scanning (`gitleaks`) | **NOT TESTED** | Tool not installed |
| SENC AEAD (nonce/AAD/tag/fail-closed) | **PASS** | Random 12B nonce, 32B key, content-hash AAD, Corruption on any failure (LOW notes) |
| DPAPI key sealing | **PASS** | `CurrentUser`, interoperable with .NET |
| Engine IPC pipe ACL + frame cap | **PASS** | Current-user-only SDDL DACL, 64 KiB pre-allocation cap (LOW: no peer re-check) |
| UI command pipe ACL + allow-list + cap | **PASS** | Current-user `PipeSecurity`, verb allow-list, 64 KiB drop-on-overflow |
| Update HTTPS + SHA-256 enforcement | **PARTIAL** | HTTPS and mandatory SHA-256 enforced; no Authenticode/manifest signature (MEDIUM) |
| Log redaction before write | **PASS** | Bearer/named/generic patterns + rotation (LOW gaps) |
| OAuth PKCE endpoints + token-at-rest DPAPI | **PARTIAL** | HTTPS endpoints + DPAPI store good; over-broad `auth/drive` scope, plaintext legacy fallback |

## 5. Recommended Follow-ups

1. Sign all release artifacts and the installer with a code-signing certificate; add `signtool verify /pa` (or `Get-AuthenticodeSignature` = `Valid`) as a release gate.
2. Pin `Microsoft.Windows.CsWin32` to an exact version; add a CI check rejecting `Version="*"`.
3. Verify downloaded installers against a pinned Authenticode publisher thumbprint in addition to SHA-256; consider signing the update manifest.
4. Narrow Google scopes to `drive.file` (+ `openid email`) unless full-Drive access is a documented requirement.
5. Gate `encrypt_senc_with_nonce` behind `#[cfg(test)]`; add `zeroize` for key/plaintext buffers.
6. Install `cargo-audit` and `gitleaks` and re-run to close the two `NOT TESTED` gaps.
