# Sora Drive — Security & Dependency Vulnerability Audit Report

- **Date:** 2026-12-14
- **Scope:** Production Readiness Steps 4 & 5 — vulnerability scan, secret-pattern scan, and verification of implemented security fixes against `docs/QA_GAP_AUDIT.md` findings F-1…F-9.
- **Method:** `dotnet list … package --vulnerable --include-transitive` (solution + `Core`/`Cache`/`CloudProviders` individually); ASCII + UTF-16LE high-confidence secret-pattern scan over `src/`, `tests/`, `dist/SoraDrive-win-x64/` (165 files, `bin/`/`obj/` excluded); source inspection of the fixes named below. No secret values were printed during this audit (presence/shape checks and synthetic-fixture identification only).
- **Environment:** `$env:PATH` prepended with `$env:LocalAppData\Microsoft\dotnet` (`dotnet 8.0.428`); `SoraDrive.UI` stopped before and after (`Get-Process SoraDrive.UI` count `0`).

## 1. NuGet vulnerability scan — clean

Command:

```powershell
dotnet list SoraDrive.sln package --vulnerable --include-transitive
```

Exact result (source `https://api.nuget.org/v3/index.json`): every solution project reports no vulnerable packages — `SoraDrive.Crypto`, `SoraDrive.SyncEngine`, `SoraDrive.Service`, `SoraDrive.UI`, `SoraDrive.Crypto.Tests`, `SoraDrive.SyncEngine.Tests`, `SoraDrive.Cache.Tests`, `SoraDrive.CloudProviders.Tests`, `SoraDrive.Core.Tests`, `SoraDrive.UI.Tests` — each: *"has no vulnerable packages given the current sources."*

Per-project checks (required because `Core`/`Cache`/`CloudProviders` are compiled transitively and are not solution projects in `SoraDrive.sln`):

```powershell
dotnet list src/SoraDrive.Core/SoraDrive.Core.csproj package --vulnerable --include-transitive
dotnet list src/SoraDrive.Cache/SoraDrive.Cache.csproj package --vulnerable --include-transitive
dotnet list src/SoraDrive.CloudProviders/SoraDrive.CloudProviders.csproj package --vulnerable --include-transitive
```

Exact result: `SoraDrive.Core`, `SoraDrive.Cache`, and `SoraDrive.CloudProviders` each report *"has no vulnerable packages given the current sources."*

Caveats: point-in-time result against the nuget.org advisory source with `--include-transitive`; `tools/SoraDrive.Benchmarks` is outside the solution and was not part of the requested command. Reproducibility note: `Microsoft.Windows.CsWin32` is still referenced as `Version="*"` in `src/SoraDrive.SyncEngine/SoraDrive.SyncEngine.csproj` (QA_GAP_AUDIT §2.1). The advisory result is clean, but the floating generator version should be pinned for reproducible builds.

## 2. Secret-pattern scan (ASCII + UTF-16LE) — no real secrets found

Scan covered `src/`, `tests/`, and `dist/SoraDrive-win-x64/` (165 files). Patterns: private-key headers, Google API key shape (`AIza…`), GitHub token shapes (`ghp_…`, `github_pat_…`), AWS access-key shape (`AKIA…`), Slack token shape, JWT shape, `Bearer …` literals, `"private_key": "-----BEGIN…"` service-account field, OpenAI-style `sk-…`, and literal secret assignments (`client_secret|access_token|refresh_token|api_key|secret|password = "…"` with placeholder filtering). UTF-16LE variants were validated by decoding the surrounding text and re-checking the full token shape, to avoid flagging bare identifier strings in binaries.

Result:

- **3 findings, all synthetic test fixtures in `tests/`** — a fake-handler JSON token (`OAuthPkceLoopbackTests.cs`, line 22) and two clearly synthetic secret constants in `SecurityRegressionTests.cs` (lines 50, 70) used to prove DPAPI protection. These are not real credentials.
- **0 findings in `src/`.**
- **0 findings in `dist/SoraDrive-win-x64/`** (ASCII and validated UTF-16LE).
- **0 sensitive filenames** in the scanned trees (`*.pfx`, `*.p12`, `*.key`, `*.pem`, `*.snk`, `credentials.json`, `secrets.json`, `oauth-defaults.json`, `.env`, `*service-account*.json`).

Residual scan note: pattern scans cannot prove the absence of every possible secret form; this result covers the high-confidence shapes listed above over the scanned trees.

## 3. Fixes implemented (verified in source) and residual gaps

| QA finding | Fix verified in this tree | Residual / note |
|---|---|---|
| F-1 Plaintext OAuth `ClientSecret` in `config.json` | `ConfigStore` (`src/SoraDrive.Core/Configuration/ConfigStore.cs`) DPAPI-protects each account `ClientSecret` (`dpapi:<base64>`, `DataProtectionScope.CurrentUser`) on save and transparently unprotects on load; legacy plaintext values load unchanged and are re-protected on next save; covered by `SecurityRegressionTests`. `ProtectedData 8.0.0` referenced by `SoraDrive.Core`. | On non-Windows DPAPI is unavailable and values persist unchanged (documented in code, matching `FileTokenStore` behavior). |
| F-2 Unmasked client-secret fields | Google (`ClientSecretBox`, `MainWindow.xaml:662`), Dropbox (`DropboxAppSecretBox`, :717), and OneDrive (`OneDriveClientSecretBox`, :855) are now `PasswordBox` (`GlassPasswordBoxStyle`), matching S3/SFTP/vault fields. | — |
| F-3 Unauthenticated named pipe | `SingleInstancePipe` (`src/SoraDrive.UI/SingleInstancePipe.cs`): `PipeSecurity` restricted to the current-user SID (`FullControl` for that SID only) via `NamedPipeServerStreamAcl.Create`; 64 KiB message cap (`MaxCommandLength`, enforced in `ReadCommandAsync` and `IsAllowedCommand`); verb allow-list (`ACTIVATE`, `pin`, `dehydrate`, `share`, `browser`, `dashboard`, `search`) with non-empty path required for path-carrying verbs. | Same-user local processes can still connect by design (per-user ACL); path validation is against the allow-list/shape, not against configured sync roots. |
| F-4 Optional updater checksum; no Authenticode; `http://` fallback | `UpdateChecker` (`src/SoraDrive.Core/Services/UpdateChecker.cs`): manifest URL must be HTTPS (lines 29–34); installer download must be HTTPS (71–75); **non-empty SHA-256 is mandatory before download** — fails closed with `InvalidDataException` (77–82); SHA-256 verification is unconditional (123–131); `IsDirectInstallerUrl` requires HTTPS + `.exe`; GUID temp filename + `FileShare.None`. UI fallback now also requires HTTPS (`MainWindow.xaml.cs:161–164`). Dedicated update tests pass (part of the 282-test clean run, §5). | **No runtime Authenticode verification exists** (no `WinVerifyTrust`/signature check in `src/`; grep 0 matches). The caller launches the SHA-verified installer silently (`/SILENT …`, `MainWindow.xaml.cs:190–194`). The artifacts built in this session are unsigned (`Get-AuthenticodeSignature` = `NotSigned` for both `SoraDriveSetup-1.0.0.exe` and `SoraDrive.UI.exe`) because no signing certificate was supplied to `scripts/Build-Release.ps1`. Trust currently rests on HTTPS + mandatory SHA-256 from the manifest. |
| F-7 Unbounded `app.log` | `LogRedaction` (`src/SoraDrive.UI/LogRedaction.cs`): 5 MiB cap with single `.1` rotation; redacts `Bearer …`, `client_secret`/`access_token`/`refresh_token` assignments, and generic `token=`/`secret=`/`password=`/`authorization=` pairs; wired into `App.LogApp` (`App.xaml.cs:172`). | Redaction is pattern-based; novel credential formats in exception text are not guaranteed caught. |
| F-5 `FileTokenStore` legacy plaintext fallback | Still present by design (`TryUnprotect(raw) ?? raw`, `GoogleOAuthPkceClient.cs:62`) so legacy plaintext token files migrate transparently; Windows saves are DPAPI `CurrentUser` + atomic write. | Legacy plaintext files are accepted until the next save re-protects them; not eagerly migrated on load. |
| §2.2/§2.4 `.gitignore` gaps | `.gitignore` now includes `*service-account*.json`, `credentials.json`, `*.key`, `*.pem`, `.env` (lines 12–16) plus pre-existing `secrets.json`, `oauth-defaults.json`, `appsettings.Development.json`, `*.pfx`, `*.p12`, `*.snk`, `*.log`. | `.env` matches a file literally named `.env`; keep real credential files outside the repo regardless. |

No secrets were exposed by this report; the only literals identified are the synthetic test fixtures named in §2.

## 4. Least-privilege GCS IAM recommendation (not applied in this environment)

No live GCS credentials exist in this QA environment (`GOOGLE_APPLICATION_CREDENTIALS` unset, `CLOUDSDK_CONFIG` unset, `gcloud` not on PATH — presence checked, values never read), so this is a deployment recommendation, not a verified configuration:

1. Create a dedicated service account per user/installation (not a personal Google account key), and grant **`roles/storage.objectUser` on the specific bucket only** (bucket-level IAM binding) — never project-level `roles/storage.admin`, `roles/editor`, or `roles/owner`.
2. If prefix scoping is required, use a custom role / IAM Condition limiting object access to the Sora Drive prefix (e.g. `sora-drive/…`) instead of broadening the predefined role.
3. Store the service-account JSON key **outside the repository** (e.g. `%USERPROFILE%\.config\gcloud\application_default_credentials.json` as in `config.example.json`, or `%LocalAppData%\SoraDrive\` with per-user ACLs); rotate keys regularly and prefer short-lived OAuth tokens via `ITokenStore` where possible.
4. The GCS provider requests scope `https://www.googleapis.com/auth/devstorage.read_write` when exchanging a service-account JWT (`GoogleCloudStorageProvider.cs:217`); the bucket-scoped role above is what actually constrains the blast radius server-side.
5. Never commit the key: `.gitignore` patterns in §3 cover `*service-account*.json`, `credentials.json`, `*.key`, `*.pem`, `.env`.

## 5. Test evidence for security-related suites

The clean full test run on 2026-12-14 (`dotnet test SoraDrive.sln --no-restore --verbosity minimal`, second run) passed **282/282** with 0 failures across all 6 test projects (exact per-project counts in `docs/FINAL_ACCEPTANCE_REPORT.md`). This includes `SecurityRegressionTests` (DPAPI `ClientSecret`), `UpdateCheckerTests`, pipe/log-redaction security tests, and crypto/DPAPI key-provider tests. The first full run the same day had 2 SyncEngine failures that did not reproduce on the clean re-run (see Final Acceptance Report, Stability) — reported there, not hidden here.

## 6. Verdict

- Dependency vulnerabilities: **clean** (all checked projects).
- Hardcoded/embedded secrets: **none found** in `src/` or `dist/`; 3 synthetic test fixtures in `tests/`.
- Implemented fixes (F-1 DPAPI `ClientSecret`, F-2 masking, F-3 pipe hardening, F-4 HTTPS + mandatory SHA-256, F-7 log redaction/rotation, `.gitignore`): **present and test-backed**.
- Residuals: no runtime Authenticode verification and currently unsigned artifacts; floating `CsWin32` version; legacy-plaintext token fallback until re-save.
